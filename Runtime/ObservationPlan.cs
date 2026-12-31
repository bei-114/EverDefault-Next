using EverDefault.Core.Model;

namespace EverDefault.Next;

// Shared by the read-only login decision and the running worker. Input is a
// private, verified archive load with unique IDs. Neither path grants writes.
internal static class ObservationPlan
{
    public static void ApplyPauses(PreviewData data, PauseOverrides? overrides)
    {
        if (overrides == null) return;
        if (overrides.Global is { } until) data.Settings!.PauseUntilUtc = until;
        if (overrides.Rules.Count == 0) return;
        int applied = 0;
        foreach (var rule in data.Rules)
        {
            if (!overrides.Rules.TryGetValue(rule.Id, out var deadline)) continue;
            rule.PausedUntilUtc = deadline;
            applied++;
        }
        if (applied != overrides.Rules.Count)
            throw new InvalidOperationException("暂停的规则不在当前版本中。");
    }

    // Partition before building previews, conflict maps or baseline indexes.
    // The full immutable edition is still used for the editor and manual review.
    public static PreviewData Owned(PreviewData data, bool split)
    {
        if (!split || !data.Rules.Any(r => r is DefaultAppRule)) return data;
        var rules = data.Rules.Where(r => r is not DefaultAppRule).ToArray();
        if (data.Baselines.Count == 0) return data with { Rules = rules };
        var ids = rules.Select(rule => rule.Id).ToHashSet();
        return data with { Rules = rules, Baselines = data.Baselines.Where(b => ids.Contains(b.RuleId)).ToArray() };
    }

    public static IEnumerable<RuleBase> Candidates(PreviewData owned, DateTime now, OsFamily system,
        bool includePaused)
    {
        var family = owned.Settings?.OsOverride is OsFamily.Win7 or OsFamily.Win8 or OsFamily.Win10 or OsFamily.Win11
            ? owned.Settings.OsOverride : system;
        var rows = PreviewEngine.Analyze(owned, now, family);
        for (int i = 0; i < rows.Count; i++)
            if (rows[i].State is ReviewState.Ready or ReviewState.Review ||
                (includePaused && rows[i].State == ReviewState.Paused))
                yield return owned.Rules[i];
    }
}
