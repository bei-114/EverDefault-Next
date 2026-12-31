using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace EverDefault.Next.Desktop;

public partial class MainWindow
{
    private sealed record Edition(string Id)
    {
        public string Label => EditionName(Id);
    }

    private readonly HandoverStore _archive = new(WindowsEnvironment.Root);
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly StatusPolling _statusPolling = new();
    private WorkerStatus? _worker;
    private Process? _child;
    private bool _polling, _closed;
    private int _attempts, _epoch;
    private Edition? Selected => Versions.SelectedItem as Edition;

    // A missing pipe reply invalidates the UI immediately, but should not
    // strand it offline. These probes only request status, never launch a worker.
    internal sealed class StatusPolling
    {
        private int _remaining = 2; // Initial probe plus one retry during startup.
        private bool _stopped;

        public bool ShouldPoll(bool runtimeVisible, bool notifications) =>
            !_stopped && (_remaining > 0 || runtimeVisible || notifications);

        public void Received(bool stopped = false)
        {
            _stopped = stopped;
            _remaining = stopped ? 0 : 4; // Next scheduled probe plus three retries.
        }

        public void Missed()
        {
            if (_remaining > 0) _remaining--;
        }
    }

    private static string EditionName(string id)
    {
        if (id.Length != 86 || !DateTime.TryParseExact(id[..21], "yyyyMMddHHmmssfffffff",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            return "未知版本";
        return $"{date.ToLocalTime():yyyy-MM-dd  HH:mm:ss}    ·    {id[22..30]}";
    }

    private void SetupRuntime()
    {
        _refresh.Tick += async (_, _) =>
        {
            ShowPause();
            if (!_busy && _statusPolling.ShouldPoll(IsVisible && RuntimeTab.IsChecked == true,
                _preferences.Notifications)) await PollAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _refresh.Stop();
            _child?.Dispose();
        };
    }

    private void UpdateVersions(IReadOnlyList<string> versions, string? select)
    {
        var editions = versions.Select(id => new Edition(id)).ToList();
        Versions.ItemsSource = editions;
        Versions.SelectedItem = editions.Find(v => v.Id == select) ?? editions.FirstOrDefault();
        SetControls();
    }

    private void OnVersion(object sender, SelectionChangedEventArgs e) => SetControls();

    public void ShowRuntime(WorkerStatus? state, IReadOnlyList<string> versions)
    {
        Display(state);
        UpdateVersions(versions, state?.Version);
    }

    private void SetControls()
    {
        var active = _worker?.Version != null;
        StartWorker.IsEnabled = _worker == null;
        StartWorker.Content = _worker == null && _child != null ? "重新连接" : "启动后台";
        StopWorker.Content = _worker?.Mode == "Windows 服务" ? "停止服务" : "停止后台";
        StopWorker.IsEnabled = _worker != null;
        PauseWorker.IsEnabled = BackToLegacy.IsEnabled = active;
        PauseWorker.Content = _worker?.Paused == true ? "继续" : "暂停";
        CheckWorker.IsEnabled = active && !_worker!.Paused;
        PauseHour.IsEnabled = CheckWorker.IsEnabled;
        EnableVersion.IsEnabled = _worker != null && Selected != null && Selected.Id != _worker.Version;
        ViewVersion.IsEnabled = ExportVersion.IsEnabled = Selected != null;
    }

    private void Display(WorkerStatus? state, bool atLogin = false, bool stopped = false)
    {
        if (state == null && !stopped) _statusPolling.Missed();
        else _statusPolling.Received(stopped);
        var previous = _worker;
        _worker = state;
        SyncVersion(previous, state);
        WorkerBadge.Text = state?.SplitDefaults == true ? "与 2.x 分工" : state?.Mode ?? "未连接";
        WorkerTitle.Text = state switch
        {
            null => "后台未连接",
            { Version: null, ScopeBlocked: true } => "观察和保护已停止",
            { Version: null } => "后台已就绪",
            _ => (state.Paused ? "已暂停" : state.Protection?.Armed.Length > 0 ? "保护中" : "观察中") +
                "    ·    " + EditionName(state.Version)
        };
        WorkerMetrics.Text = state is { Version: null, ScopeBlocked: true }
            ? "请核对 2.x 规则和分工设置，再重新启用版本并确认保护授权。"
            : state?.Version == null
            ? "启用归档版本后，实时监听和定时检查将按规则自动运行。"
            : $"共 {state.Rules} 条   ·   实时 {state.Monitored}   ·   定时 {state.Scheduled}   ·   " +
              $"手动 {state.Manual}   ·   已检查 {state.Checks} 次\n" +
              $"监听 {state.Watchers} 个键   ·   定期补查 {state.Fallback} 项";
        if (state?.SplitDefaults == true)
            WorkerMetrics.Text += $"\nNext 跳过 {state.ExcludedDefaults} 条默认应用规则，仅支持手动核对关联。";
        WorkerNotice.Text = state?.Notice;
        WorkerNotice.Visibility = string.IsNullOrEmpty(state?.Notice) ? Visibility.Collapsed : Visibility.Visible;
        if (previous?.Revision != state?.Revision || previous?.Checks != state?.Checks)
            Events.ItemsSource = state?.Recent;
        NoEvents.Visibility = state?.Recent.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateProtection(state);
        ShowPause();
        SetItemControls(Rules.SelectedItem as RulePreview);
        ShowOverview(previous, state, atLogin);
        SetControls();
    }

    private static async Task<WorkerStatus> Send(WorkerRequest request)
    {
        var reply = await WorkerHost.SendAsync(WindowsEnvironment.PipeName, request).ConfigureAwait(false);
        if (reply.Error != null) throw new InvalidOperationException(reply.Error);
        return reply.Status ?? throw new InvalidDataException("后台响应缺少状态。");
    }

    private async Task<bool> PollAsync()
    {
        if (_polling || _closed) return false;
        _polling = true;
        var epoch = _epoch;
        try
        {
            var status = await Send(new(WorkerAction.Status));
            if (epoch != _epoch || _busy || _closed) return false;
            Display(status);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_closed || epoch != _epoch || _busy) return false;
            Display(null);
            return true;
        }
        finally { _polling = false; }
    }

    private async void RefreshWorker(object sender, RoutedEventArgs args)
    {
        try
        {
            var editions = await Task.Run(_archive.Versions);
            if (!_busy && !_closed) UpdateVersions(editions, Selected?.Id ?? _worker?.Version);
        }
        catch (Exception ex) { Status.Text = "无法列出归档版本   ·   " + ex.Message; }
        await PollAsync();
    }

    private async void ArchiveVersion(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = "选择 2.x 的完整离线数据目录" };
        if (picker.ShowDialog(this) != true ||
            !Confirm("将归档这个目录内的所有文件（含日志、设置及基线），以明文保存在本机。请只选择 2.x 的离线副本。\n\n" +
                     picker.FolderName + "\n\n归档目录\n" + WindowsEnvironment.Root)) return;
        var path = picker.FolderName;
        await RunAsync("正在复制并校验原始文件…", () => (_archive.Capture(path), _archive.Versions()), result =>
        {
            UpdateVersions(result.Item2, result.Item1);
            Status.Text = "归档已校验。可先预览，再决定是否启用。";
        });
    }

    private async void OnViewVersion(object sender, RoutedEventArgs args)
    {
        if (Selected is { } edition)
            await OpenEdition(edition.Id);
    }

    private async void OnExportVersion(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } edition) return;
        var picker = new OpenFolderDialog { Title = "选择导出位置，将在其中新建独立的 2.x 副本目录" };
        if (picker.ShowDialog(this) != true) return;
        var path = Path.Combine(picker.FolderName, "EverDefault-2x-" + edition.Id[..14] + "-" + edition.Id[22..30]);
        if (!Confirm("导出该版本全部原始文件，包括日志和基线？请妥善保管导出目录。\n\n" + path)) return;
        await RunAsync("正在核对并导出…", () =>
        {
            _archive.Export(edition.Id, path);
            return "已导出并核对原始副本   ·   " + path;
        }, text => Status.Text = text);
    }

    private async void CommandWorker(object sender, RoutedEventArgs args)
    {
        if (_worker is not { } current || _busy) return;
        var action = sender == EnableVersion ? WorkerAction.Activate :
            sender == CheckWorker ? WorkerAction.Check :
            sender == PauseHour ? WorkerAction.PauseHour :
            sender == PauseWorker ? (current.Paused ? WorkerAction.Resume : WorkerAction.Pause) :
            sender == StopWorker ? WorkerAction.Stop :
            sender == BackToLegacy ? WorkerAction.ReturnToLegacy : WorkerAction.Status;
        if (action == WorkerAction.Status) return;
        if (action == WorkerAction.Stop && current.Mode == "Windows 服务" &&
            !Confirm("停止当前账号的 Next Windows 服务并结束观察？下次启动请使用 Windows 服务管理器。")) return;
        var version = action == WorkerAction.Activate ? Selected?.Id : null;
        var label = Selected?.Label;
        if (action is WorkerAction.Activate or WorkerAction.Pause or WorkerAction.PauseHour &&
            !ConfirmDisarm()) return;
        if (action == WorkerAction.Activate &&
            !Confirm($"启用 {label}？\n\n后台将只读检查当前用户及本机的匹配目标，并保存检查进度与最近记录。不会修改系统设置。")) return;
        bool remembered = current.Protection?.Remembered.Length > 0;
        if (action == WorkerAction.Stop && remembered &&
            !Confirm("停止后台并清除全部已记住的授权？下次登录时将不再自动恢复保护。")) return;
        if (action == WorkerAction.ReturnToLegacy &&
            !Confirm("停止 Next 观察并保留归档？" + (remembered ? "这会清除已记住的授权。" : "") +
                "完成后可重新启动 2.x。不会自动启动或改写原版。")) return;

        var request = new WorkerRequest(action, current.Revision, version);
        await RunCommand(request);
    }

    private async Task RunCommand(WorkerRequest request)
    {
        var action = request.Action;
        _epoch++;
        await RunAsync("正在等待后台确认…", () => Send(request).GetAwaiter().GetResult(), response =>
        {
            Display(action == WorkerAction.Stop ? null : response, stopped: action == WorkerAction.Stop);
            Status.Text = response.Notice ?? (action == WorkerAction.Check ? "已排队，检查结果会自动刷新。" : "后台已确认。");
        });
        if (action != WorkerAction.Stop) await PollAsync();
    }

    private async void LaunchWorker(object sender, RoutedEventArgs args)
    {
        if (_busy || _worker != null) return;
        if (_child != null)
        {
            await PollAsync();
            return;
        }
        var epoch = ++_epoch;
        if (!Confirm("启动当前用户的独立后台进程？\n\n将恢复上次观察并核对已记住的授权。符合条件的实时保护可能立即修复。关闭窗口后仍会运行，主动停止后台会清除授权。")) return;
        if (_closed || _busy || _epoch != epoch || _worker != null || _child != null) return;
        _attempts = 0;
        await StartBackgroundAsync();
    }

    private static (Process child, WorkerStatus state) ConnectBackground()
    {
        EntryPoint.UserEnvironment().Scope.EnsureAllowed();
        var app = Path.Combine(AppContext.BaseDirectory, "EverDefault.Next.exe");
        var child = Process.Start(new ProcessStartInfo(app, "--worker")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new IOException("无法启动后台。");
        try
        {
            for (int i = 0; i < 12; i++)
            {
                try { return (child, state: Send(new(WorkerAction.Status)).GetAwaiter().GetResult()); }
                catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException)
                {
                    if (child.HasExited) break;
                    Thread.Sleep(100);
                }
            }
            throw new IOException("后台启动超时。可稍后刷新查看连接状态。");
        }
        catch { child.Dispose(); throw; }
    }

    private void TrackChild(Process child)
    {
        if (child.HasExited) { child.Dispose(); return; }
        _child?.Dispose();
        _child = child;
        _child.Exited += OnWorkerExit;
        _child.EnableRaisingEvents = true;
    }

    private async Task StartBackgroundAsync(bool atLogin = false)
    {
        _epoch++;
        await RunAsync("正在启动观察进程…", ConnectBackground, result =>
        {
            TrackChild(result.child);
            Display(result.state, atLogin);
            Status.Text = result.state.Notice ?? "后台已连接。";
        });
    }

    // Keep the whole request in one busy scope. Even a failed grant may have
    // started read-only observation, so always query the actual state afterwards.
    private async Task LaunchRuleAsync(WorkerStatus? expected, string version, WorkerAction action, Guid id = default)
    {
        if (_busy || version != _editionVersion || expected?.Revision != _worker?.Revision)
        {
            Status.Text = "后台状态已变化，请核对规则后重试。";
            return;
        }
        _epoch++;
        Process? started = null;
        await RunAsync("正在连接后台并核对规则…", () =>
        {
            EntryPoint.UserEnvironment().Scope.EnsureAllowed();
            return RuleLaunch.Execute(expected, version, action, id, () =>
            {
                var connection = ConnectBackground();
                started = connection.child;
                return connection.state;
            }, request => Send(request).GetAwaiter().GetResult());
        }, result =>
        {
            Display(result);
            Status.Text = action switch
            {
                WorkerAction.Check => "观察已启用，检查已排队。结果会在规则详情中更新。",
                WorkerAction.ProtectRemembered => "已记住这条授权。要在登录后自动恢复，请点击「查看登录启动设置」。",
                _ => result.Protection?.Message ?? "后台已确认。"
            };
        });
        if (started != null)
        {
            _attempts = 0;
            TrackChild(started);
        }
        await PollAsync();
    }

    private void OnWorkerExit(object? sender, EventArgs args)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (_closed || _child == null || sender != _child) return;
            var failed = _child.ExitCode != 0;
            _child.Dispose();
            _child = null;
            if (!failed || _attempts >= 3) { await PollAsync(); return; }
            var epoch = _epoch;
            Status.Text = "后台意外退出，正在尝试恢复…";
            await Task.Delay(TimeSpan.FromSeconds(1 << _attempts));
            if (await DesktopSession.ShouldRestartAsync(
                () => !_closed && !_exit && _epoch == epoch && _child == null,
                () => _busy || _polling, PollAsync, () => _worker == null, () => Task.Delay(250)))
            {
                _attempts++;
                await StartBackgroundAsync();
            }
        });
    }
}
