using EverDefault.Core.Model;
using EverDefault.Core.Util;

namespace EverDefault.Next;

/// <summary>按目标保存参与行。每个目标只与首个可比较的结果对照，不生成两两冲突报告。</summary>
internal sealed class AnalysisConflicts
{
    private readonly record struct Outcome(RuleAction Action, ValueMatchType Match, string? Data, string? Kind,
        bool? BaselineExists = null)
    {
        public bool MissingBaseline =>
            Action == RuleAction.Restore && Match == ValueMatchType.AnyChange && BaselineExists == null;

        public bool Matches(Outcome other, StringComparison comparison) =>
            Action == other.Action && Match == other.Match && BaselineExists == other.BaselineExists &&
            string.Equals(Data, other.Data, comparison) &&
            string.Equals(Kind, other.Kind, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct Claim(int Row, Outcome Desired);

    private readonly Dictionary<string, List<Claim>> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, List<Claim>>> _values = new(StringComparer.OrdinalIgnoreCase);

    public void AddApp(int row, string target, string? progId)
    {
        Add(_apps, row, target, new(RuleAction.Restore, ValueMatchType.Exact, progId, null));
    }

    public void AddValue(int row, string path, CustomRegistryRule rule, RuleAction action, bool explicitValue,
        BaselineRecord? baseline)
    {
        var name = rule.ValueName ?? "";
        if (!_values.TryGetValue(name, out var paths))
            _values.Add(name, paths = new(StringComparer.OrdinalIgnoreCase));

        var desired = new Outcome(action, rule.MatchType, rule.ExpectedData, rule.ExpectedKind);
        if (action == RuleAction.Restore && !explicitValue)
        {
            // 仅完整且明确存在的记录才有可比较的值。明确缺失与没有记录是不同状态。
            desired = baseline is { Exists: true }
                ? new(action, ValueMatchType.AnyChange, baseline.Data, baseline.ValueKind, true)
                : new(action, ValueMatchType.AnyChange, null, null, baseline?.Exists);
        }
        Add(paths, row, path, desired);
    }

    private static void Add(Dictionary<string, List<Claim>> targets, int row, string key, Outcome outcome)
    {
        if (!targets.TryGetValue(key, out var claims))
            targets.Add(key, claims = []);
        if (claims.Count == 0 || claims[^1].Row != row)
            claims.Add(new(row, outcome));
    }

    public void Apply(RulePreview[] results)
    {
        // 一条规则可能因后续目标无效而整体被阻止，必须在所有字段检查完成后再筛选。
        bool Inactive(Claim c) => results[c.Row].State is
            ReviewState.Paused or ReviewState.Disabled or ReviewState.Blocked;

        bool MarkConflicts(List<Claim> claims, string reason, StringComparison comparison)
        {
            if (claims.Count < 2)
                return false;

            // 缺基线时不能推断还原内容，但还原和删除等不同操作仍有冲突。
            var action = claims[0].Desired.Action;
            if (claims.All(c => c.Desired.Action == action))
                claims.RemoveAll(c => c.Desired.MissingBaseline);
            if (claims.Count < 2)
                return false;

            var first = claims[0].Desired;
            if (claims.All(c => first.Matches(c.Desired, comparison)))
                return false;

            foreach (var claim in claims)
            {
                var prior = results[claim.Row];
                if (prior.State != ReviewState.Conflict)
                    results[claim.Row] = prior with { State = ReviewState.Conflict, Reason = reason };
            }
            return true;
        }

        foreach (var (key, claims) in _apps)
        {
            claims.RemoveAll(Inactive);
            MarkConflicts(claims, $"{key} 指向不同的默认应用，请核对保留哪一条规则。",
                StringComparison.OrdinalIgnoreCase);
        }

        foreach (var paths in _values.Values)
        {
            // 通配符不展开。只考虑当前可参与的路径，提示可能重叠的同名值。
            var hasWildcard = false;
            foreach (var (path, claims) in paths)
            {
                claims.RemoveAll(Inactive);
                hasWildcard |= claims.Count > 0 && Wildcard.HasWildcard(path);
            }

            foreach (var (path, claims) in paths)
            {
                if (MarkConflicts(claims, "相同路径和注册表值的条件、还原目标或操作不同，请核对。",
                        StringComparison.Ordinal) || !hasWildcard || Wildcard.HasWildcard(path))
                    continue;

                foreach (var claim in claims)
                {
                    if (results[claim.Row].State == ReviewState.Ready)
                        results[claim.Row] = results[claim.Row] with
                        {
                            State = ReviewState.Review,
                            Reason = "其他同名值规则带有通配符，请确认范围是否重叠。"
                        };
                }
            }
        }
    }
}
