using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Xml;
using System.Xml.Linq;
using EverDefault.Core.Model;

namespace EverDefault.Next;

public enum AssociationState { Match, Changed, Missing, Ineffective, Denied, Unknown }

public sealed record AssociationGoal(string Target, string Expected, string AppName, bool Restore)
{
    public bool Protocol => !Target.StartsWith('.');
    public string Label => Protocol ? Target + ":" : Target;
}

public sealed record AssociationResult(AssociationGoal Goal, AssociationState State, string? Saved, string? Effective)
{
    public bool Matches => State == AssociationState.Match;
    public bool Unavailable => State is AssociationState.Denied or AssociationState.Unknown;

    internal static AssociationResult Check(AssociationGoal goal, Func<string, DefaultCatalog.Choice> query)
    {
        try
        {
            var choice = query(goal.Target);
            var state = choice switch
            {
                { Saved: null } => AssociationState.Missing,
                { Confirmed: false } => AssociationState.Ineffective,
                _ when string.Equals(goal.Expected, choice.Saved, StringComparison.OrdinalIgnoreCase)
                    => AssociationState.Match,
                _ => AssociationState.Changed
            };
            return new(goal, state, choice.Saved, choice.Effective);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(goal, AssociationState.Denied, null, null);
        }
        catch (Exception ex) when (ex is COMException or InvalidDataException or IOException)
        {
            return new(goal, AssociationState.Unknown, null, null);
        }
    }
}

// A read-only snapshot of eligible rules. No opening command, path, user data
// or runtime grant is looked up from a backup or included in the XML.
[SupportedOSPlatform("windows")]
public sealed class AssociationReview
{
    public IReadOnlyList<AssociationGoal> Goals { get; }
    public int ExcludedRules { get; }
    public int PolicyCount { get; }
    public string? PolicyError { get; }

    public AssociationReview(ReviewReport report, Guid? selectedRule = null)
    {
        var goals = new Dictionary<string, AssociationGoal>(StringComparer.OrdinalIgnoreCase);
        if (report.Rows.Count != report.Data.Rules.Count)
            throw new InvalidDataException("请重新打开规则库。");
        for (var i = 0; i < report.Rows.Count; i++)
        {
            if (report.Data.Rules[i] is not DefaultAppRule rule) continue;
            var row = report.Rows[i];
            if (rule.Id != row.Id) throw new InvalidDataException("规则与检查结果不一致，请重新打开规则库。");
            // Restrict the read only after evaluating conflicts in the full report.
            if (selectedRule.HasValue && rule.Id != selectedRule.Value) continue;
            if (row.State != ReviewState.Ready || !rule.Enabled)
            {
                ExcludedRules++;
                if (rule.Enabled && row.State is ReviewState.Conflict or ReviewState.Blocked or ReviewState.Review)
                    PolicyError = "请先处理默认应用规则的冲突或配置问题，再导出策略。";
                continue;
            }
            var targets = RegistryInspector.Targets(rule);
            if (targets.Count == 0)
            {
                ExcludedRules++;
                PolicyError = "默认应用规则含有无效的目标或应用标识。请检查后再导出。";
                continue;
            }
            var name = rule.AppName?.Trim() ?? "";
            bool restore = rule.Action == RuleAction.Restore;
            if (restore && (name.Length is 0 or > 256 || name.Any(char.IsControl) ||
                Path.IsPathRooted(name) || name.Contains('\\') || name.Contains("://", StringComparison.Ordinal)))
                PolicyError = "请在规则的高级配置中填写有效的应用名称，再导出策略。";
            foreach (var t in targets)
            {
                var goal = new AssociationGoal(t.Association!, t.ProgId!, name, restore);
                if (goals.TryGetValue(goal.Target, out var other))
                {
                    if (!other.Expected.Equals(goal.Expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("同一格式对应不同的应用，请先处理冲突。");
                    if (other.Restore && restore && !other.AppName.Equals(name, StringComparison.OrdinalIgnoreCase))
                        PolicyError = "同一格式对应不同的应用名称，请先核对后再导出。";
                    if (other.Restore || !restore) continue;
                }
                goals[goal.Target] = goal;
            }
        }
        Goals = Array.AsReadOnly(goals.Values.OrderBy(g => g.AppName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Target, StringComparer.OrdinalIgnoreCase).ToArray());
        PolicyCount = Goals.Count(g => g.Restore);
        if (PolicyCount == 0) PolicyError ??= "没有可导出的还原规则。仅观察的规则不会被转换为管理策略。";
        if (selectedRule.HasValue)
            PolicyError = "只核对所选规则。需要导出管理策略时，请返回「我的规则」选择「核对全部关联」。";
    }

    public AssociationResult[] Scan(CancellationToken cancellation = default)
    {
        if (Goals.Count == 0) return [];
        cancellation.ThrowIfCancellationRequested();
        using var reader = new DefaultCatalog.Reader();
        return Scan(reader.Query, cancellation);
    }

    internal AssociationResult[] Scan(Func<string, DefaultCatalog.Choice> query, CancellationToken cancellation = default)
    {
        var rows = new AssociationResult[Goals.Count];
        for (var i = 0; i < rows.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            rows[i] = AssociationResult.Check(Goals[i], query);
        }
        cancellation.ThrowIfCancellationRequested();
        return rows;
    }

    // Matches Microsoft's DefaultAssociationsConfiguration format. Export
    // only explicitly declared restore targets, never the current Shell result.
    public byte[] PolicyXml()
    {
        if (PolicyError != null) throw new InvalidOperationException(PolicyError);
        var xml = new XDocument(new XElement("DefaultAssociations", Goals.Where(g => g.Restore).Select(g =>
            new XElement("Association", new XAttribute("Identifier", g.Target),
                new XAttribute("ProgId", g.Expected), new XAttribute("ApplicationName", g.AppName)))));
        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Indent = true, CheckCharacters = true }))
            xml.Save(writer);
        return output.ToArray();
    }

    public void ExportPolicy(string path)
    {
        var file = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(file), ".xml", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请使用 .xml 文件名。");
        var bytes = PolicyXml();
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        try
        {
            using (stream) stream.Write(bytes);
            File.Move(temp, file, overwrite: false);
        }
        finally { File.Delete(temp); }
    }
}
