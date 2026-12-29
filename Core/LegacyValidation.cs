using EverDefault.Core.Model;

namespace EverDefault.Next;

internal static class LegacyValidation
{
    // 导出文档的枚举是名称。Enum.TryParse 还接受数字、逗号组合，而旧映射器
    // 会在失败后静默选择默认值，因此先检查是否为单个已知名称。
    private static void Name<T>(string? text) where T : struct, Enum
    {
        if (text is null || !Enum.TryParse<T>(text, true, out var value) ||
            !string.Equals(text, Enum.GetName(value), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"导出规则包含未知 {typeof(T).Name}。");
    }

    public static void CheckDto(RuleDto dto)
    {
        Name<RuleModule>(dto.Kind);
        Name<RuleMode>(dto.Mode);
        Name<RuleAction>(dto.Action);
        Name<OsFamily>(dto.MinOs);
        Name<OsFamily>(dto.MaxOs);
        if (dto.NameSpaceMatchType != null) Name<NameSpaceMatchType>(dto.NameSpaceMatchType);
        if (dto.DeleteScope != null) Name<NameSpaceDeleteScope>(dto.DeleteScope);
        if (dto.ValueMatchType != null) Name<ValueMatchType>(dto.ValueMatchType);
        if (dto.OnMismatch != null) Name<RuleAction>(dto.OnMismatch);
        if (dto.IntervalSeconds < 1 || dto.Protocols?.Any(p => DefaultAppRule.NormalizeProtocol(p) == null) == true)
            throw new InvalidDataException("导出规则的时间间隔或协议无效。");
    }

    // 离线副本的枚举是整数。只校验数据结构，目标是否适用交给后续分析。
    public static void CheckRule(RuleBase rule)
    {
        if (!Enum.IsDefined(rule.Mode) || !Enum.IsDefined(rule.Action) ||
            !Enum.IsDefined(rule.MinOs) || !Enum.IsDefined(rule.MaxOs) ||
            rule.MinOs > rule.MaxOs || rule.IntervalSeconds < 1)
            throw new InvalidDataException("规则的模式、操作、系统范围或时间间隔无效。");

        static bool Invalid(List<string>? entries) => entries is null || entries.Any(string.IsNullOrWhiteSpace);
        var valid = rule switch
        {
            DefaultAppRule app => !Invalid(app.Extensions) && !Invalid(app.Protocols) && app.ProgIdMap != null,
            NameSpaceRule ns => !Invalid(ns.PathPatterns) && Enum.IsDefined(ns.MatchType) && Enum.IsDefined(ns.DeleteScope),
            CustomRegistryRule custom => !Invalid(custom.KeyPatterns) &&
                Enum.IsDefined(custom.MatchType) && Enum.IsDefined(custom.OnMismatch),
            _ => false
        };
        if (!valid)
            throw new InvalidDataException("规则包含无效的集合或模块选项。");
    }
}
