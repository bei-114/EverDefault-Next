using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using EverDefault.Core.Model;

namespace EverDefault.Next;

public interface IChangeFeed : IDisposable
{
    int ActiveCount { get; }
    int FallbackCount { get; }
    void Configure(IEnumerable<RuleBase> rules);
}

public interface IRuntimeEnvironment
{
    IValueStore? Values => null;
    bool LegacyRunning { get; }
    WorkerScope Scope => LegacyRunning ? WorkerScope.Conflict : default;
    OsFamily SystemVersion { get; }
    IChangeFeed Subscribe(Action<Guid> notify);
    Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsEnvironment(bool service = false, Func<bool>? splitDefaults = null,
    Func<(bool SplitDefaults, Guid ScopeRevision)>? scopeSettings = null) : IRuntimeEnvironment
{
    // An SCM service or an elevated desktop process never gets the writer.
    public IValueStore? Values
    {
        get
        {
            if (service || !Environment.UserInteractive) return null;
            using var identity = WindowsIdentity.GetCurrent();
            return identity.IsAuthenticated && !identity.IsSystem &&
                !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
                ? new WindowsValueStore() : null;
        }
    }
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "EverDefault.Next", "runtime");

    public static string PipeName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User?.Value ?? throw new InvalidOperationException("缺少 Windows 用户标识。");
            return $"EverDefault.Next.v3.{user}";
        }
    }

    public OsFamily SystemVersion => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
        ? OsFamily.Win11 : OsFamily.Win10;

    public bool LegacyRunning
    {
        get
        {
            var old = Process.GetProcessesByName("EverDefault.Service");
            foreach (var process in old) process.Dispose();
            return old.Length != 0;
        }
    }

    public WorkerScope Scope => WorkerScope.InspectStable(ProbeScope);

    private WorkerScope ProbeScope()
    {
        try
        {
            var running = LegacyRunning;
            var (split, revision) = service ? (false, Guid.Empty)
                : scopeSettings?.Invoke() ?? (splitDefaults?.Invoke() == true, Guid.Empty);
            if (split && !Environment.UserInteractive) return WorkerScope.Unknown;
            var common = running && split ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolderOption.DoNotVerify) : null;
            return WorkerScope.InspectOnce(running, split,
                string.IsNullOrEmpty(common) ? null : Path.Combine(common, "EverDefault")) with { ScopeRevision = revision };
        }
        catch (InvalidDataException)
        {
            return new(false, "无法核实 Next 的分工设置。请检查 preferences.json 是否完整可读，再重新启用。");
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return WorkerScope.Unknown; }
    }

    public IChangeFeed Subscribe(Action<Guid> notify) => new RegistryFeed(notify);
    public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines) =>
        RegistryInspector.Check(rule, baselines);

    private sealed class RegistryFeed(Action<Guid> notify) : IChangeFeed
    {
        private readonly RegistryMonitor _monitor = new(notify);
        public void Configure(IEnumerable<RuleBase> rules) => _monitor.Configure(rules);
        public int ActiveCount => _monitor.ActiveCount;
        public int FallbackCount => _monitor.FallbackCount;
        public void Dispose() => _monitor.Dispose();
    }
}
