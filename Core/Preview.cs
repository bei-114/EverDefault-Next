using System.Text;
using EverDefault.Core.Model;

namespace EverDefault.Next;

public static class Preview
{
    public static ReviewReport Open(string path) => Analyze(LegacyReader.Read(path));

    // Never probe the host OS. The preview is reproducible on another machine.
    internal static OsFamily TargetOs(PreviewData data) => data.Settings?.OsOverride switch
    {
        OsFamily.Win7 or OsFamily.Win8 or OsFamily.Win10 or OsFamily.Win11 => data.Settings.OsOverride,
        _ => OsFamily.Win11
    };

    public static ReviewReport Analyze(PreviewData data, PauseView? live = null, OsFamily system = OsFamily.Unknown)
    {
        var now = DateTime.UtcNow;
        var os = system != OsFamily.Unknown && data.Settings?.OsOverride is null or OsFamily.Unknown
            ? system : TargetOs(data);
        var rows = PreviewEngine.Analyze(data, now, os, live);
        var details = rows.Select((row, index) =>
            row with { MoreTargets = RulePreview.DescribeMore(data.Rules[index]) }).ToArray();
        return new ReviewReport(data, details, now) { AnalyzedSystem = os };
    }

    public static ReviewReport Demo()
    {
        var rules = new RuleBase[]
        {
            new DefaultAppRule { Name = "PDF 文档", Extensions = [".pdf"], ProgId = "Demo.PDF" },
            new DefaultAppRule { Name = "默认浏览器", Protocols = ["http", "https"], ProtocolProgId = "Demo.Browser" },
            new CustomRegistryRule { Name = "恢复编辑器配色", KeyPatterns = [@"HKCU\Software\Example\Editor"], ValueName = "Color" },
            new DefaultAppRule { Name = "照片查看器", Extensions = [".jpg", ".png"], ProgId = "Demo.Photos" },
            new DefaultAppRule { Name = "图片编辑器", Extensions = [".png"], ProgId = "Demo.Editor" },
            new DefaultAppRule { Name = "文本编辑器", Extensions = [".txt"], ProgId = "Demo.Text", PausedUntilUtc = DateTime.UtcNow.AddHours(1) },
            new CustomRegistryRule { Name = "记录字体变化", KeyPatterns = [@"HKCU\Software\Example\Reader"], ValueName = "Font", Action = RuleAction.LogOnly, Enabled = false },
            new NameSpaceRule { Name = "整理此电脑", PathPatterns = [@"HKCU\Software\Example\NameSpace"], MatchType = NameSpaceMatchType.DisplayName, MatchPattern = "示例云盘", Action = RuleAction.Delete, Mode = RuleMode.Manual }
        };

        return Analyze(new PreviewData("示例规则", rules, [], new AppSettings(),
            ["以下均为虚构规则。示例包含两个争用 .png 的应用和一条缺少基线的还原规则。"]));
    }

    public static void Export(ReviewReport report, string filePath)
    {
        if (!string.Equals(Path.GetExtension(filePath), ".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择新的 .md 文件。", nameof(filePath));

        var b = new StringBuilder("# EverDefault Next 规则预览\n\n");
        b.AppendLine($"输入为 {Escape(report.Data.SourceName)}，按 {report.TargetSystem} 检查，共 {report.Rows.Count} 条。");
        b.AppendLine($"检查时间为 {report.CheckedUtc:yyyy-MM-dd HH:mm:ss} UTC。仅分析配置，没有读取当前注册表或执行规则。");
        b.AppendLine();
        foreach (var warning in report.Data.Warnings)
            b.AppendLine($"> {Escape(warning)}");
        b.AppendLine();
        b.AppendLine("| 规则 | 类别 | 目标 | 计划动作 | 状态 | 原因 |");
        b.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var row in report.Rows)
        {
            var targets = row.MoreTargets.Length == 0 ? row.Target : $"{row.Target} · {row.MoreTargets}";
            var cells = new[] { row.Name, row.Module, targets, row.Action, row.StateLabel, row.Reason };
            b.AppendLine("| " + string.Join(" | ", cells.Select(Escape)) + " |");
        }

        // The report is a new, user-selected file. Never truncate an existing file.
        using var output = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(output, new UTF8Encoding(false));
        writer.Write(b.ToString());
    }

    private static string Escape(string value)
    {
        var result = new StringBuilder();
        foreach (var c in value)
        {
            if (char.IsControl(c)) result.Append(' ');
            else if (c is '<' or '>' or '&' or '|' or '\\' or '[' or ']' or '*' or '_' or '\x60' or '!')
                result.Append("&#").Append((int)c).Append(';');
            else result.Append(c);
        }
        return result.ToString();
    }
}
