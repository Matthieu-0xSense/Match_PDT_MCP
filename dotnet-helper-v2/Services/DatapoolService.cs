using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hydac.PDT.Business.Datapool.OldWorldFactories;
using Hydac.PDT.Can.Business.Contracts.Model;
using Hydac.PDT.Can.Business.Contracts.Repository;
using Hydac.PDT.Database.Business.Contracts;
using Hydac.Core;
using Hydac.PDT.ViewModel;
using MatchPdt.Helper.Bootstrap;
using MatchPdt.Helper.Rpc;
using static MatchPdt.Helper.Services.ProjectModel;

namespace MatchPdt.Helper.Services
{
    /// <summary>User enumerations and database lists.</summary>
    internal static class DatapoolService
    {
        private static bool IsUserEnum(TType t) =>
            t.Typus == EUserType.Enum && t.IsEditable && !Enum.GetNames(typeof(EKnownTypes)).Contains(t.TypeName);

        public static IEnumerable<TType> UserEnumerations() => Repo.Type.Where(IsUserEnum).OrderBy(t => t.TypeName);

        private static TType FindEnumeration(string name) =>
            UserEnumerations().FirstOrDefault(t => Same(t.TypeName, name))
            ?? throw new ArgumentException($"enumeration '{name}' not found. Available: " +
                string.Join(", ", UserEnumerations().Select(t => t.TypeName)));

        // Enumerators are C identifiers in one global namespace.
        private static HashSet<string> UsedValueNames() =>
            new HashSet<string>(Repo.Type.Where(t => t.Typus == EUserType.Enum || t.Typus == EUserType.Define)
                .SelectMany(t => t.TTypeValues).Select(v => v.Name));

        private static short Number(string name, string text) =>
            short.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number
                : throw new ArgumentException($"{name}: '{text}' must be a whole number from -32768 to 32767");

        private static List<TVar> Variables(TType type) => Repo.Var.Where(v => v.TType == type).ToList();

        private static List<CanSignal> SignalsOf(TType type) => Service<ICanSignalRepository>().GetAll()
            .Where(s => s.SignalDefinitionLayer.DataTypeId == type.GUID || s.EcuApplicationLayer.DataTypeId == type.GUID ||
                        s.ServiceToolDefinitionLayer.DataTypeId == type.GUID).ToList();

        private static string SignalLabel(CanSignal s) =>
            $"signal {Service<ICanMessageRepository>().GetById(s.OwnerId)?.Name}.{s.Name}";

        /// <summary>Variables and signals whose range, initial or default value names one of these texts.</summary>
        private static List<string> UsersOf(TType type, params string[] texts)
        {
            bool Hit(IEnumerable<string?> values) => values.Any(v => v != null && texts.Contains(v.Trim()));
            return Variables(type).Where(v => Hit(new[] { v.Min, v.Max }) ||
                    v.TValues.Any(d => d.Detail != null && Hit(d.Detail.Defaults.Select(x => (string?)x.Value))))
                .Select(v => $"variable {v.Name}")
                .Concat(SignalsOf(type).Where(s => Hit(new[] { s.SignalDefinitionLayer.MinValue, s.SignalDefinitionLayer.MaxValue,
                        s.SignalDefinitionLayer.InitialValue, s.SignalDefinitionLayer.DefaultValue }
                    .Concat(s.SignalDefinitionLayer.PredefinedValues).Concat(s.EcuApplicationLayer.PredefinedValues)))
                    .Select(SignalLabel)).ToList();
        }

        private static string Shorten(List<string> items) =>
            string.Join(", ", items.Take(10)) + (items.Count > 10 ? $" and {items.Count - 10} more" : "");

        public static RpcResponse UpdateEnumeration(HostBootstrap host, RpcRequest req)
        {
            var type = FindEnumeration(Require(req, "name"));
            var newName = req.GetStringParam("new_name");
            if (newName.Length > 0)
            {
                RequireCName(newName, "enumeration name");
                if (Repo.Type.Any(t => t != type && Same(t.TypeName, newName)))
                    throw new ArgumentException($"a type named '{newName}' already exists");
            }

            // Work out the result first: (existing value or null, name, number).
            var plan = type.TTypeValues.OrderBy(v => v.Idx)
                .Select(v => (Old: (TTypeValue?)v, v.Name, Number: v.Value)).ToList();
            int Find(string name)
            {
                int i = plan.FindIndex(p => p.Old?.Name == name);
                return i >= 0 ? i : throw new ArgumentException($"{type.TypeName} has no value '{name}'. Values: " +
                    string.Join(", ", type.TTypeValues.Select(v => v.Name)));
            }
            void RefuseUsed(TTypeValue value, string action, bool byNumber)
            {
                var users = byNumber ? UsersOf(type, value.Name, value.Value) : UsersOf(type, value.Name);
                if (users.Count > 0)
                    throw new ArgumentException($"cannot {action} {value.Name}: it is a default or limit of {Shorten(users)}");
            }

            foreach (var name in Names(req, "remove"))
            {
                int i = Find(name);
                RefuseUsed(plan[i].Old!, "remove", byNumber: true);
                plan.RemoveAt(i);
            }
            var taken = UsedValueNames();
            foreach (var pair in Map(req, "rename"))
            {
                int i = Find(pair.Key);
                RequireCName(pair.Value, "value name");
                if (!taken.Add(pair.Value)) throw new ArgumentException($"value name '{pair.Value}' is already used");
                RefuseUsed(plan[i].Old!, "rename", byNumber: false);
                plan[i] = (plan[i].Old, pair.Value, plan[i].Number);
            }
            foreach (var pair in Map(req, "values"))
            {
                var number = Number(pair.Key, pair.Value).ToString(CultureInfo.InvariantCulture);
                int i = plan.FindIndex(p => p.Name == pair.Key);
                if (i < 0)
                {
                    RequireCName(pair.Key, "value name");
                    if (!taken.Add(pair.Key)) throw new ArgumentException($"value name '{pair.Key}' is already used");
                    plan.Add((null, pair.Key, number));
                }
                else if (plan[i].Number != number)
                {
                    if (plan[i].Old != null) RefuseUsed(plan[i].Old!, "renumber", byNumber: true);
                    plan[i] = (plan[i].Old, plan[i].Name, number);
                }
            }
            if (plan.Count == 0) throw new ArgumentException("an enumeration needs at least one value");
            var twice = plan.GroupBy(p => p.Number).FirstOrDefault(g => g.Count() > 1);
            if (twice != null)
                throw new ArgumentException($"number {twice.Key} is used twice: {string.Join(", ", twice.Select(p => p.Name))}");
            var descriptions = Map(req, "value_descriptions");
            var unknown = descriptions.Where(d => plan.All(p => p.Name != d.Key)).Select(d => d.Key).FirstOrDefault();
            if (unknown != null) throw new ArgumentException($"value_descriptions: '{unknown}' is not one of the values");

            Touch();
            if (newName.Length > 0) type.TypeName = newName;
            if (Has(req, "description")) type.Description = req.GetStringParam("description");
            foreach (var gone in type.TTypeValues.Where(v => plan.All(p => p.Old != v)).ToList())
                TTypeValue.Delete(Repo, gone);
            for (int i = 0; i < plan.Count; i++)
            {
                var (old, name, number) = plan[i];
                var value = old ?? TTypeValue.New(Repo, type, name, decimal.Parse(number, CultureInfo.InvariantCulture), "");
                value.Name = name;
                value.Value = number;
                value.Idx = i;
                var text = descriptions.Where(d => d.Key == name).Select(d => d.Value).FirstOrDefault();
                if (text != null) value.Description = text;
            }
            host.SaveProject();
            return RpcResponse.Ok(req.Id, new
            {
                enumeration = Describe(type),
                warnings = ProjectChecks.EnumSignalRanges(type.GUID).ToList(),
            });
        }

        public static RpcResponse DeleteEnumeration(HostBootstrap host, RpcRequest req)
        {
            var type = FindEnumeration(Require(req, "name"));
            var users = Variables(type).Select(v => $"variable {v.Name}").Concat(SignalsOf(type).Select(SignalLabel)).ToList();
            if (users.Count > 0) throw new ArgumentException($"{type.TypeName} is used by {Shorten(users)}");
            var name = type.TypeName;
            Touch();
            TType.Delete(Repo, type);
            if (Repo.Type.Any(t => t.GUID == type.GUID)) throw new InvalidOperationException($"PDT refused to delete {name}");
            host.SaveProject();
            return RpcResponse.Ok(req.Id, new { deleted = name });
        }

        private static object Describe(TType t) => new
        {
            name = t.TypeName,
            description = t.Description,
            base_type = t.VarType.ToString(),
            values = t.TTypeValues.Select(v => new { name = v.Name, value = v.Value, description = v.Description }).ToList(),
        };

        public static RpcResponse ListEnumerations(HostBootstrap host, RpcRequest req) =>
            RpcResponse.Ok(req.Id, new
            {
                enumerations = UserEnumerations().Select(Describe).ToList(),
            });

        public static RpcResponse AddEnumeration(HostBootstrap host, RpcRequest req)
        {
            var name = Require(req, "name");
            RequireCName(name, "enumeration name");
            if (Repo.Type.Any(t => Same(t.TypeName, name)))
                throw new ArgumentException($"a type named '{name}' already exists");
            var values = Map(req, "values");
            if (values.Count == 0) throw new ArgumentException("'values' needs at least one entry");

            var taken = UsedValueNames();
            var numbers = new HashSet<short>();
            var parsed = new List<(string Name, short Number)>();
            foreach (var pair in values)
            {
                RequireCName(pair.Key, "value name");
                if (!taken.Add(pair.Key)) throw new ArgumentException($"value name '{pair.Key}' is already used");
                var number = Number(pair.Key, pair.Value);
                if (!numbers.Add(number)) throw new ArgumentException($"{pair.Key}: number {number} is used twice");
                parsed.Add((pair.Key, number));
            }

            var descriptions = Map(req, "value_descriptions").ToDictionary(p => p.Key, p => p.Value);
            var unknown = descriptions.Keys.FirstOrDefault(k => parsed.All(p => p.Name != k));
            if (unknown != null) throw new ArgumentException($"value_descriptions: '{unknown}' is not one of the values");

            Touch();
            var type = (TType)Service<ITTypeFactory>().CreateEnumeration(name);
            type.Description = req.GetStringParam("description");
            for (int i = 0; i < parsed.Count; i++)
            {
                descriptions.TryGetValue(parsed[i].Name, out var text);
                var value = TTypeValue.New(Repo, type, parsed[i].Name, parsed[i].Number, text ?? "");
                value.Idx = i;
            }
            host.SaveProject();
            return RpcResponse.Ok(req.Id, Describe(type));
        }

        public static RpcResponse AddDatabaseList(HostBootstrap host, RpcRequest req)
        {
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var name = Require(req, "name");
            RequireCName(name, "list name");
            var creatable = new[] { DatabaseListType.DB_NVM_OPT, DatabaseListType.DB_RAM_ECU, DatabaseListType.DB_NVM_PAR,
                DatabaseListType.DB_NVM_CAL, DatabaseListType.DB_NVM_MEM };
            var typeName = req.GetStringParam("type", "DB_NVM_PAR");
            var type = creatable.Cast<DatabaseListType?>().FirstOrDefault(t => Same(t.ToString(), typeName))
                ?? throw new ArgumentException($"type must be one of: {string.Join(", ", creatable)}");

            var repository = Service<IDatabaseListRepository>();
            var existing = repository.GetByEcuId(ecu.ObjectId).ToList();
            if (existing.Any(l => Same(l.Name, name))) throw new ArgumentException($"list '{name}' already exists");
            if (repository.GetVisibleListsByEcuId(ecu.ObjectId).Count() >= ecu.MaxDbListCount)
                throw new ArgumentException($"{ecu.Label} allows at most {ecu.MaxDbListCount} lists");
            var module = FindModule(ecu, req.GetStringParam("application"));

            Touch();
            Service<IDatabaseListLifecycleManager>().Create(ecu.ObjectId, name, type, module.ObjectId, 1, 1, false);
            host.SaveProject();
            return RpcResponse.Ok(req.Id, new { name, type = type.ToString(), ecu = ecu.Name });
        }
    }
}
