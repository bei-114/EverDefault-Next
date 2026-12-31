using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using EverDefault.Registry;
using EverDefault.Registry.Access;
using EverDefault.Service.Hosting;

namespace EverDefault.Service.Modules
{
    // This entry point has no installed-service or desktop mode. The ordinary
    // 2.x profile's execution switch remains OFF while it holds default rules.
    internal static class FixtureHost
    {
        private static int Main(string[] args)
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                Environment.GetEnvironmentVariable("EVERDEFAULT_RUNNER") != "github-hosted" ||
                args.Length != 2 || args[0] != "--fixture" || !int.TryParse(args[1], out var pid))
                return 2;

            using (var parent = Process.GetProcessById(pid))
            {
                var rules = new JsonRuleStore();
                var rows = rules.GetAll();
                if (rows.Count != 6 || !rows.All(r => r is DefaultAppRule && r.Action == RuleAction.LogOnly))
                    return 3;

                var temp = Path.Combine(Path.GetTempPath(), "fixture-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temp);
                var settings = new JsonSettingsStore(Path.Combine(temp, "settings.json"));
                settings.Save(new AppSettings
                {
                    MonitoringEnabled = true, TargetUserScope = UserScopeMode.CurrentUser,
                    RunAtStartup = false, CheckForUpdates = false
                });
                using (var host = new EngineHost(rules, new JsonBaselineStore(Path.Combine(temp, "baseline.json")),
                    new JsonChangeLogStore(Path.Combine(temp, "log.jsonl")), settings,
                    new RegistryAccess(), OsInfoDetector.Detect()))
                {
                    host.Start();
                    return parent.WaitForExit(90000) ? 0 : 4;
                }
            }
        }
    }

    // The six group IDs and their slot counts are the only fixture inputs.
    // No Windows association handler is compiled here. Real 2.x code handles
    // notification, dispatch, comparison, repair and logging of plain strings.
    internal sealed class DefaultAppHandler : IRuleModuleHandler
    {
        private readonly CustomRegistryHandler _preferences;
        public DefaultAppHandler(ModuleContext context) => _preferences = new CustomRegistryHandler(context);
        public RuleModule Module => RuleModule.DefaultApp;
        public IRuleModuleHandler ForObservation(HashSet<string> paths) => this;
        public void CaptureBaseline(RuleBase rule) => throw new NotSupportedException();

        private static CustomRegistryRule Project(RuleBase rule)
        {
            var group = (DefaultAppRule)rule;
            int count = group.Extensions.Count + group.Protocols.Count;
            if (count < 1 || count > 7 || group.Id == Guid.Empty || group.Action != RuleAction.LogOnly)
                throw new InvalidDataException("Unexpected fixture group.");
            return new CustomRegistryRule
            {
                Id = group.Id, Name = "Fixture", ValueName = "Choice",
                KeyPatterns = Enumerable.Range(0, count)
                    .Select(i => @"HKEY_CURRENT_USER\Software\EDNFixture-" + group.Id.ToString("N") + "-" + i).ToList(),
                MatchType = ValueMatchType.Exact, ExpectedKind = "String", ExpectedData = group.Id.ToString("N"),
                Action = RuleAction.Restore, OnMismatch = RuleAction.Restore
            };
        }

        public IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule) =>
            _preferences.GetWatchTargets(Project(rule));

        public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin) =>
            _preferences.Handle(Project(rule), origin);
    }
}
