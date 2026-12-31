using System.IO;
using EverDefault.Core.Model;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

// Exercise both entry forms through the real archive, scheduler, consent and
// undo paths. The only mutable setting is a field on this disposable fixture.
internal sealed class RuleFlowProbe : IRuntimeEnvironment, IValueStore, IChangeFeed
{
    private string _theme = "dark";
    private int _writes;
    private Action<Guid>? _signal;
    public IValueStore Values => this;
    public OsFamily SystemVersion => OsFamily.Win10;
    public bool LegacyRunning { get; set; }
    public IChangeFeed Subscribe(Action<Guid> notify) { _signal = notify; return this; }
    public int ActiveCount { get; private set; }
    public int FallbackCount => 0;
    public void Configure(IEnumerable<RuleBase> rules) => ActiveCount = rules.Count();
    public void Dispose() { }
    public ProtectedValue Read(ValueTarget target) => new(true, "String", _theme);
    public bool TryReplace(ValueTarget target, ProtectedValue expected, ProtectedValue desired)
    {
        if (target.Name != "Theme" || Read(target) != expected || !desired.Exists || desired.Data == null) return false;
        _theme = desired.Data;
        _writes++;
        return true;
    }
    public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines) => rule is DefaultAppRule
        ? new(true, false, "示例关联已失效。") : new(true, _theme == baselines.Single().Data, "示例偏好");

    public static void Verify(RuleBase preference, IReadOnlyList<DefaultAppRule> associations)
    {
        var folder = Directory.CreateTempSubdirectory("edn-flow-");
        try
        {
            var root = folder.FullName;
            var now = DateTime.UtcNow;
            var env = new RuleFlowProbe();
            var editions = new EditionWriter(root);
            var archive = new HandoverStore(root);
            var first = editions.Save(RuleBook.Put(RuleBook.New(), preference));
            var captured = BaselineCapture.Capture(archive.Load(first), preference.Id, env, now);
            var library = RuleBook.Merge(captured, RuleBook.New() with { Rules = associations });
            var id = editions.Save(library, first);
            if (archive.Load(id).Rules.Count != 1 + associations.Count || archive.Load(first).Baselines.Count != 0)
                throw new InvalidDataException("Lost library or modified the offline version.");

            using var engine = new WorkerEngine(root, env, "用户进程", now);
            WorkerStatus Send(WorkerRequest request)
            {
                var reply = engine.Execute(request, now);
                if (reply.Error != null || reply.Status == null) throw new InvalidOperationException(reply.Error);
                return reply.Status;
            }
            var active = RuleLaunch.Execute(null, id, WorkerAction.Protect, preference.Id, engine.Status, Send);
            if (active.Protection?.Armed.Single() != preference.Id || env._writes != 0)
                throw new InvalidOperationException("Unexpected first write.");
            engine.Tick(now);
            env._theme = "light";
            env._signal!(preference.Id);
            for (int i = 0; i < 10; i++) engine.Tick(now = now.AddMilliseconds(100));
            var updated = engine.Status();
            if (env._theme != "dark" || env._writes != 1 || !updated.Recent.Any(r => r.Repaired))
                throw new InvalidOperationException("A preference change was not repaired automatically.");
            try
            {
                RuleLaunch.Execute(updated, id, WorkerAction.Protect, associations[0].Id, engine.Status, Send);
                throw new InvalidDataException("A default association received write authority.");
            }
            catch (InvalidOperationException) { }
            var after = engine.Status();
            if (after.Protection?.Armed.Single() != preference.Id) throw new InvalidDataException("Unexpected grant.");
            var undone = Send(new(WorkerAction.Undo, after.Revision, id));
            if (env._theme != "light" || env._writes != 2 || undone.Protection?.Pending != 0)
                throw new InvalidOperationException("Undo failed.");
            env.LegacyRunning = true;
            engine.Tick(now = now.AddSeconds(2));
            if (engine.Status().Version != null) throw new InvalidDataException("Did not release to legacy.");
            Console.WriteLine("Inline forms -> archive -> baseline -> grant -> simulated change -> auto repair -> undo -> legacy handoff passed.");
        }
        finally { folder.Delete(true); }
    }
}
