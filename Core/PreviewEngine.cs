using EverDefault.Core.Model;
using EverDefault.Core.Util;
using EverDefault.Registry.Access;

namespace EverDefault.Next;

public sealed record PauseView(bool Paused, DateTime? UntilUtc, IReadOnlyDictionary<Guid, DateTime> Rules);

/// <summary>只检查输入文件中可确认的配置。不会读取系统当前值、执行匹配表达式或运行规则。</summary>
public static class PreviewEngine
{
    private sealed record Detail(string Module, string Target, string Action, ReviewState State, string Reason);

    public static IReadOnlyList<RulePreview> Analyze(PreviewData data, DateTime nowUtc, OsFamily os,
        PauseView? live = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var settings = data.Settings;
        if (os == OsFamily.Unknown)
            os = settings?.OsOverride ?? OsFamily.Unknown;

        var rules = data.Rules ?? [];
        var results = new RulePreview[rules.Count];
        var conflicts = new AnalysisConflicts();
        var baselines = IndexBaselines(data.Baselines ?? []);
        var seen = new HashSet<Guid>();
        var duplicates = new HashSet<Guid>();
        foreach (var rule in rules)
            if (rule != null && !seen.Add(rule.Id))
                duplicates.Add(rule.Id);

        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (rule == null)
            {
                results[i] = new(Guid.Empty, $"第 {i + 1} 条规则", "未知", "未指定", "无法判断",
                    ReviewState.Blocked, "规则为空，请检查源文件。");
                continue;
            }

            var detail = rule switch
            {
                DefaultAppRule app => InspectApp(i, app, conflicts),
                CustomRegistryRule custom => InspectValue(i, custom, conflicts, baselines.GetValueOrDefault(rule.Id)),
                NameSpaceRule ns => InspectNamespace(ns),
                _ => new Detail("未知", "未指定", "无法判断", ReviewState.Blocked, "暂不支持这种规则。")
            };
            var name = string.IsNullOrWhiteSpace(rule.Name) ? $"第 {i + 1} 条规则" : rule.Name.Trim();
            var mode = rule.Mode switch
            {
                RuleMode.Monitor => "有变化时",
                RuleMode.Schedule => $"每 {Math.Max(5, rule.IntervalSeconds)} 秒",
                RuleMode.Manual => "手动",
                _ => "未知模式"
            };
            var (state, reason) = Evaluate(rule, detail, duplicates.Contains(rule.Id), settings, nowUtc, os, live);
            results[i] = new(rule.Id, name, detail.Module, detail.Target, $"{mode} · {detail.Action}", state, reason);
        }
        conflicts.Apply(results);
        return results;
    }

    private static (ReviewState, string) Evaluate(RuleBase rule, Detail detail, bool duplicate,
        AppSettings? settings, DateTime nowUtc, OsFamily os, PauseView? live)
    {
        if (rule.Id == Guid.Empty || duplicate)
            return (ReviewState.Blocked, "规则编号缺失或重复，无法唯一对应规则和基线。");
        if (!rule.Enabled || settings?.MonitoringEnabled == false)
            return (ReviewState.Disabled, !rule.Enabled ? "规则已停用。" : "配置中已关闭全局保护。");
        if (!Enum.IsDefined(rule.Mode) || !Enum.IsDefined(rule.Action))
            return (ReviewState.Blocked, "运行模式或操作无法识别，请检查规则版本。");
        if (!Enum.IsDefined(rule.MinOs) || !Enum.IsDefined(rule.MaxOs) || rule.MinOs > rule.MaxOs)
            return (ReviewState.Blocked, "规则的 Windows 版本范围无效。");
        if (!rule.Supports(os))
            return (ReviewState.Blocked, $"规则不适用于 {WindowsName(os)}，请核对系统版本范围。");
        if (detail.State == ReviewState.Blocked)
            return (detail.State, detail.Reason);

        if (live != null)
        {
            if (live.Paused)
                return (ReviewState.Paused, live.UntilUtc is { } deadline
                    ? $"全局观察暂停至 {deadline.ToLocalTime():MM-dd HH:mm:ss}。" : "全局观察已暂停。");
            if (live.Rules.TryGetValue(rule.Id, out var end))
                return (ReviewState.Paused, $"本条规则暂停至 {end.ToLocalTime():MM-dd HH:mm:ss}。");
            return (detail.State, detail.Reason);
        }
        var global = settings?.PauseUntilUtc ?? DateTime.MinValue;
        var local = rule.PausedUntilUtc ?? DateTime.MinValue;
        var until = global > local ? global : local;
        if (until > nowUtc)
            return (ReviewState.Paused, $"{(global >= local ? "全局" : "本条规则")}暂停至 {until:yyyy-MM-dd HH:mm:ss} UTC。");
        if (detail.State == ReviewState.Ready && os == OsFamily.Unknown)
            return (ReviewState.Review, "未指定目标 Windows 版本，无法判断规则是否适用。");
        return (detail.State, detail.Reason);
    }

    private static string WindowsName(OsFamily os) => os switch
    {
        OsFamily.Win7 => "Windows 7",
        OsFamily.Win8 => "Windows 8",
        OsFamily.Win10 => "Windows 10",
        OsFamily.Win11 => "Windows 11",
        _ => "指定系统"
    };

    private static Detail InspectApp(int row, DefaultAppRule rule, AnalysisConflicts conflicts)
    {
        const string module = "默认应用";
        var examples = new List<string>(3);
        int count = 0;
        var missing = false;
        // 共享标识只清理一次，展示文本仅保留前三项，避免长标识随扩展名数量成倍复制。
        var sharedId = string.IsNullOrWhiteSpace(rule.ProgId) ? null : rule.ProgId.Trim();
        var protocolId = rule.ResolveProtocolProgId();
        var sharedValid = AssociationFormat.IsExpectedProgId(sharedId);
        var protocolValid = AssociationFormat.IsExpectedProgId(protocolId);
        foreach (var raw in rule.Extensions ?? [])
        {
            var ext = DefaultAppRule.NormalizeExtension(raw);
            if (!AssociationFormat.IsExtension(ext))
            {
                missing = true;
                continue;
            }
            var id = rule.ProgIdMap != null && rule.ProgIdMap.TryGetValue(ext, out var mapped) &&
                !string.IsNullOrWhiteSpace(mapped) ? mapped.Trim() : sharedId;
            missing |= !(ReferenceEquals(id, sharedId) ? sharedValid : AssociationFormat.IsExpectedProgId(id));
            if (++count <= 3)
                examples.Add($"{ext} → {id ?? "未指定"}");
            if (rule.Enabled)
                conflicts.AddApp(row, $"文件类型 {ext}", id);
        }
        foreach (var raw in rule.Protocols ?? [])
        {
            var protocol = DefaultAppRule.NormalizeProtocol(raw);
            if (!AssociationFormat.IsProtocol(protocol, raw))
            {
                missing = true;
                continue;
            }
            missing |= !protocolValid;
            if (++count <= 3)
                examples.Add($"{protocol}: → {protocolId ?? "未指定"}");
            if (rule.Enabled)
                conflicts.AddApp(row, $"链接协议 {protocol}", protocolId);
        }

        var action = string.IsNullOrWhiteSpace(rule.AppName) ? "仅观察默认应用" : $"仅观察默认应用 · {rule.AppName.Trim()}";
        var targets = Summary(examples, count);
        if (count == 0 || missing)
            return new(module, targets, action, ReviewState.Blocked, "请检查扩展名、协议和目标应用标识。不能使用程序路径或 Undecided 作为目标标识。");
        if (rule.Action == RuleAction.LogOnly)
            return new(module, targets, "观察默认应用变化", ReviewState.Ready, "只对比当前关联。需要调整时请前往 Windows 默认应用设置。");
        if (rule.Action != RuleAction.Restore)
            return new(module, targets, "核对默认应用操作", ReviewState.Review, "操作与默认应用的恢复用途不一致，请人工核对。");
        return new(module, targets, action, ReviewState.Ready, "原规则要求还原。Next 仅观察，需在 Windows 设置中手动选择默认应用。");
    }

    private static Detail InspectNamespace(NameSpaceRule rule)
    {
        var target = string.IsNullOrWhiteSpace(rule.MatchPattern) ? "未指定" : rule.MatchPattern.Trim();
        var scope = rule.DeleteScope == NameSpaceDeleteScope.NameSpaceOnly ? "删除匹配入口" : "删除匹配入口及关联类";
        const string module = "资源管理器";
        if (string.IsNullOrWhiteSpace(rule.MatchPattern) || !Enum.IsDefined(rule.MatchType) ||
            !Enum.IsDefined(rule.DeleteScope) || rule.PathPatterns?.Any(p => Canonical(p) == null) == true ||
            (rule.MatchType == NameSpaceMatchType.Guid && !Guid.TryParse(rule.MatchPattern, out _)))
            return new(module, target, scope, ReviewState.Blocked, "请检查匹配条件、路径和删除范围。");
        if (rule.Action == RuleAction.LogOnly)
            return new(module, target, "观察入口", rule.MatchType == NameSpaceMatchType.Guid ? ReviewState.Ready : ReviewState.Review,
                "只核对资源管理器入口。运行时仅支持明确的 GUID。");
        return new(module, target, scope, ReviewState.Review, "可能移除系统入口，请先核对匹配范围和备份。本次未扫描资源管理器。");
    }

    private static Detail InspectValue(int row, CustomRegistryRule rule, AnalysisConflicts conflicts,
        Dictionary<string, BaselineRecord?>? baselines)
    {
        const string module = "注册表";
        var paths = rule.KeyPatterns ?? [];
        var name = string.IsNullOrEmpty(rule.ValueName) ? "（默认值）" : rule.ValueName;
        var target = $"{Summary(paths, paths.Count)} · {name}";
        var action = rule.OnMismatch != RuleAction.Restore ? rule.OnMismatch : rule.Action;
        var explicitValue = rule.MatchType != ValueMatchType.AnyChange && rule.ExpectedData != null;
        var operation = action switch
        {
            RuleAction.Delete => "删除指定值",
            RuleAction.WritePolicy => $"写入策略 {rule.PolicyKey}",
            RuleAction.LogOnly => "仅记录变化",
            RuleAction.Restore => explicitValue ? "按指定值还原" : "按基线还原",
            _ => "无法判断"
        };

        Detail Result(ReviewState state, string reason) => new(module, target, operation, state, reason);
        if (paths.Count == 0 || !Enum.IsDefined(action) || !Enum.IsDefined(rule.MatchType))
            return Result(ReviewState.Blocked, "缺少注册表路径，或操作和匹配类型无法识别。");
        if (action == RuleAction.WritePolicy && Canonical(rule.PolicyKey) == null)
            return Result(ReviewState.Blocked, "写入策略需要有效的策略路径。");

        bool missing = false, absent = false, incomplete = false, wildcard = false;
        foreach (var raw in paths)
        {
            var path = Canonical(raw);
            if (path == null)
                return Result(ReviewState.Blocked, "路径必须包含注册表根和具体子项。");
            wildcard |= Wildcard.HasWildcard(path);
            BaselineRecord? record = null;
            if (baselines == null || !baselines.TryGetValue(ValueKey(path, rule.ValueName), out record))
                missing = true;
            else if (record == null)
                incomplete = true;
            else if (!record.Exists)
                absent = true;
            else if (record.Data == null || string.IsNullOrWhiteSpace(record.ValueKind))
            {
                incomplete = true;
                record = null;
            }

            if (rule.Enabled)
                conflicts.AddValue(row, path, rule, action, explicitValue, record);
        }

        if (action is RuleAction.Delete or RuleAction.WritePolicy)
            return Result(ReviewState.Review, "此操作可能删除值或覆盖系统设置，请人工核对目标和适用用户。");
        if (wildcard)
            return Result(ReviewState.Review, "路径含通配符，离线无法确定实际匹配范围和基线覆盖情况。");
        if (rule.MatchType != ValueMatchType.AnyChange && !explicitValue)
            return Result(ReviewState.Review, "选择了指定条件但缺少期望数据，请核对是否应使用基线。");
        if (action == RuleAction.LogOnly)
            return Result(ReviewState.Ready, "按配置仅记录变化，本次未监测系统。");
        if (explicitValue)
        {
            if (rule.MatchType != ValueMatchType.Exact)
                return Result(ReviewState.Review, "包含条件或正则表达式不一定是可直接写回的值，请人工核对。");
            return Result(ReviewState.Ready, "已配置明确的期望数据，未读取或比较当前值。");
        }
        if (missing)
            return Result(ReviewState.Review, "缺少对应路径和值名的基线，无法判断原值是否存在。");
        if (incomplete)
            return Result(ReviewState.Review, "基线重复或缺少类型、数据，请核对原始记录。");
        if (absent)
            return Result(ReviewState.Review, "基线明确记录原值不存在，还原时可能删除后来新增的值。");
        return Result(ReviewState.Ready, "文件中有对应的基线记录，未比较系统当前值。");
    }

    private static string ValueKey(string path, string? name) => path + '\0' + name;

    private static Dictionary<Guid, Dictionary<string, BaselineRecord?>> IndexBaselines(IReadOnlyList<BaselineRecord> rows)
    {
        var index = new Dictionary<Guid, Dictionary<string, BaselineRecord?>>();
        foreach (var row in rows)
        {
            if (row == null || Canonical(row.KeyPath) is not string path)
                continue;
            if (!index.TryGetValue(row.RuleId, out var values))
                index.Add(row.RuleId, values = new(StringComparer.OrdinalIgnoreCase));
            var key = ValueKey(path, row.ValueName);
            if (!values.TryAdd(key, row))
                values[key] = null; // 不在重复记录中猜测哪一条才是基线。
        }
        return index;
    }

    private static string? Canonical(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\0'))
            return null;
        try
        {
            var path = RegPath.Parse(raw);
            return string.IsNullOrWhiteSpace(path.SubKey.Trim('\\')) ? null : path.Canonical;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string Summary(IReadOnlyList<string> paths, int count) => count switch
    {
        0 => "未指定",
        <= 3 => string.Join("、", paths),
        _ => $"{string.Join("、", paths.Take(3))} 等 {count} 项"
    };
}
