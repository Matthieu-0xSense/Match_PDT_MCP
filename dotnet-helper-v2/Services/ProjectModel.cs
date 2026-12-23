using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Hydac.PDT.Business;
using Hydac.PDT.Business.Contracts.Project;
using Hydac.PDT.ViewModel;
using Hydac.SoftwareDesign.Business.Contracts;
using MatchPdt.Helper.Bootstrap;
using MatchPdt.Helper.Rpc;

namespace MatchPdt.Helper.Services
{
    /// <summary>Project lookups and parameter parsing shared by the editing services.</summary>
    internal static class ProjectModel
    {
        public static IProjectService ProjectService => HostBootstrap.Get<IProjectService>();

        public static IProjectAgent Agent => ProjectService.ActualProjectAgent;

        public static TRepository Repo => (TRepository)Agent.Repository;

        /// <summary>
        /// True once the current request started changing the project in memory. A request
        /// refused before that leaves the helper usable; after it, the caller restarts the
        /// helper so that a half-applied change is never saved.
        /// </summary>
        public static bool Touched { get; private set; }

        public static void Touch() => Touched = true;

        public static void ResetTouched() => Touched = false;

        public static T Service<T>() where T : class => ProjectService.ResolveForProject<T>();

        public static IVirtualEcu FindEcu(string name)
        {
            var ecus = Agent.VirtualEcus.Where(e => !e.IsExternalEcu).ToList();
            var names = string.Join(", ", ecus.Select(e => e.Name));
            if (string.IsNullOrEmpty(name))
            {
                if (ecus.Count == 1) return ecus[0];
                throw new ArgumentException($"project has {ecus.Count} ECUs, pass 'ecu'. ECUs: {names}");
            }
            return ecus.FirstOrDefault(e => Same(e.Name, name) || Same(e.Label, name))
                ?? throw new ArgumentException($"ECU '{name}' not found. ECUs: {names}");
        }

        /// <summary>
        /// Software module by name. Empty means the ECU's main module, which must be
        /// unambiguous: a multi-application ECU has one main module per application.
        /// </summary>
        public static ISoftwareModule FindModule(IVirtualEcu ecu, string name)
        {
            var apps = Service<Hydac.PDT.Business.Contracts.Controller.IEcuApplicationRepository>();
            string AppName(ISoftwareModule m) => apps.GetById(m.EcuApplicationId)?.Name ?? "";

            var modules = Service<ISoftwareModuleRepository>().GetByEcuId(ecu.ObjectId).ToList();
            var names = string.Join(", ", modules.Select(m => $"{m.Name} ({AppName(m)})"));
            var matches = string.IsNullOrEmpty(name)
                ? modules.Where(m => m.IsSoftwareModuleMain).ToList()
                : modules.Where(m => Same(m.Name, name)).ToList();
            if (matches.Count == 0 && !string.IsNullOrEmpty(name))
                matches = modules.Where(m => m.IsSoftwareModuleMain && Same(AppName(m), name)).ToList();
            if (matches.Count == 1) return matches[0];
            throw new ArgumentException(matches.Count == 0
                ? $"application or software module '{name}' not found. Available: {names}"
                : $"pass 'application', several fit. Available: {names}");
        }

        public static bool Same(string? a, string? b) =>
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        public static string Require(RpcRequest req, string name)
        {
            var value = req.GetStringParam(name).Trim();
            return value.Length > 0 ? value : throw new ArgumentException($"'{name}' is required");
        }

        public static bool Has(RpcRequest req, string name) =>
            req.Params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v)
            && v.ValueKind != JsonValueKind.Null;

        /// <summary>A JSON array of strings.</summary>
        public static List<string> Names(RpcRequest req, string name)
        {
            if (!Has(req, name)) return new List<string>();
            var element = req.Params!.Value.GetProperty(name);
            if (element.ValueKind != JsonValueKind.Array || element.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
                throw new ArgumentException($"'{name}' must be a list of names");
            return element.EnumerateArray().Select(e => e.GetString()!).ToList();
        }

        /// <summary>A JSON object parameter as ordered name/value pairs.</summary>
        public static List<KeyValuePair<string, string>> Map(RpcRequest req, string name)
        {
            if (!Has(req, name)) return new List<KeyValuePair<string, string>>();
            var element = req.Params!.Value.GetProperty(name);
            if (element.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"'{name}' must be an object of name/value pairs");
            return element.EnumerateObject().Select(p => new KeyValuePair<string, string>(p.Name,
                p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString() ?? "",
                    JsonValueKind.True => "TRUE",
                    JsonValueKind.False => "FALSE",
                    _ => p.Value.GetRawText(),
                })).ToList();
        }

        public static void RequireCName(string value, string what)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(value, "^[A-Za-z]([A-Za-z0-9_]*[A-Za-z0-9])?$"))
                throw new ArgumentException(
                    $"{what} '{value}' must be a C-style name that does not start or end with '_'");
        }
    }
}
