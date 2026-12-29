using EverDefault.Core.Model;

namespace EverDefault.Next;

/// <summary>Read-only capture for a single explicitly selected application preference rule.</summary>
public static class BaselineCapture
{
    public static IReadOnlyList<ValueTarget> Targets(CustomRegistryRule rule)
    {
        if (rule == null || rule.Id == Guid.Empty || rule.MatchType != ValueMatchType.AnyChange ||
            rule.Action is not (RuleAction.LogOnly or RuleAction.Restore) ||
            rule.OnMismatch is not (RuleAction.LogOnly or RuleAction.Restore) ||
            !string.IsNullOrEmpty(rule.PolicyKey))
            throw new InvalidDataException("只能为按基线观察或还原的应用偏好采集基线。");
        if (rule.KeyPatterns is not { Count: >= 1 and <= 32 })
            throw new InvalidDataException("请指定 1 至 32 个具体路径。");

        const string shortRoot = @"HKCU\";
        const string longRoot = @"HKEY_CURRENT_USER\";
        var targets = new List<ValueTarget>(rule.KeyPatterns.Count);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in rule.KeyPatterns)
        {
            // Validate the literal path. Never trim it, expand a pattern or infer the hive.
            string? subKey = path?.StartsWith(shortRoot, StringComparison.OrdinalIgnoreCase) == true
                ? path[shortRoot.Length..]
                : path?.StartsWith(longRoot, StringComparison.OrdinalIgnoreCase) == true
                    ? path[longRoot.Length..] : null;
            if (subKey == null || !paths.Add(subKey))
                throw new InvalidDataException("基线目标必须是当前用户下不重复的具体路径。");
            var target = new ValueTarget(subKey, rule.ValueName);
            if (!ProtectionPolicy.IsAllowed(target))
                throw new InvalidDataException("只允许为当前用户的普通应用偏好采集基线。");
            targets.Add(target);
        }
        return targets.AsReadOnly();
    }

    public static PreviewData Capture(PreviewData data, Guid ruleId, IValueStore store, DateTime nowUtc)
    {
        if (data?.Rules == null || data.Baselines == null || store == null || ruleId == Guid.Empty ||
            nowUtc.Kind != DateTimeKind.Utc)
            throw new InvalidDataException("采集基线需要有效的规则、读取权限和 UTC 时间。");

        // Detach mutable source objects and check IDs before reading any preference.
        var copy = RuleBook.Snapshot(data);
        if (copy.Rules.FirstOrDefault(candidate => candidate.Id == ruleId) is not CustomRegistryRule rule)
            throw new InvalidDataException("未找到所选的自定义规则。");
        var targets = Targets(rule);
        var rows = copy.Baselines.Where(row => row.RuleId != ruleId).ToList();
        if (rows.Count + targets.Count > 100_000)
            throw new InvalidDataException("采集后基线数量将超出版本上限。");

        for (var i = 0; i < targets.Count; i++)
        {
            ProtectedValue value;
            try { value = store.Read(targets[i]); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new InvalidDataException("未能完整读取全部目标，原基线已保留。");
            }
            if (!ProtectionPolicy.Valid(value))
                throw new InvalidDataException("目标类型或数据不支持无损还原，原基线已保留。");
            rows.Add(new BaselineRecord
            {
                RuleId = ruleId, KeyPath = rule.KeyPatterns[i], ValueName = targets[i].Name,
                Exists = value.Exists, ValueKind = value.Kind, Data = value.Data, CapturedUtc = nowUtc
            });
        }
        return copy with { Baselines = rows.AsReadOnly() };
    }
}
