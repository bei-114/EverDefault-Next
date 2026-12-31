using System.IO;
using EverDefault.Core.Model;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

// A and B share a running list. Editing B must not resume A or inherit
// permission from a different list. All preference access stays in memory.
internal static class LaunchEditChecks
{
    public static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("edn-launch-edit-");
        try
        {
            var now = DateTime.UtcNow;
            var env = new RuleFlowProbe();
            var writer = new EditionWriter(folder.FullName);
            var first = new DefaultAppRule { Name = "A", Extensions = [".sample"], ProgId = "Demo.Reader" };
            var second = new CustomRegistryRule
            {
                Name = "B", KeyPatterns = [@"HKCU\Software\Example\Editor"], ValueName = "Theme",
                MatchType = ValueMatchType.AnyChange
            };
            var original = RuleBook.Put(RuleBook.New(), first);
            var parent = writer.Save(original);
            var draft = writer.Save(BaselineCapture.Capture(RuleBook.Put(original, second), second.Id, env, now), parent);
            using var engine = new WorkerEngine(folder.FullName, env, "用户进程", now);
            WorkerStatus Send(WorkerRequest request)
            {
                var reply = engine.Execute(request, now);
                if (reply.Error != null || reply.Status == null) throw new InvalidOperationException(reply.Error);
                return reply.Status;
            }

            var live = Send(new(WorkerAction.Activate, engine.Status().Revision, parent));
            var paused = Send(new(WorkerAction.PauseRule, live.Revision, parent, RuleId: first.Id));
            static WorkerStatus UnexpectedStart() => throw new InvalidDataException("Unexpected launch for a draft.");
            void Refuse(WorkerStatus? state, WorkerStatus? response = null)
            {
                var calls = 0;
                WorkerStatus Reply(WorkerRequest command)
                {
                    if (++calls > 1 || command.Action != WorkerAction.ApplyEdits || response == null)
                        throw new InvalidDataException("Unexpected command for a stale or paused draft.");
                    return response;
                }
                try
                {
                    RuleLaunch.Execute(state, draft, WorkerAction.Protect, second.Id, UnexpectedStart, Reply, basedOn: parent);
                    throw new InvalidDataException("Accepted an unsafe draft switch.");
                }
                catch (InvalidOperationException) when (calls == (response == null ? 0 : 1)) { }
            }

            Refuse(null);
            Refuse(paused with { Version = draft });
            Refuse(paused with { Paused = true });
            Refuse(paused with { RulePauses = new Dictionary<Guid, DateTime> { [second.Id] = now.AddHours(1) } });
            var applied = paused with { Revision = Guid.NewGuid(), Version = draft };
            Refuse(paused, paused);
            Refuse(paused, applied with { Revision = paused.Revision });
            Refuse(paused, applied with { SplitDefaults = true });
            Refuse(paused, applied with { ScopeBlocked = true });
            Refuse(paused, applied with { Paused = true });
            Refuse(paused, applied with { Protection = applied.Protection! with { Armed = [first.Id] } });
            Refuse(paused, applied with { Protection = null });

            var active = RuleLaunch.Execute(paused, draft, WorkerAction.Protect, second.Id,
                UnexpectedStart, Send, basedOn: parent);
            if (active.Protection?.Armed.Single() != second.Id || active.RulePauses?.Count != 1 ||
                active.RulePauses[first.Id] != now.AddHours(1))
                throw new InvalidDataException("Editing B resumed A or granted the wrong rule.");
            Console.WriteLine("Live edit and protection retained unrelated pauses and rejected stale replies.");
        }
        finally { folder.Delete(true); }
    }
}
