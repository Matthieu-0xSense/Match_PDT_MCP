using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hydac.PDT.Business.Datapool.OldWorldFactories;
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
                enumerations = Repo.Type.Where(IsUserEnum).OrderBy(t => t.TypeName).Select(Describe).ToList(),
            });

        public static RpcResponse AddEnumeration(HostBootstrap host, RpcRequest req)
        {
            var name = Require(req, "name");
            RequireCName(name, "enumeration name");
            if (Repo.Type.Any(t => Same(t.TypeName, name)))
                throw new ArgumentException($"a type named '{name}' already exists");
            var values = Map(req, "values");
            if (values.Count == 0) throw new ArgumentException("'values' needs at least one entry");

            // Enumerators are C identifiers in one global namespace.
            var taken = new HashSet<string>(Repo.Type.Where(t => t.Typus == EUserType.Enum || t.Typus == EUserType.Define)
                .SelectMany(t => t.TTypeValues).Select(v => v.Name));
            var numbers = new HashSet<short>();
            var parsed = new List<(string Name, short Number)>();
            foreach (var pair in values)
            {
                RequireCName(pair.Key, "value name");
                if (!taken.Add(pair.Key)) throw new ArgumentException($"value name '{pair.Key}' is already used");
                if (!short.TryParse(pair.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                    throw new ArgumentException($"{pair.Key}: '{pair.Value}' must be a whole number from -32768 to 32767");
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
