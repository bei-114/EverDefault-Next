using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

internal static class AlertChecks
{
    public static void Run()
    {
        var change = new Observation(DateTime.UtcNow, Guid.NewGuid(), "Test", true, false, "changed");
        var status = new WorkerStatus(Guid.NewGuid(), "version", "test", false, 1, 1, 0, 0, 1, 0,
            2, null, [change], AlertSequence: 2, LastAlert: change) { ObservationId = Guid.NewGuid() };
        var next = status with { Revision = Guid.NewGuid(), AlertSequence = 3 };
        var cursor = new MainWindow.AlertCursor();
        void Expect(WorkerStatus? sample, long expected, string label, bool login = false,
            bool enabled = true, bool ready = true)
        {
            var (clear, delta) = cursor.Read(sample, login, enabled, ready);
            if (delta != expected || (sample?.Version == null && !clear))
                throw new InvalidOperationException($"Alert cursor: {label}, expected {expected}, got {delta}.");
        }

        Expect(status, 2, "new login worker", login: true);
        Expect(status, 0, "no duplicate");
        cursor = new();
        Expect(status, 0, "ordinary attach skips history");
        Expect(null, 0, "lost reply");
        Expect(null, 0, "still offline");
        Expect(next, 1, "same observation after a revision change");
        Expect(next, 0, "reconnect alert delivered once");
        Expect(next with { AlertSequence = 4 }, 0, "throttled", ready: false);
        Expect(null, 0, "lost reply while throttled");
        Expect(next with { AlertSequence = 5 }, 2, "include queued and offline changes");
        Expect(null, 0, "disconnect before restart");
        var restarted = next with { ObservationId = Guid.NewGuid(), AlertSequence = 10 };
        Expect(restarted, 0, "same version, new worker");
        Expect(restarted with { AlertSequence = 11 }, 1, "new worker's first live alert");
        Expect(restarted with { Version = null }, 0, "worker explicitly idle");
        Expect(restarted with { AlertSequence = 12 }, 0, "idle cleared the cursor");
        Expect(restarted with { AlertSequence = 13 }, 0, "notifications off", enabled: false);
        Expect(restarted with { AlertSequence = 13 }, 0, "do not replay muted alerts");
        Expect(restarted with { AlertSequence = 1 }, 0, "counter reset");
        Expect(restarted with { AlertSequence = 2, Version = "other" }, 0, "version switch");
        var legacy = status with { ObservationId = Guid.Empty };
        Expect(legacy, 0, "old worker");
        Expect(legacy with { AlertSequence = 3 }, 1, "uninterrupted old worker");
        Expect(null, 0, "old worker offline");
        Expect(legacy with { AlertSequence = 4 }, 0, "unknown observation must not replay history");
        Console.WriteLine("Login, transient IPC disconnect, notification coalescing and worker restart alerts passed.");
    }
}
