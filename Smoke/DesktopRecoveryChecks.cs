using System.Windows.Controls;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

internal static class DesktopRecoveryChecks
{
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException("Desktop recovery: " + label);
    }

    public static void Run(MainWindow window)
    {
        var polling = new MainWindow.StatusPolling();
        bool Background() => polling.ShouldPoll(runtimeVisible: false, notifications: false);
        polling.Missed();
        Check(Background(), "startup timeout gets a second chance");
        polling.Missed();
        Check(!Background(), "idle startup probes end");
        polling.Received();
        polling.Missed();
        Check(Background(), "retry outside runtime tab with notifications off");
        polling.Received();
        for (int i = 0; i < 4; i++)
        {
            Check(Background(), "successful reconnect replenishes probes");
            polling.Missed();
        }
        Check(!Background(), "offline retries are bounded");
        polling.Received(stopped: true);
        Check(!polling.ShouldPoll(true, true), "explicit stop cancels automatic probes");
        polling.Received();
        Check(Background(), "manual reconnection resumes polling");

        var change = new Observation(DateTime.UtcNow, Guid.NewGuid(), "demo", true, false, "changed");
        var active = new WorkerStatus(Guid.NewGuid(), "demo", "test", false, 1, 1, 0, 0, 1, 0,
            1, null, [change], AlertSequence: 1, LastAlert: change) { ObservationId = Guid.NewGuid() };
        var blocked = new WorkerStatus(Guid.NewGuid(), null, "test", false, 0, 0, 0, 0, 0, 0,
            0, "2.x 规则范围已变化。", []) { ScopeBlocked = true };
        var cursor = new MainWindow.AlertCursor();
        var newer = active with { AlertSequence = 2 };
        cursor.Read(active, false, true, true);
        Check(cursor.Read(newer, false, true, false).Delta == 0, "wait for the shell");
        Check(cursor.Read(newer, false, true, true, (_, _) => false).Delta == 0, "failed delivery");
        Check(cursor.Read(newer, false, true, true).Delta == 1, "retry the pending alert");
        Check(cursor.Read(newer, false, true, true).Delta == 0, "only once");

        int attempts = 0;
        void Report(WorkerStatus? state, bool enabled = true, bool ready = true) =>
            cursor.ReportBlock(state, enabled, ready, () => ++attempts > 1);
        Report(blocked with { ScopeBlocked = false }); // Manual return to 2.x.
        Report(blocked, ready: false);
        Check(attempts == 0, "no false warning or attempt during shell outage");
        Report(blocked);
        Report(blocked);
        Report(null);
        Report(blocked with { Revision = Guid.NewGuid() });
        Check(attempts == 2, "one failure, one successful warning, no repeat after pipe timeout");
        Report(active);
        Report(blocked, enabled: false);
        Report(blocked);
        Check(attempts == 2, "muted stop is not replayed");
        Report(active);
        Report(blocked);
        Check(attempts == 3, "a later conflict gets a new warning");

        T Control<T>(string name) => (T)window.FindName(name);
        window.ShowRuntime(active, []);
        window.ShowRuntime(null, []);
        Check(!Control<Button>("CheckWorker").IsEnabled, "no stale controls while offline");
        window.ShowRuntime(active, []);
        Check(Control<Button>("CheckWorker").IsEnabled, "reconnected controls");
        window.ShowRuntime(blocked, []);
        Check(Control<TextBlock>("HomeSummary").Text.Contains(blocked.Notice!) &&
            Control<TextBlock>("WorkerTitle").Text.Contains("停止") &&
            !Control<Button>("CheckWorker").IsEnabled, "stopped observation explains the conflict");
        window.ShowRuntime(null, []);
        Console.WriteLine("Bounded status retries, scope warnings, tray delivery and offline controls passed.");
    }
}
