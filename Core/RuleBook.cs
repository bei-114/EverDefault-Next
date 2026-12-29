using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;

namespace EverDefault.Next;

/// <summary>
/// Detached edits of 2.x model objects. Nothing here selects a running version,
/// grants write access, or reads a baseline from the current machine.
/// </summary>
public static class RuleBook
{
    private const int MaxRules = 10_000;
    private const int MaxBaselines = 100_000;
    private const int MaxTargets = 4_096;
    private static readonly JsonSerializerOptions ExportJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = true
    };

    public static PreviewData New() => new("新规则库", [], [],
        new AppSettings { RunAtStartup = false, TargetUserScope = UserScopeMode.CurrentUser }, []);

    // Do not use the v1 mapper for copies: it intentionally drops IDs, dates and pauses.
    public static RuleBase Clone(RuleBase rule)
    {
        if (rule == null || rule.Id == Guid.Empty)
            throw new InvalidDataException("规则缺失或没有有效编号。");
        LegacyValidation.CheckRule(rule);
        static T Copy<T>(T value) => JsonSerializer.SerializeToElement(value).Deserialize<T>()!;

        switch (rule)
        {
            case CustomRegistryRule custom when custom.KeyPatterns.Count <= MaxTargets:
                return Copy(custom);
            case NameSpaceRule ns when ns.PathPatterns.Count <= MaxTargets:
                return Copy(ns);
            case DefaultAppRule app when app.Extensions.Count <= MaxTargets &&
                app.Protocols.Count <= MaxTargets && app.ProgIdMap.Count <= MaxTargets:
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in app.ProgIdMap)
                    if (DefaultAppRule.NormalizeExtension(pair.Key) is not string ext ||
                        pair.Key.StartsWith('$') || !keys.Add(ext) || string.IsNullOrWhiteSpace(pair.Value))
                        throw new InvalidDataException("扩展名映射无效或重复。");
                return Copy(app);
            default:
                throw new InvalidDataException("规则类型无效或目标数量超限。");
        }
    }

    public static PreviewData Put(PreviewData data, RuleBase rule)
    {
        var edited = Clone(rule);
        var copy = Snapshot(data);
        var rules = copy.Rules.ToList();
        var index = rules.FindIndex(r => r.Id == edited.Id);
        if (index < 0)
        {
            if (rules.Count >= MaxRules) throw new InvalidDataException("规则数量超限。");
            rules.Add(edited);
        }
        else
        {
            var old = rules[index];
            if (old.Module != edited.Module)
                throw new InvalidDataException("不能复用其他类型规则的编号。");
            edited.CreatedUtc = old.CreatedUtc;
            edited.PausedUntilUtc = old.PausedUntilUtc;
            if (old is CustomRegistryRule before && edited is CustomRegistryRule after)
                copy = RetainBaselines(copy, before, after);
            rules[index] = edited;
        }
        edited.UpdatedUtc = DateTime.UtcNow;
        return copy with { Rules = rules.AsReadOnly() };
    }

    private static PreviewData RetainBaselines(PreviewData data, CustomRegistryRule before, CustomRegistryRule after)
    {
        static string Key(string raw)
        {
            try { return RegPath.Parse(raw).Canonical; }
            catch (ArgumentException) { return raw; }
        }
        var comparer = StringComparer.OrdinalIgnoreCase;
        var retained = before.KeyPatterns.Select(Key).ToHashSet(comparer);
        var now = after.KeyPatterns.Select(Key).ToHashSet(comparer);
        if (!comparer.Equals(before.ValueName ?? "", after.ValueName ?? ""))
            retained.Clear();
        else
        {
            // Preserve expanded wildcard and per-user rows for a metadata-only edit.
            if (retained.SetEquals(now)) return data;
            // Never infer that a new pattern owns a previous expansion or a stale row.
            retained.IntersectWith(now);
        }

        var rows = data.Baselines.Where(row => row.RuleId != before.Id ||
            (comparer.Equals(row.ValueName ?? "", before.ValueName ?? "") && retained.Contains(Key(row.KeyPath))));
        return data with { Baselines = rows.ToList().AsReadOnly() };
    }

    public static PreviewData Remove(PreviewData data, Guid id)
    {
        var copy = Snapshot(data);
        Find(copy, id);
        return copy with
        {
            Rules = copy.Rules.Where(r => r.Id != id).ToList().AsReadOnly(),
            Baselines = copy.Baselines.Where(b => b.RuleId != id).ToList().AsReadOnly()
        };
    }

    public static PreviewData SetEnabled(PreviewData data, Guid id, bool enabled)
    {
        var copy = Snapshot(data);
        var rule = Find(copy, id);
        rule.Enabled = enabled;
        rule.UpdatedUtc = DateTime.UtcNow;
        return copy;
    }

    public static PreviewData Pause(PreviewData data, Guid? id, DateTime? untilUtc)
    {
        if (untilUtc is { Kind: not DateTimeKind.Utc })
            throw new InvalidDataException("暂停时间必须为 UTC。");
        var copy = Snapshot(data);
        if (id is { } selected)
        {
            var rule = Find(copy, selected);
            rule.PausedUntilUtc = untilUtc;
            rule.UpdatedUtc = DateTime.UtcNow;
        }
        else
        {
            copy = WithSettings(copy);
            copy.Settings!.PauseUntilUtc = untilUtc;
        }
        return copy;
    }

    public static PreviewData SetMonitoring(PreviewData data, bool enabled)
    {
        var copy = WithSettings(Snapshot(data));
        copy.Settings!.MonitoringEnabled = enabled;
        return copy;
    }

    private static PreviewData WithSettings(PreviewData copy) =>
        copy.Settings != null ? copy : copy with { Settings = New().Settings };

    private static RuleBase Find(PreviewData data, Guid id) =>
        data.Rules.FirstOrDefault(r => r.Id == id) ?? throw new InvalidDataException("未找到所选规则。");

    public static PreviewData Merge(PreviewData data, PreviewData incoming)
    {
        // Validate separately: an orphan in one file must not attach to a rule in another.
        var left = Snapshot(data);
        var right = Snapshot(incoming);
        if (left.Rules.Count + right.Rules.Count > MaxRules ||
            left.Baselines.Count + right.Baselines.Count > MaxBaselines)
            throw new InvalidDataException("合并后的规则或基线数量超限。");
        if (left.Rules.Select(r => r.Id).Intersect(right.Rules.Select(r => r.Id)).Any())
            throw new InvalidDataException("导入的规则编号与当前规则库重复。");

        return left with
        {
            Rules = left.Rules.Concat(right.Rules).ToList().AsReadOnly(),
            Baselines = left.Baselines.Concat(right.Baselines).ToList().AsReadOnly(),
            Warnings = left.Warnings.Union(right.Warnings).ToList().AsReadOnly()
        };
    }

    public static PreviewData Snapshot(PreviewData data)
    {
        if (data.Rules.Count > MaxRules || data.Baselines.Count > MaxBaselines)
            throw new InvalidDataException("规则或基线数量超限。");

        var ids = new HashSet<Guid>();
        var rules = new List<RuleBase>(data.Rules.Count);
        foreach (var rule in data.Rules)
        {
            if (rule == null || !ids.Add(rule.Id)) throw new InvalidDataException("规则缺失或编号重复。");
            rules.Add(Clone(rule));
        }
        var rows = new List<BaselineRecord>(data.Baselines.Count);
        var keys = new HashSet<(Guid, string, string)>();
        foreach (var row in data.Baselines)
        {
            if (row == null || !ids.Contains(row.RuleId) || string.IsNullOrWhiteSpace(row.KeyPath) ||
                !keys.Add((row.RuleId, row.KeyPath.ToUpperInvariant(), (row.ValueName ?? "").ToUpperInvariant())))
                throw new InvalidDataException("基线缺少对应规则、路径或存在重复目标。");
            rows.Add(new BaselineRecord
            {
                RuleId = row.RuleId, KeyPath = row.KeyPath, ValueName = row.ValueName, Exists = row.Exists,
                ValueKind = row.ValueKind, Data = row.Data, KeyLastWriteTimeUtc = row.KeyLastWriteTimeUtc,
                CapturedUtc = row.CapturedUtc
            });
        }
        var settings = data.Settings == null ? null : JsonSerializer.SerializeToElement(data.Settings).Deserialize<AppSettings>();
        return data with
        {
            Rules = rules.AsReadOnly(), Baselines = rows.AsReadOnly(),
            Settings = settings, Warnings = data.Warnings.ToList().AsReadOnly()
        };
    }

    /// <summary>Portable RuleDocument v1. For IDs, pauses, settings and baselines use a complete edition.</summary>
    public static void Export(PreviewData data, string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择新的 .json 文件。");
        var output = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(output)!, Path.GetRandomFileName());
        var document = RuleDocumentMapper.ToDocument(Snapshot(data).Rules);
        var created = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                JsonSerializer.Serialize(file, document, ExportJson);
                if (file.Length > 16 * 1024 * 1024)
                {
                    file.SetLength(0);
                    file.Position = 0;
                    JsonSerializer.Serialize(file, document, new JsonSerializerOptions(ExportJson) { WriteIndented = false });
                }
                file.Flush(true);
            }
            LegacyReader.Read(temp);
            File.Move(temp, output);
            created = false;
        }
        finally
        {
            if (created && File.Exists(temp)) File.Delete(temp);
        }
    }
}
