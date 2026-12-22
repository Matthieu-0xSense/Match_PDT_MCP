using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Hydac.PDT.Business;
using Hydac.PDT.Business.Contracts.CodeBuilder.Configuration;
using Hydac.PDT.Business.Contracts.Controller.Model;
using Hydac.PDT.Business.Contracts.Ecus;
using Hydac.PDT.Business.Contracts.Project;
using Hydac.PDT.Validation.Contracts;
using Hydac.PDT.ViewModel;
using MatchPdt.Helper.Bootstrap;
using MatchPdt.Helper.Rpc;

namespace MatchPdt.Helper.Services
{
    /// <summary>
    /// Software versions, build settings and validation.
    ///
    /// The "software version" is the ECU's software frame version: the last
    /// TRevisionSoftware of the ECU in TRepository.RevisionSoftware. TOutVersion
    /// writes it to Cfg_Ver.c (tFrameSoftware) and it names the .mpf file.
    ///
    /// Code generation is deliberately not here. PDT's headless build is a licensed
    /// feature (CliCommandProcessor refuses to run without ICliFeature), and calling the
    /// build engine from this helper would skip that check. pdt_build.ps1 drives the
    /// PDT application instead.
    /// </summary>
    internal static class BuildService
    {
        private const int MaxListedIssues = 100;

        private static IProjectService ProjectService => HostBootstrap.Get<IProjectService>();

        private static TRepository Repo => (TRepository)ProjectService.ActualProjectAgent.Repository;

        private static IBuildConfigurationRepository ConfigRepo =>
            ProjectService.ResolveForProject<IBuildConfigurationRepository>();

        // ---------------------------------------------------------- versions

        /// <summary>Same lookup as TOutVersion and Build.IncrementRevision.</summary>
        private static TRevisionSoftware? CurrentRevision(TEcu ecu) =>
            Repo.RevisionSoftware.LastOrDefault(r => r.TEcu != null && r.TEcu.GUID == ecu.GUID);

        private static List<TEcu> OwnEcus()
        {
            var ids = new HashSet<Guid>(ProjectService.ActualProjectAgent.VirtualEcus
                .Where(e => !e.IsExternalEcu).Select(e => e.ObjectId));
            return Repo.Ecu.Where(e => ids.Contains(e.GUID)).ToList();
        }

        private static TEcu FindEcu(string name)
        {
            var ecus = OwnEcus();
            var names = string.Join(", ", ecus.Select(e => e.Name));
            if (string.IsNullOrEmpty(name))
            {
                if (ecus.Count == 1) return ecus[0];
                throw new ArgumentException($"project has {ecus.Count} ECUs, pass 'ecu'. ECUs: {names}");
            }
            return ecus.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"ECU '{name}' not found. ECUs: {names}");
        }

        private static object Describe(TEcu ecu)
        {
            var r = CurrentRevision(ecu);
            return new
            {
                ecu = ecu.Name,
                version = r == null ? null : VersionText(r),
                parameter_index = r?.ParameterIndex,
                flash_index = r?.FlashIndex,
                date = r?.Date?.ToString("yyyy-MM-dd HH:mm:ss"),
                state = r?.State,
                author = r?.Author,
                comment = r?.Comment,
            };
        }

        private static string VersionText(TRevisionSoftware r) =>
            $"{r.VersionMajor}.{r.VersionMinor}.{r.VersionIndex}.{r.VersionDevStep}";

        private static List<object> DescribeAll() => OwnEcus().Select(Describe).ToList();

        public static RpcResponse GetVersions(HostBootstrap host, RpcRequest req) =>
            RpcResponse.Ok(req.Id, new { ecus = DescribeAll() });

        public static RpcResponse SetVersion(HostBootstrap host, RpcRequest req)
        {
            // Validate everything before touching the in-memory project: a failed call
            // must not leave a half-applied change for the next save to pick up.
            var ecu = FindEcu(req.GetStringParam("ecu"));
            var bump = req.GetStringParam("bump").ToLowerInvariant();
            var major = Number(req, "major", 255);
            var minor = Number(req, "minor", 255);
            var index = Number(req, "index", 255);
            var devStep = Number(req, "dev_step", 65535);
            var parameterIndex = Number(req, "parameter_index", 255);
            var flashIndex = Number(req, "flash_index", 255);
            var state = req.GetStringParam("state");
            var author = req.GetStringParam("author");
            var comment = req.GetStringParam("comment");
            if (state != "" && state != "WIP" && state != "Released")
                throw new ArgumentException("state must be WIP or Released");

            var current = CurrentRevision(ecu);
            // PDT marks "no value" with -1.
            int curMajor = Math.Max(0, current?.VersionMajor ?? 0);
            int curMinor = Math.Max(0, current?.VersionMinor ?? 0);
            int curIndex = Math.Max(0, current?.VersionIndex ?? 0);
            int curStep = Math.Max(0, current?.VersionDevStep ?? 0);

            if (bump != "")
            {
                if (major != null || minor != null || index != null || devStep != null)
                    throw new ArgumentException("pass either bump or explicit version numbers, not both");
                switch (bump)
                {
                    case "major": major = Limit(curMajor + 1, 255, bump); break;
                    case "minor": minor = Limit(curMinor + 1, 255, bump); break;
                    case "index": index = Limit(curIndex + 1, 255, bump); break;
                    case "dev_step": devStep = Limit(curStep + 1, 65535, bump); break;
                    default: throw new ArgumentException("bump must be major, minor, index or dev_step");
                }
            }

            // Same cascade as PDT's grid (TRevisionSoftwareVM): changing a part resets
            // the lower ones, unless the caller gave them.
            int newMajor = major ?? curMajor;
            bool reset = newMajor != curMajor;
            int newMinor = minor ?? (reset ? 0 : curMinor);
            reset |= newMinor != curMinor;
            int newIndex = index ?? (reset ? 0 : curIndex);
            reset |= newIndex != curIndex;
            int newStep = devStep ?? (reset ? 0 : curStep);

            var before = Describe(ecu);
            var r = current ?? TRevisionSoftware.New(Repo, ecu);
            r.VersionMajor = newMajor;
            r.VersionMinor = newMinor;
            r.VersionIndex = newIndex;
            r.VersionDevStep = newStep;
            if (parameterIndex != null) r.ParameterIndex = parameterIndex.Value;
            if (flashIndex != null) r.FlashIndex = flashIndex.Value;
            if (state != "") r.State = state;
            if (author != "") r.Author = author;
            if (comment != "") r.Comment = comment;
            r.Date = DateTime.Now;

            host.SaveProject();
            return RpcResponse.Ok(req.Id, new { status = "ok", before, after = Describe(ecu) });
        }

        private static int? Number(RpcRequest req, string name, int max)
        {
            var v = req.GetParam<int>(name);
            if (v is { } n && (n < 0 || n > max))
                throw new ArgumentException($"{name} must be 0..{max}");
            return v;
        }

        private static int Limit(int value, int max, string part) =>
            value <= max ? value : throw new ArgumentException($"{part} is already at its maximum ({max})");

        // ---------------------------------------------------- build settings

        private static bool ReleaseModeAvailable() =>
            ProjectService.ResolveForProject<IHardwareCertificationProvider>().IsReleaseModeAvailable();

        private static object DescribeConfig()
        {
            var c = ConfigRepo.Configuration;
            return new
            {
                compile_mode = c.CompileMode.ToString(),
                release_mode_available = ReleaseModeAvailable(),
                increment_version_on_build = c.SoftwareFrameVersionHasToBeIncremented,
                software_module_based = c.IsSoftwareModuleBased,
                timestamp_in_code = c.IsOutputTimeStampIntoAutoCode,
                service_file_type = c.ServiceFileType.ToString(),
                build_configuration = c.BuildConfiguration.ToString(),
            };
        }

        public static RpcResponse GetConfig(HostBootstrap host, RpcRequest req)
        {
            var paths = ProjectService.ActualProjectAgent.ProjectPaths;
            return RpcResponse.Ok(req.Id, new
            {
                config = DescribeConfig(),
                ecus = DescribeAll(),
                output_path = paths.OutputPath,
                ecu_paths = paths.EcuPaths.Select(p => new { ecu = p.VirtualEcu.Name, code = p.AutoCodePath }).ToList(),
            });
        }

        public static RpcResponse SetConfig(HostBootstrap host, RpcRequest req)
        {
            var mode = OptionalEnum<CompileModes>(req, "compile_mode");
            var service = OptionalEnum<ServiceFileType>(req, "service_file_type");
            if (mode == CompileModes.Release && !ReleaseModeAvailable())
                throw new InvalidOperationException("PDT does not offer release mode for this project's hardware");

            var before = DescribeConfig();
            ConfigRepo.Update(ConfigRepo.Configuration.With(
                compileMode: mode,
                softwareFrameVersionHasToBeIncremented: req.GetParam<bool>("increment_version_on_build"),
                isOutputTimeStampIntoAutoCode: req.GetParam<bool>("timestamp_in_code"),
                serviceFileType: service));
            host.SaveProject();
            return RpcResponse.Ok(req.Id, new { status = "ok", before, after = DescribeConfig() });
        }

        private static T? OptionalEnum<T>(RpcRequest req, string name) where T : struct
        {
            var s = req.GetStringParam(name);
            if (s == "") return null;
            var match = Enum.GetNames(typeof(T)).FirstOrDefault(n => n.Equals(s, StringComparison.OrdinalIgnoreCase));
            return match != null
                ? (T)Enum.Parse(typeof(T), match)
                : throw new ArgumentException($"{name} must be one of: {string.Join(", ", Enum.GetNames(typeof(T)))}");
        }

        // -------------------------------------------------------- validation

        private static object DescribeValidation()
        {
            var all = ProjectService.ResolveForProject<IValidationErrorRepository>().GetAll();
            return new
            {
                counts = all.GroupBy(e => e.Severity.ToString()).ToDictionary(g => g.Key, g => g.Count()),
                issues = all.OrderBy(e => e.Severity == ValidationErrorSeverity.Error ? 0 : 1)
                    .Take(MaxListedIssues)
                    .Select(e => new
                    {
                        severity = e.Severity.ToString(),
                        code = $"PDT{e.ErrorNo:D4}",
                        message = e.Message,
                        target = e.ObjectDescription,
                    }).ToList(),
            };
        }

        public static async Task<RpcResponse> ValidateAsync(HostBootstrap host, RpcRequest req)
        {
            await ProjectService.ActualProjectAgent.ValidationAgent.WaitForValidationEnd();
            return RpcResponse.Ok(req.Id, DescribeValidation());
        }
    }
}
