using System.Runtime.Versioning;
using System.Security;
using System.Text;
using EverDefault.Core.Model;
using Microsoft.Win32;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next;

public sealed record ExplorerEntry(string Location, string Root, Guid Id, string Label, string Risk)
{
    public string Identifier => Id.ToString("B");

    public bool Matches(string query) => string.IsNullOrWhiteSpace(query) ||
        Label.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
        Location.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
        Identifier.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
        Risk.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

    public NameSpaceRule ToRule() => new()
    {
        Name = $"{Location} · {Label}",
        PathPatterns = [Root],
        MatchType = NameSpaceMatchType.Guid,
        MatchPattern = Identifier,
        Mode = RuleMode.Monitor,
        Action = RuleAction.LogOnly
    };
}

public sealed record ExplorerScan(IReadOnlyList<ExplorerEntry> Items, int MissingRoots, int UnavailableRoots, int Skipped)
{
    public string Summary => $"{MissingRoots} 处未设置，{UnavailableRoots} 处无法完整读取，跳过 {Skipped} 项。";

    // 固定顺序的纯文本清单便于比较两次扫描。只导出本次列出的入口，不保存注册表内容。
    public string ToText()
    {
        var report = new StringBuilder()
            .AppendLine("资源管理器入口清单 · 此电脑和桌面 · 当前用户、所有用户及 32 位应用（共 6 处）")
            .AppendLine(Summary)
            .AppendLine("仅记录已读到的 GUID 入口，来源未核实。未列出某项不代表该项已删除。")
            .AppendLine("位置\t标识\t名称\t提示\t注册位置");
        foreach (var item in Items)
            report.AppendLine($"{item.Location}\t{item.Identifier}\t{item.Label}\t{item.Risk}\t{item.Root}");
        return report.ToString();
    }
}

/// <summary>只读 2.x 的六个 NameSpace 目录及其 GUID 子项的默认名称。不会查询打开命令或加载图标。</summary>
public static class ExplorerCatalog
{
    internal const string UserComputer = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace";
    internal const string UserDesktop = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace";

    private static readonly Dictionary<Guid, string> BuiltInNames = new()
    {
        [new("20D04FE0-3AEA-1069-A2D8-08002B30309D")] = "此电脑",
        [new("645FF040-5081-101B-9F08-00AA002F954E")] = "回收站",
        [new("59031A47-3F72-44A7-89C5-5595FE6B30EE")] = "用户文件",
        [new("031E4825-7B94-4DC3-B131-E946B44C8DD5")] = "库",
        [new("5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0")] = "控制面板",
        [new("F02C1A0D-BE21-4350-88B0-7367FC96EF3C")] = "网络",
        [new("679F85CB-0220-4080-B29B-5540CC05AAB6")] = "快速访问",
        [new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641")] = "桌面",
        [new("D3162B92-9365-467A-956B-92703ACA08AF")] = "文档",
        [new("088E3905-0323-4B02-9826-5D99428E115F")] = "下载",
        [new("3DFDF296-DBEC-4FB4-81D1-6A3438BCF4DE")] = "音乐",
        [new("24AD3AD4-A569-4530-98E1-AB02F9417AA8")] = "图片",
        [new("F86FA3AB-70D2-4FC7-9C99-FCBF05467F3A")] = "视频",
        [new("0DB7E03F-FC29-4DC6-9020-FF41B59E513A")] = "3D 对象",
        [new("A8CDFF1C-4878-43BE-B5FD-F8091C1C60D0")] = "文档",
        [new("374DE290-123F-4565-9164-39C4925E467B")] = "下载",
        [new("1CF1260C-4DD0-4EBB-811F-33C572699FDE")] = "音乐",
        [new("3ADD1653-EB32-4CB0-BBD7-DFA0ABB5ACCA")] = "图片",
        [new("A0953C92-50DC-43BF-BE83-3742FED03C9C")] = "视频",
        [new("018D5C66-4533-4307-9B53-224DE2ED1FE6")] = "OneDrive",
        [new("F874310E-B6B7-47DC-BC84-B9E6B38F5903")] = "主页",
        [new("E88865EA-0E1C-4E20-9AA6-EDCD0212C87C")] = "图库",
        [new("9E395ED8-B512-429A-9C98-67B500A6BDB1")] = "常用项目",
        [new("21EC2020-3AEA-1069-A2DD-08002B30309D")] = "控制面板",
        [new("ED7BA470-8E54-465E-825C-99712043E01C")] = "所有任务",
        [new("2227A280-3AEA-1069-A2DE-08002B30309D")] = "打印机",
        [new("B2C5E279-7ADD-439F-B28C-C41FE1BBF672")] = "Linux"
    };

    internal static bool BuiltIn(Guid id) => BuiltInNames.ContainsKey(id);

    internal static ExplorerEntry UserEntry(bool desktop, Guid id, string? label) =>
        new(desktop ? "桌面 · 当前用户" : "此电脑 · 当前用户", desktop ? UserDesktop : UserComputer,
            id, DisplayName(label) ?? $"未命名入口 {id.ToString("N")[..8]}", "来源待核对");

    private static readonly (string Scope, string Prefix)[] Prefixes =
    [
        ("当前用户", @"HKCU\Software"),
        ("所有用户", @"HKLM\SOFTWARE"),
        ("所有用户 · 32 位", @"HKLM\SOFTWARE\WOW6432Node")
    ];

    [SupportedOSPlatform("windows")]
    public static ExplorerScan ReadCurrent() => Scan(root =>
    {
        var hive = root.StartsWith("HKCU\\", StringComparison.Ordinal) ? WinRegistry.CurrentUser : WinRegistry.LocalMachine;
        using var directory = hive.OpenSubKey(root[5..], writable: false);
        if (directory == null) return null;
        var result = new List<(string Key, string? Label)>();
        foreach (var name in directory.GetSubKeyNames())
        {
            string? label = null;
            if (IsIdentifier(name, out var id) && !BuiltInNames.ContainsKey(id))
            {
                try
                {
                    using var child = directory.OpenSubKey(name, writable: false);
                    label = child?.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    // 枚举已确认入口存在。名称读取失败时只使用标识。
                }
            }
            result.Add((name, label));
        }
        return result;
    });

    public static ExplorerScan Scan(Func<string, IReadOnlyList<(string Key, string? Label)>?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var entries = new List<ExplorerEntry>();
        int missing = 0, unavailable = 0, skipped = 0;
        foreach (var (scope, prefix) in Prefixes)
        foreach (var folder in new[] { "MyComputer", "Desktop" })
        {
            var location = (folder == "MyComputer" ? "此电脑" : "桌面") + " · " + scope;
            string root = $@"{prefix}\Microsoft\Windows\CurrentVersion\Explorer\{folder}\NameSpace";
            try
            {
                var names = read(root);
                if (names == null)
                {
                    missing++;
                    continue;
                }

                var seen = new HashSet<Guid>();
                foreach (var (key, rawLabel) in names.OrderBy(i => i.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (!IsIdentifier(key, out var id) || !seen.Add(id))
                    {
                        skipped++;
                        continue;
                    }
                    var known = BuiltInNames.TryGetValue(id, out var name);
                    var risk = known ? "Windows 内置标识" : prefix.StartsWith("HKLM", StringComparison.Ordinal)
                        ? "系统范围 · 来源待核对" : "来源待核对";
                    entries.Add(new(location, root, id, name ?? DisplayName(rawLabel) ?? $"未命名入口 {id.ToString("N")[..8]}", risk));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                unavailable++;
            }
        }
        return new(entries.AsReadOnly(), missing, unavailable, skipped);
    }

    // 与运行时使用的 {xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx} 路径严格一致。
    private static bool IsIdentifier(string key, out Guid id) =>
        Guid.TryParseExact(key, "B", out id) && id != Guid.Empty &&
        key.Equals(id.ToString("B"), StringComparison.OrdinalIgnoreCase);

    private static string? DisplayName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 96 ||
            !text.All(c => char.IsLetterOrDigit(c) || " .-＋_()（）·&+".Contains(c)))
            return null;
        string label = text.Trim();
        return char.IsLetterOrDigit(label[0]) ? label : null;
    }
}
