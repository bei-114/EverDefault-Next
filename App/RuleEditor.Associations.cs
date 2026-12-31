using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace EverDefault.Next.Desktop;

public partial class RuleEditor
{
    private async void OnFillCurrent(object sender, RoutedEventArgs e)
    {
        if (!FillCurrent.IsEnabled) return;
        await FillCurrentAsync(() => Task.Run(DefaultCatalog.ReadCurrent));
    }

    internal async Task FillCurrentAsync(Func<Task<DefaultScan>> read)
    {
        var before = (_draft.Extensions, _draft.Protocols, _draft.ProgId, _draft.ProtocolProgId, _draft.Mappings);
        FillCurrent.IsEnabled = false;
        Feedback.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        try
        {
            var (files, links) = _draft.AssociationTargets();
            if (files.Count + links.Count == 0)
                throw new InvalidDataException("请先填写文件扩展名或链接协议，例如 .pdf 或 https。");
            bool file = files.Count > 0 && string.IsNullOrWhiteSpace(before.ProgId);
            bool link = links.Count > 0 && string.IsNullOrWhiteSpace(before.ProtocolProgId);
            if (file && !string.IsNullOrWhiteSpace(before.Mappings))
                throw new InvalidDataException("已有单独的扩展名映射，请在高级配置中核对。");
            if (!file && !link) throw new InvalidDataException("应用标识已有内容。需要重新读取时请先清空相应输入框。");

            Feedback.Text = "正在核对 Windows 当前的默认应用…";
            var current = await read();
            if (AppTab.IsChecked != true || before !=
                (_draft.Extensions, _draft.Protocols, _draft.ProgId, _draft.ProtocolProgId, _draft.Mappings))
            {
                Feedback.Text = "输入已变化，请重新读取。";
                return;
            }
            // Resolve both columns before changing either. Never guess a common
            // handler from only one of several extensions.
            var byTarget = current.Items.ToDictionary(i => i.Target, StringComparer.OrdinalIgnoreCase);
            string Resolve(IReadOnlyList<string> targets)
            {
                string? common = null;
                foreach (var target in targets)
                {
                    if (!byTarget.TryGetValue(target, out var found))
                        throw new InvalidDataException($"未能确认 {target} 的当前应用。仅支持已明确选择的常用格式，可手动填写。");
                    if (common != null && !common.Equals(found.ProgId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("这些格式由不同应用打开。请分开添加，或从「添加规则」选择当前默认应用。");
                    common = found.ProgId;
                }
                return common!;
            }

            var extensions = file ? Resolve(files) : null;
            var protocols = link ? Resolve(links) : null;
            if (extensions != null) FileHandler.SetCurrentValue(TextBox.TextProperty, extensions);
            if (protocols != null) LinkHandler.SetCurrentValue(TextBox.TextProperty, protocols);
            Feedback.Text = "已填入当前应用标识。核对后再保存。";
        }
        catch (InvalidDataException ex) { Feedback.Text = ex.Message; }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException
            or PlatformNotSupportedException or TypeLoadException or DllNotFoundException or IOException)
        {
            Feedback.Text = "无法读取当前关联，请手动填写或稍后重试。";
        }
        finally { FillCurrent.IsEnabled = true; }
    }
}
