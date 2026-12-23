using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hydac.PDT.Business;
using Hydac.PDT.Business.Block;
using Hydac.PDT.Business.Contracts.Block;
using Hydac.PDT.Business.Contracts.Block.BuildingBlocks;
using Hydac.PDT.Business.Contracts.Block.Model;
using Hydac.PDT.Business.Contracts.Errors;
using Hydac.PDT.Business.IOConfiguration;
using Hydac.PDT.PdtFramework.Parameter;
using Hydac.PDT.ViewModel;
using MatchPdt.Helper.Bootstrap;
using MatchPdt.Helper.Rpc;
using static MatchPdt.Helper.Services.ProjectModel;

namespace MatchPdt.Helper.Services
{
    /// <summary>
    /// Function blocks and pins, through the services PDT's own window uses:
    /// IErrorBlockFactory.Create (despite its name it runs CreateBlockCommand for any
    /// block type), EcuPinBlockConnector for the pin/port link, and
    /// IBuildingBlockParameterRepository for block parameters.
    /// </summary>
    internal static class IoService
    {
        // CAN and error blocks belong to the CAN and custom-error tools.
        private static readonly HashSet<string> ManagedElsewhere =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CBUS", "CRCV", "CSND", "CBUF", "ERR" };

        // ------------------------------------------------------------ lookups

        private static IEnumerable<IBuildingBlock> Blocks(IVirtualEcu ecu) =>
            Service<IBlockRepository>().GetByEcuId<IBuildingBlock>(ecu.ObjectId);

        private static IBuildingBlock FindBlock(IVirtualEcu ecu, string name)
        {
            var found = Blocks(ecu).Where(b => Same(b.Name, name)).ToList();
            if (found.Count == 1) return found[0];
            throw new ArgumentException(found.Count == 0
                ? $"block '{name}' not found on {ecu.Name}"
                : $"{found.Count} blocks are named '{name}'");
        }

        private static TBlock Data(IBuildingBlock block) => Repo.Block.Single(b => b.GUID == block.ObjectId);

        private static IPin FindPin(IVirtualEcu ecu, string name)
        {
            var pins = ecu.EditablePins.ToList();
            var found = pins.Where(p => Same(p.Name, name) || Same(p.DisplayName, name)).ToList();
            if (found.Count == 0)
                found = pins.Where(p => !string.IsNullOrEmpty(p.Symbol) && Same(p.Symbol, name)).ToList();
            if (found.Count == 0 && int.TryParse(name, out var number))
                found = pins.Where(p => p.Number == number).ToList();
            if (found.Count == 1) return found[0];
            throw new ArgumentException(found.Count == 0
                ? $"pin '{name}' not found on {ecu.Name}; list_pins shows the names"
                : $"'{name}' fits several pins: {string.Join(", ", found.Select(p => p.DisplayName))}");
        }

        private static IBuildingBlockDefinitionService Definition(IVirtualEcu ecu, IBuildingBlock block)
        {
            var model = Service<IBuildingBlockRepository>().GetById(block.ObjectId);
            return Service<IBuildingBlockDefinitionServiceFactory>().Create(model.Type, model.Version, ecu.ObjectId);
        }

        // ------------------------------------------------------------- output

        private static object DescribePin(IPin pin, bool details)
        {
            return new
            {
                name = pin.DisplayName,
                number = pin.Number,
                symbol = pin.Symbol,
                description = pin.Description,
                group = pin.PinGroupName,
                configuration = pin.CurrentConfiguration?.Name,
                blocks = pin.ConnectedBlocks.Select(c => $"{c.BlockName}.{c.BlockPortName}").ToList(),
                configurations = details
                    ? pin.PinConfigurations.Select(c => new { name = c.Name, type = c.PinConfigurationType?.Name }).ToList<object>()
                    : null,
                parameters = details ? pin.CurrentConfiguration?.EditableParameters.Select(DescribePinParameter).ToList() : null,
                initialization = details ? pin.CurrentPinBlockInitialization?.Define : null,
                initializations = details ? pin.PinBlockInitializations?.Select(i => i.Define).ToList() : null,
                safety_feature = details ? pin.CurrentPinSafetyFeature?.Define : null,
                safety_features = details ? pin.PinSafetyFeatures?.Select(f => f.Define).ToList() : null,
            };
        }

        private static object DescribePinParameter(IPinConfigurationParameter p) => new
        {
            name = p.Name,
            label = p.Label,
            value = p is ISelectablePinConfigurationParameter s ? s.ValueObject?.Define : p.ValueAsObject?.ToString(),
            allowed = (p as ISelectablePinConfigurationParameter)?.SelectableValues.Select(v => v.Define).ToList(),
        };

        private static object DescribeBlock(IVirtualEcu ecu, IBuildingBlock block, bool details)
        {
            List<object>? parameters = null;
            if (details)
            {
                var definition = Definition(ecu, block);
                parameters = Service<IBuildingBlockParameterRepository>().GetByBlockId(block.ObjectId)
                    .Select(p => (p, d: definition.GetParameterDefinition(p.CodeTag, p.Index)))
                    .Where(x => x.d != null && x.d.IsVisible)
                    .Select(x => (object)new
                    {
                        name = Key(x.p, x.d),
                        code_tag = x.p.CodeTag,
                        label = x.d.Label,
                        value = x.p.ValueText,
                        editable = x.d.IsEditable,
                        min = IsNumber(x.d) ? x.d.MinimumText : null,
                        max = IsNumber(x.d) ? x.d.MaximumText : null,
                        unit = x.d.EcuUnit,
                        allowed = Allowed(ecu, x.d),
                    }).ToList();
            }
            return new
            {
                name = block.Name,
                type = block.BlockType,
                application_module = block.SoftwareModule?.Name,
                active = block.IsActive,
                ports = block.Ports.Select(p => new
                {
                    name = p.Name,
                    description = p.Description,
                    pin = p.Pin?.DisplayName,
                    pin_types = details ? p.SupportedPinTypes?.ToList() : null,
                }).ToList(),
                parameters,
                warnings = details ? FrequencyMismatches(block) : null,
            };
        }

        // PDT validates and builds this, but the block then fails to start on the
        // controller ("Frequency mismatch") unless the pin is initialised by the block.
        private static List<string> FrequencyMismatches(IBuildingBlock block)
        {
            var wanted = Service<IBuildingBlockParameterRepository>().GetByBlockId(block.ObjectId)
                .Select(p => p.ValueText).FirstOrDefault(IsFrequency);
            if (wanted == null) return new List<string>();
            return block.Pins
                .Where(pin => pin.CurrentPinBlockInitialization?.Define == "PIN_FIX" && pin.CurrentConfiguration != null)
                .SelectMany(pin => pin.CurrentConfiguration.EditableParameters.OfType<ISelectablePinConfigurationParameter>()
                    .Where(p => IsFrequency(p.ValueObject?.Define) && p.ValueObject!.Define != wanted)
                    .Select(p => $"{block.Name} runs at {wanted} but pin {pin.DisplayName} at {p.ValueObject!.Define}; " +
                        (p.ValueObject.Define == "PINPWM_DFLT"
                            ? "that default can be 125 or 200 Hz, and the block does not start if it differs"
                            : "the block does not start") +
                        $". Set {p.Name}={wanted} with configure_pin"))
                .ToList();
        }

        /// <summary>Problems on any ECU that PDT's own validation does not report.</summary>
        public static RpcResponse CheckProject(HostBootstrap host, RpcRequest req)
        {
            var warnings = Agent.VirtualEcus.Where(e => !e.IsExternalEcu)
                .SelectMany(ecu => Blocks(ecu).OrderBy(b => b.Name).SelectMany(FrequencyMismatches)
                    .Select(text => $"[{ecu.Name}] {text}"))
                .ToList();
            return RpcResponse.Ok(req.Id, new { warnings });
        }

        private static bool IsFrequency(string? define) =>
            define != null && define.StartsWith("PINPWM_", StringComparison.Ordinal);

        private static string Key(BuildingBlockParameter p, IParameterDefinition d) =>
            p.Index is { } i && !d.Name.EndsWith("]") ? $"{d.Name}[{i}]" : d.Name;

        private static bool IsNumber(IParameterDefinition d) =>
            d.ParameterType == ParameterType.Long || d.ParameterType == ParameterType.Float;

        private static List<string>? Allowed(IVirtualEcu ecu, IParameterDefinition d) =>
            d is IParameterDefinitionEnum e
                ? e.GetItems(ecu.CurrentMatchVersion.Version).Select(i => i.Define).ToList()
                : null;

        // --------------------------------------------------------------- verbs

        public static RpcResponse ListPins(HostBootstrap host, RpcRequest req)
        {
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var name = req.GetStringParam("pin");
            if (name.Length > 0)
                return RpcResponse.Ok(req.Id, new { pins = new[] { DescribePin(FindPin(ecu, name), true) } });
            return RpcResponse.Ok(req.Id, new
            {
                pins = ecu.EditablePins.OrderBy(p => p.Number).Select(p => DescribePin(p, false)).ToList(),
            });
        }

        public static RpcResponse ConfigurePin(HostBootstrap host, RpcRequest req)
        {
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var pin = FindPin(ecu, Require(req, "pin"));

            var wanted = req.GetStringParam("configuration");
            if (wanted.Length > 0)
            {
                var fits = pin.PinConfigurations.Where(c => Same(c.Name, wanted)).ToList();
                if (fits.Count == 0) fits = pin.PinConfigurations.Where(c => Same(c.PinConfigurationType?.Name, wanted)).ToList();
                if (fits.Count != 1)
                    throw new ArgumentException($"configuration '{wanted}' {(fits.Count == 0 ? "not available" : "is ambiguous")} on " +
                        $"{pin.DisplayName}. Use one of: {string.Join(", ", pin.PinConfigurations.Select(c => c.Name))}");
                var type = fits[0].PinConfigurationType?.Name;
                var clash = pin.ConnectedBlocks.FirstOrDefault(c =>
                    c.SupportedPinTypes != null && c.SupportedPinTypes.Any() && !c.SupportedPinTypes.Contains(type));
                if (clash != null)
                    throw new ArgumentException($"block {clash.BlockName}.{clash.BlockPortName} on this pin needs one of: " +
                        string.Join(", ", clash.SupportedPinTypes));
                Touch();
                pin.CurrentConfiguration = fits[0];
            }

            foreach (var pair in Map(req, "parameters"))
            {
                var editable = pin.CurrentConfiguration.EditableParameters.ToList();
                var parameter = editable.FirstOrDefault(p => Same(p.Name, pair.Key) || Same(p.CodeTag, pair.Key))
                    ?? throw new ArgumentException($"pin parameter '{pair.Key}' not editable here. Editable: " +
                        string.Join(", ", editable.Select(p => p.Name)));
                if (parameter is ISelectablePinConfigurationParameter select)
                {
                    var chosen = select.SelectableValues.FirstOrDefault(v => Same(v.Define, pair.Value))
                        ?? throw new ArgumentException($"{pair.Key} must be one of: " +
                            string.Join(", ", select.SelectableValues.Select(v => v.Define)));
                    Touch();
                    select.ValueObject = chosen;
                }
                else
                {
                    var target = parameter.GetValueType() ?? typeof(string);
                    object value;
                    try { value = Convert.ChangeType(pair.Value, target, System.Globalization.CultureInfo.InvariantCulture); }
                    catch (Exception) { throw new ArgumentException($"{pair.Key}: '{pair.Value}' is not a {target.Name}"); }
                    Touch();
                    parameter.SetValue(value);
                }
            }

            var init = req.GetStringParam("initialization");
            if (init.Length > 0 || req.GetStringParam("safety_feature").Length > 0) Touch();
            if (init.Length > 0)
                pin.CurrentPinBlockInitialization = pin.PinBlockInitializations.FirstOrDefault(i => Same(i.Define, init))
                    ?? throw new ArgumentException("initialization must be one of: " +
                        string.Join(", ", pin.PinBlockInitializations.Select(i => i.Define)));

            var safety = req.GetStringParam("safety_feature");
            if (safety.Length > 0)
                pin.CurrentPinSafetyFeature = pin.PinSafetyFeatures.FirstOrDefault(f => Same(f.Define, safety))
                    ?? throw new ArgumentException("safety_feature must be one of: " +
                        string.Join(", ", pin.PinSafetyFeatures.Select(f => f.Define)));

            if (Has(req, "symbol"))
            {
                var symbol = req.GetStringParam("symbol");
                if (symbol.Length > 0)
                {
                    RequireCName(symbol, "symbol");
                    var owner = ecu.Pins.FirstOrDefault(p => p != pin && (Same(p.Symbol, symbol) || Same(p.Name, symbol) || Same(p.DisplayName, symbol)));
                    if (owner != null) throw new ArgumentException($"symbol '{symbol}' is already used by {owner.DisplayName}");
                }
                Touch();
                pin.Symbol = symbol;
            }
            if (Has(req, "description")) pin.Description = req.GetStringParam("description");

            host.SaveProject();
            return RpcResponse.Ok(req.Id, DescribePin(pin, true));
        }

        public static RpcResponse ListBlockTypes(HostBootstrap host, RpcRequest req)
        {
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var types = Agent.KnowledgebaseAgent.GetStandardBlockTypes(ecu)
                .Where(t => t[ecu]?.Active(ecu) != null && !ManagedElsewhere.Contains(t.Type))
                .Select(t => new { type = t.Type, category = t.Category })
                .Distinct().OrderBy(t => t.category).ThenBy(t => t.type).ToList();
            return RpcResponse.Ok(req.Id, new { types });
        }

        public static RpcResponse ListBlocks(HostBootstrap host, RpcRequest req)
        {
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var name = req.GetStringParam("name");
            if (name.Length > 0)
                return RpcResponse.Ok(req.Id, new { blocks = new[] { DescribeBlock(ecu, FindBlock(ecu, name), true) } });
            var type = req.GetStringParam("type");
            return RpcResponse.Ok(req.Id, new
            {
                blocks = Blocks(ecu).Where(b => type.Length == 0 || Same(b.BlockType, type))
                    .OrderBy(b => b.BlockType).ThenBy(b => b.Name)
                    .Select(b => DescribeBlock(ecu, b, false)).ToList(),
            });
        }

        public static RpcResponse AddBlock(HostBootstrap host, RpcRequest req)
        {
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var name = Require(req, "name");
            RequireCName(name, "block name");
            if (Repo.Block.Any(b => b.TEcu?.GUID == ecu.ObjectId && Same(b.Name, name)))
                throw new ArgumentException($"a block named '{name}' already exists");

            var wanted = Require(req, "type");
            RefuseManaged(wanted);
            var types = Agent.KnowledgebaseAgent.GetStandardBlockTypes(ecu).Where(t => t[ecu]?.Active(ecu) != null && !ManagedElsewhere.Contains(t.Type))
                .Select(t => t.Type).Distinct().ToList();
            var type = types.FirstOrDefault(t => Same(t, wanted))
                ?? throw new ArgumentException($"block type '{wanted}' not available on {ecu.Label}. Available: {string.Join(", ", types)}");
            var pinName = req.GetStringParam("pin");
            var pin = pinName.Length > 0 ? FindPin(ecu, pinName) : null;
            var module = FindModule(ecu, req.GetStringParam("application"));
            var withErrors = req.GetIntParam("create_errors", 1) != 0;

            Touch();
            var created = Service<IErrorBlockFactory>().Create(ecu.ObjectId, type, name, withErrors, false, module.ObjectId)
                ?? throw new InvalidOperationException($"PDT did not create a {type} block; its version may not fit this MATCH version");
            var block = Service<IBlockRepository>().GetById<IBuildingBlock>(created.GUID)
                ?? throw new InvalidOperationException($"{type} was created but is not a function block");

            if (pin != null) Connect(ecu, block, pin, req.GetStringParam("port"));
            SetParameters(ecu, block, req);
            host.SaveProject();
            return RpcResponse.Ok(req.Id, DescribeBlock(ecu, block, true));
        }

        public static RpcResponse UpdateBlock(HostBootstrap host, RpcRequest req)
        {
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var block = FindBlock(ecu, Require(req, "name"));
            RefuseManaged(block.BlockType);

            CheckParameters(ecu, block, req);
            var newName = req.GetStringParam("new_name");
            if (newName.Length > 0)
            {
                RequireCName(newName, "block name");
                if (Repo.Block.Any(b => b.TEcu?.GUID == ecu.ObjectId && b.GUID != block.ObjectId && Same(b.Name, newName)))
                    throw new ArgumentException($"a block named '{newName}' already exists");
                Touch();
                var data = Data(block);
                data.Name = newName;
                var nameParameter = data.TBlockParams.FirstOrDefault(p => p.Name == "BLOCK_NAME");
                if (nameParameter != null) nameParameter.ValueText = newName;
            }

            if (Has(req, "pin"))
            {
                var pinName = req.GetStringParam("pin");
                var port = FindPort(block, req.GetStringParam("port"), pinName.Length > 0 ? FindPin(ecu, pinName) : null);
                if (pinName.Length > 0) CheckFits(block, port, FindPin(ecu, pinName));
                Touch();
                Disconnect(port);
                if (pinName.Length > 0) Connect(ecu, block, FindPin(ecu, pinName), port.Name);
            }
            SetParameters(ecu, block, req);
            host.SaveProject();
            return RpcResponse.Ok(req.Id, DescribeBlock(ecu, block, true));
        }

        public static RpcResponse DeleteBlock(HostBootstrap host, RpcRequest req)
        {
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var block = FindBlock(ecu, Require(req, "name"));
            RefuseManaged(block.BlockType);
            var pins = block.Pins.Select(p => p.DisplayName).ToList();
            Touch();
            foreach (var port in block.Ports.Where(p => p.IsAssigned).ToList()) Disconnect(port);
            TBlock.Delete(Repo, Data(block), deleteErrorsFromProject: true);
            host.SaveProject();
            return RpcResponse.Ok(req.Id, new { deleted = req.GetStringParam("name"), released_pins = pins });
        }

        // ------------------------------------------------------------- editing

        private static void RefuseManaged(string type)
        {
            if (ManagedElsewhere.Contains(type))
                throw new ArgumentException($"{type} blocks are managed by the CAN message and custom error tools");
        }

        private static IBlockPort FindPort(IBuildingBlock block, string name, IPin? pin)
        {
            var ports = block.Ports.ToList();
            var names = string.Join(", ", ports.Select(p => p.Name));
            if (name.Length > 0)
                return ports.FirstOrDefault(p => Same(p.Name, name))
                    ?? throw new ArgumentException($"{block.Name} has no port '{name}'. Ports: {names}");
            if (ports.Count == 1) return ports[0];
            if (pin != null)
            {
                var free = ports.Where(p => !p.IsAssigned && pin.FitsSupportedPinTypes(p.SupportedPinTypes)).ToList();
                if (free.Count == 1) return free[0];
            }
            throw new ArgumentException($"pass 'port' for {block.Name}. Ports: {names}");
        }

        private static void CheckFits(IBuildingBlock block, IBlockPort port, IPin pin)
        {
            if (!pin.FitsSupportedPinTypes(port.SupportedPinTypes))
                throw new ArgumentException($"{pin.DisplayName} cannot serve {block.BlockType}.{port.Name}, which needs one of: " +
                    string.Join(", ", port.SupportedPinTypes ?? Enumerable.Empty<string>()));
        }

        private static void Connect(IVirtualEcu ecu, IBuildingBlock block, IPin pin, string portName)
        {
            var port = FindPort(block, portName, pin);
            if (port.IsAssigned) throw new ArgumentException($"{block.Name}.{port.Name} is already on {port.Pin.DisplayName}");
            CheckFits(block, port, pin);
            ((IPinBlockConnector)new EcuPinBlockConnector(port, Agent)).Connect(pin, isInitial: false);

            // PDT only picks a configuration for a pin that is still "not used".
            var types = port.SupportedPinTypes?.ToList();
            if (types != null && types.Count > 0 && !types.Contains(pin.CurrentConfiguration.PinConfigurationType?.Name ?? ""))
                throw new ArgumentException($"{pin.DisplayName} is configured as {pin.CurrentConfiguration.Name}, which does not suit " +
                    $"{block.BlockType}.{port.Name}. Change it with configure_pin first (needs one of: {string.Join(", ", types)})");
        }

        private static void Disconnect(IBlockPort port)
        {
            if (!port.IsAssigned) return;
            var connector = port.Pin.ConnectedBlocks.First(c =>
                c.Block.ObjectId == port.Block.ObjectId && c.BlockPortName == port.Name);
            connector.Disconnect(andDispose: true);
        }

        private static void SetParameters(IVirtualEcu ecu, IBuildingBlock block, RpcRequest req)
        {
            var accepted = CheckParameters(ecu, block, req);
            Touch();
            accepted.ForEach(Service<IBuildingBlockParameterRepository>().Update);
        }

        private static List<BuildingBlockParameter> CheckParameters(IVirtualEcu ecu, IBuildingBlock block, RpcRequest req)
        {
            var accepted = new List<BuildingBlockParameter>();
            var changes = Map(req, "parameters");
            if (changes.Count == 0) return accepted;
            var definition = Definition(ecu, block);
            var repository = Service<IBuildingBlockParameterRepository>();
            foreach (var change in changes)
            {
                var all = repository.GetByBlockId(block.ObjectId)
                    .Select(p => (p, d: definition.GetParameterDefinition(p.CodeTag, p.Index)))
                    .Where(x => x.d != null).ToList();
                var match = all.Where(x => Same(Key(x.p, x.d), change.Key) || Same(x.p.CodeTag, change.Key)).ToList();
                if (match.Count != 1)
                    throw new ArgumentException($"parameter '{change.Key}' {(match.Count == 0 ? "not found" : "is ambiguous")} on {block.Name}. " +
                        "Editable: " + string.Join(", ", all.Where(x => x.d.IsEditable && x.d.IsVisible).Select(x => Key(x.p, x.d))));
                var (parameter, d) = match[0];
                if (!d.IsEditable) throw new ArgumentException($"{change.Key} is read-only");
                if (d.Name == "BLOCK_NAME") throw new ArgumentException("rename the block with 'new_name'");
                if (d.Name == "SW_MODULE") throw new ArgumentException("SW_MODULE follows the block's application");
                if (d.ParameterType == ParameterType.Pin) throw new ArgumentException($"set {change.Key} with 'pin' and 'port'");
                var value = change.Value;
                var allowed = Allowed(ecu, d);
                if (allowed != null)
                    value = allowed.FirstOrDefault(a => Same(a, value))
                        ?? throw new ArgumentException($"{change.Key} must be one of: {string.Join(", ", allowed)}");
                else
                    value = CheckValue(change.Key, d, value);
                accepted.Add(parameter.With(value));
            }
            return accepted;
        }

        // IParameterDefinition.IsValid is a stub in PDT that always answers false.
        private static string CheckValue(string name, IParameterDefinition d, string value)
        {
            var culture = CultureInfo.InvariantCulture;
            if (d.ParameterType == ParameterType.Bool)
                return Same(value, "TRUE") || value == "1" ? "TRUE" : Same(value, "FALSE") || value == "0" ? "FALSE"
                    : throw new ArgumentException($"{name} must be TRUE or FALSE");
            if (!IsNumber(d)) return value;

            bool whole = d.ParameterType == ParameterType.Long;
            if (!double.TryParse(value, whole ? NumberStyles.AllowLeadingSign : NumberStyles.Float, culture, out var number))
                throw new ArgumentException($"{name}: '{value}' is not a {(whole ? "whole " : "")}number");
            if ((double.TryParse(d.MinimumText, NumberStyles.Float, culture, out var min) && number < min) ||
                (double.TryParse(d.MaximumText, NumberStyles.Float, culture, out var max) && number > max))
                throw new ArgumentException($"{name}: {value} is outside {d.MinimumText} .. {d.MaximumText}");
            return value;
        }
    }
}
