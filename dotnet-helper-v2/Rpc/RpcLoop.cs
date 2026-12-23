using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;
using MatchPdt.Helper.Bootstrap;

namespace MatchPdt.Helper.Rpc
{
    /// <summary>
    /// Reads JSON-RPC requests from stdin (one per line), marshals them onto the
    /// dispatcher thread for execution, writes responses to stdout. Logging goes to
    /// stderr — stdout is reserved for JSON.
    /// </summary>
    internal sealed class RpcLoop
    {
        private readonly Dispatcher _dispatcher;
        private readonly HostBootstrap _host;

        public RpcLoop(Dispatcher dispatcher, HostBootstrap host)
        {
            _dispatcher = dispatcher;
            _host = host;
        }

        public async Task RunAsync()
        {
            var reader = Console.In;
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (line.Length == 0) continue;

                RpcRequest? req;
                try
                {
                    req = JsonSerializer.Deserialize<RpcRequest>(line);
                }
                catch (JsonException ex)
                {
                    WriteResponse(RpcResponse.Fail(0, RpcErrorCodes.ParseError, ex.Message));
                    continue;
                }
                if (req is null)
                {
                    WriteResponse(RpcResponse.Fail(0, RpcErrorCodes.InvalidRequest, "null request"));
                    continue;
                }

                var response = await (await _dispatcher.InvokeAsync(() => DispatchAsync(req)).Task.ConfigureAwait(false))
                    .ConfigureAwait(false);
                WriteResponse(response);

                if (req.Method == "shutdown") break;
            }

            _dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
        }

        // Runs on the dispatcher thread. Awaited verbs need the dispatcher to keep
        // pumping while they run; everything else is synchronous.
        private async Task<RpcResponse> DispatchAsync(RpcRequest req)
        {
            try
            {
                return req.Method switch
                {
                    "check_project" => Services.ProjectChecks.Run(_host, req),
                    "validate_project" => await Services.BuildService.ValidateAsync(_host, req),
                    _                  => Dispatch(req),
                };
            }
            catch (Exception ex)
            {
                return RpcResponse.Fail(req.Id, RpcErrorCodes.InternalError,
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // Runs on the dispatcher thread.
        private RpcResponse Dispatch(RpcRequest req)
        {
            Services.ProjectModel.ResetTouched();
            try
            {
                return req.Method switch
                {
                    "ping"             => RpcResponse.Ok(req.Id, "pong"),
                    "shutdown"         => RpcResponse.Ok(req.Id, "ok"),
                    "save_project"     => SaveProject(req),
                    "add_custom_error" => Services.ErrorService.AddCustomError(_host, req),
                    "delete_err_block" => Services.ErrorService.DeleteErrBlock(_host, req),
                    "add_can_message"  => Services.CanMessageService.AddCanMessage(_host, req),
                    "dump_can_messages"=> Services.CanMessageService.DumpCanMessages(_host, req),
                    "add_db_variable"  => Services.DbVariableService.AddDbVariable(_host, req),
                    "update_db_variable"=> Services.DbVariableService.UpdateDbVariable(_host, req),
                    "delete_db_variable"=> Services.DbVariableService.DeleteDbVariable(_host, req),
                    "dump_db_variables"=> Services.DbVariableService.DumpDbVariables(_host, req),
                    "renumber_comm_ids"=> Services.DbVariableService.RenumberCommIds(_host, req),
                    "probe_var_members"=> Services.DbVariableService.ProbeVarMembers(_host, req),
                    "renumber_idx"     => Services.DbVariableService.RenumberIdx(_host, req),
                    "get_versions"     => Services.BuildService.GetVersions(_host, req),
                    "set_version"      => Services.BuildService.SetVersion(_host, req),
                    "get_build_config" => Services.BuildService.GetConfig(_host, req),
                    "set_build_config" => Services.BuildService.SetConfig(_host, req),
                    "list_pins"        => Services.IoService.ListPins(_host, req),
                    "configure_pin"    => Services.IoService.ConfigurePin(_host, req),
                    "list_block_types" => Services.IoService.ListBlockTypes(_host, req),
                    "list_blocks"      => Services.IoService.ListBlocks(_host, req),
                    "add_block"        => Services.IoService.AddBlock(_host, req),
                    "update_block"     => Services.IoService.UpdateBlock(_host, req),
                    "delete_block"     => Services.IoService.DeleteBlock(_host, req),
                    "list_enumerations"=> Services.DatapoolService.ListEnumerations(_host, req),
                    "update_enumeration" => Services.DatapoolService.UpdateEnumeration(_host, req),
                    "delete_enumeration" => Services.DatapoolService.DeleteEnumeration(_host, req),
                    "add_enumeration"  => Services.DatapoolService.AddEnumeration(_host, req),
                    "add_database_list"=> Services.DatapoolService.AddDatabaseList(_host, req),
                    "update_can_message"=> Services.CanEditService.UpdateMessage(_host, req),
                    "delete_can_message"=> Services.CanEditService.DeleteMessage(_host, req),
                    "add_can_signal"   => Services.CanEditService.AddSignal(_host, req),
                    "update_can_signal"=> Services.CanEditService.UpdateSignal(_host, req),
                    "delete_can_signal"=> Services.CanEditService.DeleteSignal(_host, req),
                    "probe_type"       => ProbeType(req),
                    "dump_block_types" => RpcResponse.Ok(req.Id, Services.ErrorService.DumpStandardBlockTypes()),

                    _ => RpcResponse.Fail(req.Id, RpcErrorCodes.MethodNotFound, req.Method),
                };
            }
            catch (ArgumentException ex) when (!Services.ProjectModel.Touched)
            {
                return RpcResponse.Fail(req.Id, RpcErrorCodes.Refused, ex.Message);
            }
            catch (Exception ex)
            {
                return RpcResponse.Fail(
                    req.Id,
                    RpcErrorCodes.InternalError,
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        private RpcResponse SaveProject(RpcRequest req)
        {
            _host.SaveProject();
            return RpcResponse.Ok(req.Id, new { saved = _host.HdbFile.FullName });
        }

        // Diagnostic: resolve any IFoo via ServiceLocator and report the concrete type +
        // its assembly + ctor dependencies. Lets us inspect bindings that dnSpy class
        // browsing can't easily surface. Params: { "interface": "Hydac.PDT...IFoo",
        // "assembly": "Hydac.PDT.Business.Interfaces" }
        private RpcResponse ProbeType(RpcRequest req)
        {
            var iface = req.GetStringParam("interface");
            var assembly = req.GetStringParam("assembly");
            if (string.IsNullOrEmpty(iface) || string.IsNullOrEmpty(assembly))
                return RpcResponse.Fail(req.Id, RpcErrorCodes.InvalidRequest,
                    "probe_type needs {interface, assembly}");

            try
            {
                var asm = System.Reflection.Assembly.Load(assembly);
                var t = asm.GetType(iface, throwOnError: true)!;
                var instance = Bootstrap.HostBootstrap.ResolveByReflection(t);
                if (instance == null)
                    return RpcResponse.Ok(req.Id, new { resolved = false, reason = "ServiceLocator returned null" });

                var concrete = instance.GetType();
                var ctors = concrete.GetConstructors(System.Reflection.BindingFlags.Public |
                                                    System.Reflection.BindingFlags.NonPublic |
                                                    System.Reflection.BindingFlags.Instance);
                var methods = concrete.GetMethods(System.Reflection.BindingFlags.Public |
                                                  System.Reflection.BindingFlags.NonPublic |
                                                  System.Reflection.BindingFlags.Instance |
                                                  System.Reflection.BindingFlags.DeclaredOnly)
                    .Select(m => $"{(m.IsPublic ? "public" : "internal")} {m.ReturnType.Name} {m.Name}({string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))})")
                    .Take(50)
                    .ToList();
                return RpcResponse.Ok(req.Id, new
                {
                    resolved = true,
                    concrete_type = concrete.FullName,
                    assembly = concrete.Assembly.GetName().Name,
                    ctors = ctors.Select(c => string.Join(", ", c.GetParameters().Select(p => $"{p.ParameterType.FullName} {p.Name}"))).ToList(),
                    methods,
                });
            }
            catch (Exception ex)
            {
                return RpcResponse.Fail(req.Id, RpcErrorCodes.InternalError,
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void WriteResponse(RpcResponse resp)
        {
            var json = JsonSerializer.Serialize(resp, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            });
            Console.Out.WriteLine(json);
            Console.Out.Flush();
        }
    }
}
