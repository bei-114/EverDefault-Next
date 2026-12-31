using EverDefault.Core.Model;

namespace EverDefault.Next;

/// <summary>Input from the chosen files, never a view of the live system.</summary>
public sealed record PreviewData(string SourceName, IReadOnlyList<RuleBase> Rules,
    IReadOnlyList<BaselineRecord> Baselines, AppSettings? Settings, IReadOnlyList<string> Warnings);

public enum ReviewState { Ready, Paused, Disabled, Blocked, Conflict, Review }

public sealed record RulePreview(Guid Id, string Name, string Module, string Target,
    string Action, ReviewState State, string Reason)
{
    // The list is intentionally compact. Keep targets beyond its three examples
    // searchable without repeating a shared ProgId for thousands of extensions.
    public string MoreTargets { get; init; } = "";

    internal static string DescribeMore(RuleBase rule)
    {
        if (rule is NameSpaceRule ns)
            return string.Join(Environment.NewLine, ns.PathPatterns);
        if (rule is CustomRegistryRule custom)
            return string.Join(Environment.NewLine, custom.KeyPatterns.Skip(3));
        if (rule is not DefaultAppRule app || app.Extensions.Count + app.Protocols.Count <= 3)
            return "";

        var lines = new List<string>();
        var shared = new List<string>();
        foreach (var raw in app.Extensions.Skip(3))
        {
            var ext = DefaultAppRule.NormalizeExtension(raw) ?? raw;
            if (app.ProgIdMap.TryGetValue(ext, out var id))
                lines.Add($"{ext} → {id}");
            else
                shared.Add(ext);
        }
        if (shared.Count > 0)
            lines.Add($"{string.Join("、", shared)} → {app.ProgId ?? "未指定"}");
        var protocols = app.Protocols.Skip(Math.Max(0, 3 - app.Extensions.Count)).ToArray();
        if (protocols.Length > 0)
            lines.Add($"{string.Join("、", protocols)} → {app.ResolveProtocolProgId() ?? "未指定"}");
        return string.Join(Environment.NewLine, lines);
    }

    public string StateLabel => State switch
    {
        ReviewState.Ready => "可预览",
        ReviewState.Paused => "已暂停",
        ReviewState.Disabled => "已停用",
        ReviewState.Blocked => "已阻止",
        ReviewState.Conflict => "有冲突",
        ReviewState.Review => "需复核",
        _ => throw new ArgumentOutOfRangeException(nameof(State))
    };
}

public sealed record ReviewReport(PreviewData Data, IReadOnlyList<RulePreview> Rows, DateTime CheckedUtc)
{
    public OsFamily AnalyzedSystem { get; init; } = Preview.TargetOs(Data);
    public string TargetSystem => AnalyzedSystem switch
    {
        OsFamily.Win7 => "Windows 7",
        OsFamily.Win8 => "Windows 8",
        OsFamily.Win10 => "Windows 10",
        _ => "Windows 11"
    };
}
