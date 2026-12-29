using System.Globalization;
using EverDefault.Core.Model;

namespace EverDefault.Next;

/// <summary>
/// 只从已导入的配置生成完整的还原计划。此处和实际写入、撤销时共用同一目标与值校验。
/// </summary>
public static class ProtectionPolicy
{
    public static IReadOnlyList<string> AllowedNames { get; } = Array.AsReadOnly(new[]
    {
        "UI", "UIMode", "UIScale", "UITheme", "Appearance", "Theme", "ThemeMode", "DarkMode", "UseDarkMode",
        "Color", "ColorMode", "ColorScheme", "AccentColor", "BackgroundColor", "ForegroundColor", "TextColor",
        "Font", "FontName", "FontFamily", "FontSize", "FontWeight", "TextSize", "TextScale",
        "Zoom", "ZoomLevel", "Scale", "ScaleFactor", "Scaling", "Language", "UILanguage", "Locale",
        "Layout", "LayoutMode", "Size", "Width", "Height", "WindowSize", "WindowWidth", "WindowHeight",
        "IconSize", "ToolbarSize", "Count"
    });

    private static readonly HashSet<string> Names = new(AllowedNames, StringComparer.OrdinalIgnoreCase);
    private static readonly string[] RestrictedParts =
    [
        "microsoft", "windows", "userchoice", "classes", "policies", "policy", "wow6432node", "wowaa32node",
        "currentversion", "currentcontrolset", "registeredapplications", "capabilities", "fileassoc", "urlassoc",
        "apppaths", "openwith", "protocol", "clsid", "typelib", "inprocserver", "localserver", "shell",
        "winlogon", "startup", "autostart", "autorun", "runonce", "logon", "service", "script", "command",
        "executable", "debugger", "credential", "password", "token", "secret", "security", "certificate",
        "authentication", "vault", "keychain", "taskcache", "imagefileexecutionoptions"
    ];
    private static readonly string[] ExecutableSuffixes =
        [".exe", ".dll", ".cmd", ".bat", ".ps1", ".vbs", ".js", ".msi", ".scr"];

    public static bool IsAllowed(ValueTarget target)
    {
        if (target == null || !Names.Contains(target.Name) || target.SubKey is not { Length: >= 1 and <= 32767 })
            return false;

        var parts = target.SubKey.Split('\\');
        if (parts.Length < 3 || !parts[0].Equals("Software", StringComparison.OrdinalIgnoreCase))
            return false;

        // 按原路径校验，不折叠重复分隔符、点、空格或根名别名。
        foreach (var part in parts.Skip(1))
        {
            if (part.Length is 0 or > 255 || !char.IsLetterOrDigit(part[0]) || part[^1] is ' ' or '.' ||
                part.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or '-' or '_' or '.' or '(' or ')')))
                return false;

            var key = string.Concat(part.Where(char.IsLetterOrDigit)).ToLowerInvariant();
            if (key is "run" or "runservices" or "system" or "software" or "clients" or "applications" or
                "environment" or "explorer" or "cmd" or "exe" or "dll" or "bat" or "vbs" or "ps1" or
                "hkcu" or "hklm" or "hkcr" or "hku" or "hkcc" || key.StartsWith("hkey", StringComparison.Ordinal) ||
                RestrictedParts.Any(word => key.Contains(word, StringComparison.Ordinal)) ||
                ExecutableSuffixes.Any(suffix => part.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        return true;
    }

    public static bool Valid(ProtectedValue value)
    {
        if (value == null)
            return false;
        if (!value.Exists)
            return value.Kind == null && value.Data == null;
        if (value.Data is not string data)
            return false;

        // 与只读检查器的有符号十进制表示一致，确保写回再读取不会改变字面量。
        var invariant = CultureInfo.InvariantCulture;
        return value.Kind switch
        {
            "String" => ValidString(data),
            "DWord" => int.TryParse(data, NumberStyles.AllowLeadingSign, invariant, out var i) &&
                       i.ToString(invariant) == data,
            "QWord" => long.TryParse(data, NumberStyles.AllowLeadingSign, invariant, out var n) &&
                       n.ToString(invariant) == data,
            _ => false
        };
    }

    private static bool ValidString(string text)
    {
        if (text.Length >= 8192 || text.Contains('\0'))
            return false;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
                continue;
            if (!char.IsSurrogatePair(text, i))
                return false;
            i++;
        }
        return true;
    }

    public static ProtectionPlan Plan(RuleBase rule, IReadOnlyList<BaselineRecord> baselines)
    {
        static ProtectionPlan Reject(string message) => new([], message);
        if (rule is not CustomRegistryRule custom || !rule.Enabled || rule.Id == Guid.Empty)
            return Reject("仅可为已启用且有编号的自定义注册表规则生成还原计划。");
        if (rule.Action != RuleAction.Restore || custom.OnMismatch != RuleAction.Restore ||
            !string.IsNullOrEmpty(custom.PolicyKey))
            return Reject("只支持还原普通应用设置，不能执行其他操作。");
        if (custom.MatchType is not (ValueMatchType.AnyChange or ValueMatchType.Exact))
            return Reject("仅支持指定完整值或按基线还原。");
        if (custom.KeyPatterns is not { Count: >= 1 and <= 32 })
            return Reject("每条规则需指定 1 至 32 个具体路径。");

        var targets = new List<ValueTarget>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in custom.KeyPatterns)
        {
            var path = SubKey(raw);
            if (path == null || !IsAllowed(new ValueTarget(path, custom.ValueName)))
                return Reject("只允许当前用户 Software 下的厂商和应用子项，且值名须在允许列表内。");
            if (!paths.Add(path))
                return Reject("规则中有重复目标，请检查路径别名和大小写。");
            targets.Add(new ValueTarget(path, custom.ValueName));
        }

        var values = new List<PlannedValue>(targets.Count);
        if (custom.MatchType == ValueMatchType.Exact)
        {
            var exact = new ProtectedValue(true, Kind(custom.ExpectedKind), custom.ExpectedData);
            if (!Valid(exact))
                return Reject("指定值需要完整的 String、DWord 或 QWord 类型及可无损还原的数据。");
            foreach (var target in targets)
                values.Add(new(target, exact));
        }
        else
        {
            var byPath = new Dictionary<string, BaselineRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in baselines ?? [])
            {
                if (record == null || record.RuleId != rule.Id ||
                    !string.Equals(record.ValueName, custom.ValueName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var path = SubKey(record.KeyPath);
                if (path == null || !paths.Contains(path))
                    continue;
                if (!byPath.TryAdd(path, record))
                    return Reject("同一目标有多条基线，无法唯一确定还原内容。");
            }

            foreach (var target in targets)
            {
                if (!byPath.TryGetValue(target.SubKey, out var record))
                    return Reject("部分目标没有对应基线，不能推断原值不存在。");
                var desired = new ProtectedValue(record.Exists, Kind(record.ValueKind), record.Data);
                if (!Valid(desired))
                    return Reject("基线记录不完整、相互矛盾或无法无损还原。");
                values.Add(new(target, desired));
            }
        }

        return new(values.AsReadOnly());
    }

    private static string? SubKey(string? fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
            return null;
        const string shortRoot = @"HKCU\";
        const string longRoot = @"HKEY_CURRENT_USER\";
        if (fullPath.StartsWith(shortRoot, StringComparison.OrdinalIgnoreCase))
            return fullPath[shortRoot.Length..];
        return fullPath.StartsWith(longRoot, StringComparison.OrdinalIgnoreCase)
            ? fullPath[longRoot.Length..] : null;
    }

    private static string? Kind(string? value) => value?.ToUpperInvariant() switch
    {
        "STRING" => "String",
        "DWORD" => "DWord",
        "QWORD" => "QWord",
        _ => value
    };
}
