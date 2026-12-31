using System.Globalization;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;

namespace EverDefault.Next;

/// <summary>编辑时只处理内存副本。旧规则中不在表单里的选项由原模型保留。</summary>
public sealed class RuleDraft
{
    private readonly RuleBase? _original;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    public RuleModule Module { get; set; } = RuleModule.DefaultApp;
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public RuleMode Mode { get; set; }
    public string Interval { get; set; } = "60";
    public string Priority { get; set; } = "0";
    public OsFamily MinOs { get; set; } = OsFamily.Win7;
    public OsFamily MaxOs { get; set; } = OsFamily.Win11;
    public string AppName { get; set; } = "";
    public string AppPath { get; set; } = "";
    public string Extensions { get; set; } = "";
    public string Protocols { get; set; } = "";
    public string ProgId { get; set; } = "";
    public string ProtocolProgId { get; set; } = "";
    public string Mappings { get; set; } = "";
    public string Keys { get; set; } = "";
    public string ValueName { get; set; } = "";
    public RuleAction Action { get; set; } = RuleAction.LogOnly;
    public ValueMatchType Match { get; set; } = ValueMatchType.Exact;
    public string Kind { get; set; } = "String";
    public string Data { get; set; } = "";
    public string EntryPaths { get; set; } = "";
    public string EntryId { get; set; } = "";
    public bool LegacyConditions { get; }

    public RuleDraft(RuleBase? source = null)
    {
        if (source == null) return;
        _original = RuleBook.Clone(source);
        Module = source.Module;
        Name = source.Name ?? "";
        Enabled = source.Enabled;
        Mode = source.Mode;
        Interval = source.IntervalSeconds.ToString(Invariant);
        Priority = source.Priority.ToString(Invariant);
        MinOs = source.MinOs;
        MaxOs = source.MaxOs;
        switch (source)
        {
            case DefaultAppRule app:
                AppName = app.AppName ?? "";
                AppPath = app.AppPath ?? "";
                Extensions = Join(app.Extensions);
                Protocols = Join(app.Protocols);
                ProgId = app.ProgId ?? "";
                ProtocolProgId = app.ProtocolProgId ?? "";
                Mappings = MapText(app);
                break;
            case CustomRegistryRule value:
                Keys = Join(value.KeyPatterns);
                ValueName = value.ValueName ?? "";
                Action = EffectiveAction(value);
                Match = value.MatchType;
                Kind = value.ExpectedKind ?? "String";
                Data = value.ExpectedData ?? "";
                LegacyConditions = !Simple(value.Action) || !Simple(value.OnMismatch) ||
                    !string.IsNullOrEmpty(value.PolicyKey) ||
                    Match is not (ValueMatchType.Exact or ValueMatchType.AnyChange) ||
                    (Match == ValueMatchType.Exact && (value.ExpectedKind == null || value.ExpectedData == null ||
                        !Kinds.Contains(Kind, StringComparer.OrdinalIgnoreCase))) ||
                    !Concrete(value.KeyPatterns);
                break;
            case NameSpaceRule entry:
                EntryPaths = Join(entry.PathPatterns);
                EntryId = entry.MatchPattern ?? "";
                LegacyConditions = entry.MatchType != NameSpaceMatchType.Guid || !Concrete(entry.PathPatterns);
                break;
        }
    }

    public RuleBase Build()
    {
        if (_original != null && Module != _original.Module)
            throw new InvalidDataException("编辑时不能切换规则类型，请另建规则。");
        if (string.IsNullOrWhiteSpace(Name) || (Name != _original?.Name && Name.Any(char.IsControl)))
            throw new InvalidDataException("请填写单行规则名称。");
        if (!int.TryParse(Interval, NumberStyles.None, Invariant, out var seconds) || seconds < 1 ||
            (Mode == RuleMode.Schedule && seconds < 5 &&
             (_original?.Mode != Mode || _original.IntervalSeconds != seconds)))
            throw new InvalidDataException("定时检查的间隔至少为 5 秒，请输入整数。");
        if (!int.TryParse(Priority, NumberStyles.AllowLeadingSign, Invariant, out var priority))
            throw new InvalidDataException("优先级必须是 32 位整数。");
        if (MinOs > MaxOs) throw new InvalidDataException("最低系统版本不能高于最高版本。");

        RuleBase rule = _original != null ? RuleBook.Clone(_original) : Module switch
        {
            RuleModule.DefaultApp => new DefaultAppRule { Action = RuleAction.LogOnly },
            RuleModule.CustomRegistry => new CustomRegistryRule(),
            RuleModule.NameSpace => new NameSpaceRule { Action = RuleAction.LogOnly },
            _ => throw new InvalidDataException("请选择规则类型。")
        };
        rule.Name = Name;
        rule.Enabled = Enabled;
        rule.Mode = Mode;
        rule.IntervalSeconds = seconds;
        rule.Priority = priority;
        rule.MinOs = MinOs;
        rule.MaxOs = MaxOs;
        switch (rule)
        {
            case DefaultAppRule app: ApplyApp(app); break;
            case CustomRegistryRule value: ApplyValue(value); break;
            case NameSpaceRule entry:
                if (_original != null && EntryId == (entry.MatchPattern ?? "") && EntryPaths == Join(entry.PathPatterns))
                    break;
                RejectLegacyEdit();
                if (!Guid.TryParse(EntryId, out var id) || id == Guid.Empty)
                    throw new InvalidDataException("请填写有效的入口 GUID。");
                entry.MatchPattern = EntryId;
                entry.PathPatterns = Paths(EntryPaths);
                break;
        }
        LegacyValidation.CheckRule(rule);
        return rule;
    }

    private void ApplyApp(DefaultAppRule app)
    {
        if (AppName != (app.AppName ?? "")) app.AppName = AppName;
        if (AppPath != (app.AppPath ?? "")) app.AppPath = AppPath;
        if (_original != null && Extensions == Join(app.Extensions) && Protocols == Join(app.Protocols) &&
            ProgId == (app.ProgId ?? "") && ProtocolProgId == (app.ProtocolProgId ?? "") && Mappings == MapText(app))
            return;
        bool extensionsChanged = Extensions != Join(app.Extensions);
        if (extensionsChanged) app.Extensions = Tokens(Extensions, true);
        if (Protocols != Join(app.Protocols)) app.Protocols = Tokens(Protocols, false);
        if (app.Extensions.Count == 0 && app.Protocols.Count == 0)
            throw new InvalidDataException("请至少填写一种扩展名或协议。");
        if (ProgId.Any(char.IsControl) || ProtocolProgId.Any(char.IsControl))
            throw new InvalidDataException("ProgId 不能包含换行或控制字符。");
        if (ProgId != (app.ProgId ?? "")) app.ProgId = ProgId;
        if (ProtocolProgId != (app.ProtocolProgId ?? "")) app.ProtocolProgId = ProtocolProgId;
        if (extensionsChanged || Mappings != MapText(app))
        {
            var extensions = app.Extensions.Select(DefaultAppRule.NormalizeExtension).ToHashSet();
            // Removing an extension in basic mode must not silently discard its advanced mapping.
            if (Mappings == MapText(app))
            {
                if (app.ProgIdMap.Keys.Any(key => !extensions.Contains(DefaultAppRule.NormalizeExtension(key))))
                    throw new InvalidDataException("已移除的扩展名仍有单独的映射，请在高级配置中核对。");
            }
            else
                ApplyMappings(app, extensions);
        }
        if (app.Extensions.Any(ext => app.ResolveProgId(ext) == null))
            throw new InvalidDataException("每个扩展名都需有通用或单独指定的 ProgId。");
        if (app.Protocols.Count > 0 && app.ResolveProtocolProgId() == null)
            throw new InvalidDataException("填写协议后，还需填写协议 ProgId。");
    }

    private void ApplyMappings(DefaultAppRule app, HashSet<string> extensions)
    {
        app.ProgIdMap = [];
        foreach (var line in Lines(Mappings))
        {
            int separator = line.IndexOf('=');
            if (separator <= 0 || string.IsNullOrWhiteSpace(line[(separator + 1)..]) || line.Any(char.IsControl))
                throw new InvalidDataException("每行映射应为 .扩展名=ProgId。");
            var key = DefaultAppRule.NormalizeExtension(line[..separator]);
            if (key == null || !extensions.Contains(key) || !app.ProgIdMap.TryAdd(key, line[(separator + 1)..]))
                throw new InvalidDataException("映射的扩展名必须已列出且不能重复。");
        }
    }

    private void ApplyValue(CustomRegistryRule value)
    {
        var originalKind = value.ExpectedKind ?? "String";
        var sameData = Kind == originalKind && Data == (value.ExpectedData ?? "");
        if (_original != null && Keys == Join(value.KeyPatterns) && ValueName == (value.ValueName ?? "") &&
            Action == EffectiveAction(value) && Match == value.MatchType && sameData)
            return;
        RejectLegacyEdit();
        if (!Simple(Action) || Match is not (ValueMatchType.AnyChange or ValueMatchType.Exact))
            throw new InvalidDataException("请选择受支持的操作与匹配条件。");
        value.KeyPatterns = Paths(Keys);
        if (ValueName.Contains('\0') || ValueName.Length > 16383)
            throw new InvalidDataException("值名称无效或过长。");
        if (ValueName != (value.ValueName ?? "")) value.ValueName = ValueName;
        if (_original == null || Action != EffectiveAction(value)) value.Action = value.OnMismatch = Action;
        if (Match == ValueMatchType.Exact)
        {
            var valid = Kind.ToUpperInvariant() switch
            {
                "STRING" => ValidString(Data),
                "DWORD" => int.TryParse(Data, NumberStyles.AllowLeadingSign, Invariant, out var i) && i.ToString(Invariant) == Data,
                "QWORD" => long.TryParse(Data, NumberStyles.AllowLeadingSign, Invariant, out var n) && n.ToString(Invariant) == Data,
                _ => false
            };
            if (!valid)
                throw new InvalidDataException("请使用有效的字符串（最多 8191 个字符）或无前导零的有符号十进制整数。");
            value.ExpectedKind = Kind;
            value.ExpectedData = Data;
        }
        value.MatchType = Match;
    }

    private static bool ValidString(string text)
    {
        if (text.Length > 8191 || text.Contains('\0')) return false;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) return false;
            i++;
        }
        return true;
    }

    private void RejectLegacyEdit()
    {
        if (LegacyConditions)
            throw new InvalidDataException("此旧版条件只能保留原样，请另建规则。");
    }

    private static readonly string[] Kinds = ["String", "DWord", "QWord"];
    private static bool Simple(RuleAction action) => action is RuleAction.LogOnly or RuleAction.Restore;
    private static RuleAction EffectiveAction(CustomRegistryRule rule) =>
        rule.OnMismatch == RuleAction.Restore ? rule.Action : rule.OnMismatch;
    private static string Join(IEnumerable<string> items) => string.Join("\r\n", items);
    private static string MapText(DefaultAppRule app) => Join(app.ProgIdMap.Select(p => $"{p.Key}={p.Value}"));
    private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    public (IReadOnlyList<string> Files, IReadOnlyList<string> Links) AssociationTargets() =>
        (Tokens(Extensions, true), Tokens(Protocols, false));

    private static List<string> Tokens(string input, bool ext)
    {
        var values = new List<string>();
        var seen = new HashSet<string>();
        foreach (var raw in input.Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var part = ext ? DefaultAppRule.NormalizeExtension(raw) : DefaultAppRule.NormalizeProtocol(raw);
            if (part is null or "." || part.Length > 255 || part.Any(char.IsControl) ||
                part.IndexOfAny(['\\', '/', ':', '*', '?', '=', '<', '>', '|', '"']) >= 0 ||
                (ext ? part[1] == '.' || part[^1] == '.' : raw.EndsWith("::", StringComparison.Ordinal)) ||
                (!ext && !Uri.CheckSchemeName(part)) || !seen.Add(part))
                throw new InvalidDataException("扩展名或协议格式错误或重复，请检查。");
            values.Add(part);
        }
        return values;
    }

    private static List<string> Paths(string text)
    {
        var paths = Lines(text).ToList();
        if (!Concrete(paths)) throw new InvalidDataException("每行请填写一个具体的 HKCU 或 HKLM 路径，不能有通配符或重复路径。");
        return paths;
    }

    private static bool Concrete(List<string> paths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (raw != raw.Trim() || raw.Length > 16383 || raw.Any(char.IsControl) ||
                raw.IndexOfAny(['/', '*', '?']) >= 0 || raw.Split('\\', 2)[0].EndsWith(' '))
                return false;
            RegPath path;
            try { path = RegPath.Parse(raw); }
            catch (ArgumentException) { return false; }
            if (path.Hive is not (RegistryHiveRoot.CurrentUser or RegistryHiveRoot.LocalMachine) ||
                path.SubKey.Split('\\').Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 255 ||
                    p.Equals("UserChoice", StringComparison.OrdinalIgnoreCase)) || !seen.Add(path.Canonical))
                return false;
        }
        return paths.Count > 0;
    }
}
