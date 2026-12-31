using System.Globalization;
using System.Windows.Data;
using EverDefault.Core.Model;

namespace EverDefault.Next.Desktop;

// Keep live badges out of the saved preview and exported report.
public sealed class RunningLabels : IMultiValueConverter
{
    internal sealed record Snapshot(WorkerStatus? Worker, HashSet<Guid> Manual, HashSet<Guid>? Excluded = null);

    internal static string Label(RulePreview row, Snapshot? current)
    {
        if (current == null) return row.StateLabel;
        if (current.Excluded?.Contains(row.Id) == true) return "分工跳过";
        if (current.Worker?.Protection?.Armed.Contains(row.Id) == true) return "保护中";
        if (row.State != ReviewState.Ready) return row.StateLabel;
        if (current.Worker == null) return "未启用";
        if (current.Worker.Paused || current.Worker.RulePauses?.ContainsKey(row.Id) == true) return "已暂停";
        return current.Manual.Contains(row.Id) ? "手动检查" : "观察中";
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values[0] is RulePreview row ? Label(row, values[1] as Snapshot) : "";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow
{
    private string RuleLabel(RulePreview row) => RunningLabels.Label(row, Rules.Tag as RunningLabels.Snapshot);

    private void SetLibraryAction()
    {
        if (_editionVersion is not string id || _report == null) return;
        var state = Live ? _worker : null;
        var manual = _report.Data.Rules.Where(r => r.Mode == RuleMode.Manual).Select(r => r.Id).ToHashSet();
        var excluded = (state?.SplitDefaults ?? _preferences.SplitDefaults)
            ? _report.Data.Rules.OfType<DefaultAppRule>().Select(r => r.Id).ToHashSet() : null;
        Rules.Tag = new RunningLabels.Snapshot(state, manual, excluded);
        UpdateRuleContext();
        Summary.Text = RuleWorkspace.Summary(_worker, Live, excluded?.Count ?? 0);
        UseLibrary.Content = RuleWorkspace.Button(_worker, Live);
        UseLibrary.Visibility = _report.Rows.Count == 0
            ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        if (!Live && _worker?.Version == null && !_report.Data.Rules.Any(r => r.Enabled))
            Summary.Text = _report.Data.Rules.Count == 0 ? "还没有规则，选择「添加规则」开始。" : "所有规则均已停用";
        UseLibrary.IsEnabled = state?.Paused == true || _report.Data.Settings?.MonitoringEnabled == true &&
            _report.Rows.Any(r => excluded?.Contains(r.Id) != true && r.State is ReviewState.Ready or ReviewState.Review);
        UseLibrary.ToolTip = !UseLibrary.IsEnabled
            ? excluded?.Count == _report.Rows.Count ? "分工时跳过默认应用。请添加应用偏好或资源管理器规则。"
            : "当前没有可检查的规则，请检查启用状态、暂停或冲突。" : null;
    }
}
