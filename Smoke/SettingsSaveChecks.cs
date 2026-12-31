using System.Windows;
using System.Windows.Controls;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

// Run on the smoke STA. Never touch a Windows profile, IPC or login shortcut.
internal static class SettingsSaveChecks
{
    internal static void Run()
    {
        static void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException("Settings preflight: " + label);
        }

        var view = new SettingsView();
        var split = (CheckBox)view.FindName("SplitDefaults");
        var save = (Button)view.FindName("SaveButton");
        var inspect = (Button)view.FindName("CheckSplit");
        var feedback = (TextBlock)view.FindName("Feedback");
        var status = (TextBlock)view.FindName("SplitStatus");
        view.LoadSettings(new(), allowStartup: false);
        int commits = 0, reads = 0;
        var pending = new TaskCompletionSource<WorkerScope>();
        Task<WorkerScope> Probe() { reads++; return pending.Task; }
        Task Save() => view.CheckOrSaveAsync(Probe, () => commits++);
        var clear = new WorkerScope(true) { CheckedRuleCount = 6 };

        Check(Save().IsCompletedSuccessfully && reads == 0 && commits == 1, "unrelated saves stay independent");
        split.IsChecked = true;
        var request = Save();
        Check(!request.IsCompleted && !save.IsEnabled && !inspect.IsEnabled, "probe returned to UI");
        Check(Save().IsCompletedSuccessfully && view.CheckOrSaveAsync(Probe).IsCompletedSuccessfully &&
            reads == 1 && commits == 1, "shortcut and check cannot start a second request");
        split.IsChecked = false;
        split.IsChecked = true;
        pending.SetResult(clear);
        Check(request.IsCompletedSuccessfully && commits == 1 && status.Visibility == Visibility.Collapsed &&
            save.IsEnabled && inspect.IsEnabled, "changed draft stays unsaved even after toggling back");

        pending = new();
        request = Save();
        view.Leave();
        pending.SetResult(clear);
        Check(request.IsCompletedSuccessfully && commits == 1 && view.HasChanges, "leaving retains draft only");

        pending = new();
        request = Save();
        view.TrackSave(new());
        pending.SetResult(clear);
        Check(request.IsCompletedSuccessfully && commits == 1, "external preference save invalidates pending check");

        pending = new();
        request = Save();
        pending.SetException(new System.IO.IOException());
        Check(request.IsCompletedSuccessfully && commits == 1 && feedback.Text == WorkerScope.Unknown.BlockReason &&
            save.IsEnabled && inspect.IsEnabled, "read failure is actionable and retryable");
        pending = new();
        pending.SetResult(new(true, "blocked"));
        Check(Save().IsCompletedSuccessfully && commits == 1 && feedback.Text == "blocked", "deny unsafe scope");
        pending = new();
        pending.SetResult(clear);
        Check(view.CheckOrSaveAsync(Probe).IsCompletedSuccessfully && commits == 1 &&
            status.Text.Contains("6"), "manual check never saves");
        Check(Save().IsCompletedSuccessfully && commits == 2, "valid retry reaches confirmation exactly once");
        view.LoadSettings(new() { SplitDefaults = true }, allowStartup: false);
        split.IsChecked = false;
        int before = reads;
        Check(Save().IsCompletedSuccessfully && commits == 3 && reads == before, "turning off does not require 2.x");
        Console.WriteLine("Settings asynchronous split checks, pending drafts, refusal and retry passed.");
    }
}
