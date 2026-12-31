using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace EverDefault.Next;

/// <summary>只读当前用户或本机的明确目标。任何诊断均不携带实际键名、路径或数据。</summary>
[SupportedOSPlatform("windows")]
public static class RegistryInspector
{
    private const int QueryValue = 0x0001;
    private const int Notify = 0x0010;
    private const int MaxValueBytes = 1024 * 1024;
    private const int NotFound = 2, PathNotFound = 3;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    internal sealed record Target(RegPath Path, string? ProgId = null, string? Association = null);
    private sealed record Value(string Kind, string Data);

    public static Inspection Check(RuleBase rule, IReadOnlyList<BaselineRecord> baselines)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(baselines);
        try
        {
            var targets = Targets(rule);
            if (targets.Count == 0)
                return new(true, null, rule is NameSpaceRule
                    ? "资源管理器入口仅支持明确目录和 GUID，未扫描其他位置。"
                    : "目标无效或超出只读检查范围，请核对配置。");

            if (rule is NameSpaceRule ns)
            {
                // 只判断明确的 GUID 子项。名称或显示路径匹配可能涉及额外枚举，留给人工复核。
                int present = 0;
                var childName = Guid.Parse(ns.MatchPattern).ToString("B");
                foreach (var target in targets)
                {
                    var child = new RegPath(target.Path.Hive, target.Path.SubKey + "\\" + childName);
                    using var key = Open(child);
                    if (key != null) present++;
                }

                if (ns.Action == RuleAction.LogOnly)
                    return new(true, present == targets.Count, $"指定入口仍存在于 {present} / {targets.Count} 个位置。");
                if (ns.Action != RuleAction.Delete)
                    return new(true, null, $"检测到 {present} 个指定入口，请复核操作。");
                return new(true, present == 0, present == 0
                    ? "未发现指定的资源管理器入口。" : $"仍有 {present} 个指定入口，未删除。");
            }

            if (rule is DefaultAppRule)
            {
                // 注册表变动只触发复查。由 Windows 查询本账户的选择和实际生效结果。
                using var reader = new DefaultCatalog.Reader();
                return CheckAssociations(targets, reader.Query);
            }

            return CheckValues((CustomRegistryRule)rule, targets, baselines);
        }
        catch (Exception ex) when (ex is Win32Exception { NativeErrorCode: 5 } or UnauthorizedAccessException)
        {
            return new(false, null, "没有读取目标的权限，无法判断是否一致。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or COMException or InvalidCastException
            or InvalidDataException or DecoderFallbackException or System.Security.SecurityException)
        {
            return new(false, null, "未能完整读取目标，请稍后重试。");
        }
    }

    internal static Inspection CheckAssociations(IReadOnlyList<Target> targets, Func<string, DefaultCatalog.Choice> query)
    {
        if (targets.Count == 0) return new(true, null, "没有可观察的有效关联。");
        int different = 0, unknown = 0, denied = 0;
        var states = new byte[targets.Count];
        var handlers = new HashCode();
        int index = 0;
        foreach (var target in targets)
        {
            // The target order is fixed by this version of the rule. Compare
            // handlers in this process only, never persist an application ID.
            var result = AssociationResult.Check(new(target.Association!, target.ProgId!, "", false), query);
            states[index++] = (byte)result.State;
            handlers.Add(result.Saved, StringComparer.OrdinalIgnoreCase);
            handlers.Add(result.Effective, StringComparer.OrdinalIgnoreCase);
            if (result.State == AssociationState.Denied) denied++;
            else if (result.State == AssociationState.Unknown) unknown++;
            else if (!result.Matches) different++;
        }

        if (unknown + denied + different == 0)
            return new(true, true, $"仅观察。{targets.Count} 项用户选择与实际生效应用均符合规则。");
        var complete = unknown + denied == 0;
        var message = complete
            ? $"仅观察。{targets.Count} 项中有 {different} 项选择缺失、已失效或与规则不符，请检查 Windows 默认应用。"
            : $"仅观察。{different} 项有差异，{denied} 项无读取权限，{unknown} 项查询失败。";
        return new(complete, complete ? false : null, message)
        {
            AssociationPattern = Convert.ToHexString(SHA256.HashData(states)),
            HandlerKey = handlers.ToHashCode()
        };
    }

    private static Inspection CheckValues(CustomRegistryRule rule, IReadOnlyList<Target> targets,
        IReadOnlyList<BaselineRecord> baselines)
    {
        var byPath = new Dictionary<string, BaselineRecord?>(StringComparer.OrdinalIgnoreCase);
        if (rule.MatchType == ValueMatchType.AnyChange)
        {
            foreach (var row in baselines)
            {
                if (row == null || row.RuleId != rule.Id ||
                    !string.Equals(row.ValueName ?? "", rule.ValueName ?? "", StringComparison.OrdinalIgnoreCase) ||
                    ParsePath(row.KeyPath) is not RegPath path)
                    continue;
                var id = path.Canonical;
                if (!byPath.TryAdd(id, row))
                    byPath[id] = null;
            }
        }
        else if (rule.MatchType != ValueMatchType.Exact || rule.ExpectedData == null)
        {
            return new(true, null, "仅支持定值或基线比较，未执行其他匹配表达式。");
        }

        int different = 0;
        foreach (var target in targets)
        {
            bool exists = true;
            string? kind = rule.ExpectedKind, data = rule.ExpectedData;
            if (rule.MatchType == ValueMatchType.AnyChange)
            {
                if (!byPath.TryGetValue(target.Path.Canonical, out var baseline) || baseline == null ||
                    (baseline.Exists && (string.IsNullOrWhiteSpace(baseline.ValueKind) || baseline.Data == null)))
                    return new(true, null, "缺少唯一、完整的基线，无法判断是否一致。");
                exists = baseline.Exists;
                kind = baseline.ValueKind;
                data = baseline.Data;
            }

            var current = Read(target.Path, rule.ValueName ?? "");
            if (exists != (current != null) || (current != null &&
                (!string.IsNullOrWhiteSpace(kind) && !string.Equals(kind, current.Kind, StringComparison.OrdinalIgnoreCase)
                 || !string.Equals(data, current.Data, StringComparison.Ordinal))))
                different++;
        }

        return new(true, different == 0, different == 0
            ? $"已核对 {targets.Count} 个指定值，均一致。"
            : $"{targets.Count} 个指定值中有 {different} 个与预期不同。");
    }

    // 订阅与检查必须使用同一组目标，避免通知来自另一个用户或同名的其他键。
    internal static IReadOnlyList<Target> Targets(RuleBase rule)
    {
        var targets = new List<Target>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (rule is DefaultAppRule app)
        {
            const string extensions = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";
            const string protocols = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations";
            var sharedId = app.ProgId?.Trim();
            var protocolId = app.ResolveProtocolProgId();
            var sharedValid = AssociationFormat.IsExpectedProgId(sharedId);
            if (app.Protocols is { Count: > 0 } && !AssociationFormat.IsExpectedProgId(protocolId)) return [];
            foreach (var raw in app.Extensions ?? [])
            {
                var ext = DefaultAppRule.NormalizeExtension(raw);
                if (!AssociationFormat.IsExtension(ext)) return [];
                var subkey = $@"{extensions}\{ext}\UserChoice";
                if (!seen.Add(subkey)) continue;
                var progId = app.ProgIdMap != null && app.ProgIdMap.TryGetValue(ext, out var mapped)
                    && !string.IsNullOrWhiteSpace(mapped) ? mapped.Trim() : sharedId;
                if (!(ReferenceEquals(progId, sharedId) ? sharedValid : AssociationFormat.IsExpectedProgId(progId))) return [];
                targets.Add(new(new RegPath(RegistryHiveRoot.CurrentUser, subkey), progId, ext));
            }
            foreach (var raw in app.Protocols ?? [])
            {
                var protocol = DefaultAppRule.NormalizeProtocol(raw);
                if (!AssociationFormat.IsProtocol(protocol, raw)) return [];
                var subkey = $@"{protocols}\{protocol}\UserChoice";
                if (seen.Add(subkey))
                    targets.Add(new(new RegPath(RegistryHiveRoot.CurrentUser, subkey), protocolId, protocol));
            }
            return targets;
        }

        List<string>? paths = rule switch
        {
            CustomRegistryRule value when value.ValueName?.Contains('\0') != true => value.KeyPatterns,
            NameSpaceRule ns when ns.MatchType == NameSpaceMatchType.Guid &&
                                  Guid.TryParse(ns.MatchPattern, out _) => ns.PathPatterns,
            _ => null
        };
        foreach (var raw in paths ?? [])
        {
            if (ParsePath(raw) is not RegPath path) return [];
            if (seen.Add(path.Canonical)) targets.Add(new(path));
        }

        return targets;
    }

    private static bool ValidPart(string? text) => !string.IsNullOrWhiteSpace(text) &&
        text.Length <= 255 && text.IndexOfAny(['\0', '\\', '/', '?', '*']) < 0;

    private static RegPath? ParsePath(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 16383) return null;
        try
        {
            var path = RegPath.Parse(input);
            if (path.Hive is not (RegistryHiveRoot.CurrentUser or RegistryHiveRoot.LocalMachine) ||
                path.SubKey.Split('\\').Any(part => !ValidPart(part) ||
                    part.Equals("UserChoice", StringComparison.OrdinalIgnoreCase)))
                return null;
            return path;
        }
        catch (ArgumentException) { return null; }
    }

    // RegistryKey.GetValue 可在读取失败时返回默认值。使用原生返回码严格区分未找到和未能读取。
    internal static SafeRegistryHandle? Open(RegPath path, bool notifyOnly = false)
    {
        var root = path.Hive switch
        {
            RegistryHiveRoot.CurrentUser => unchecked((int)0x80000001),
            RegistryHiveRoot.LocalMachine => unchecked((int)0x80000002),
            _ => throw new InvalidDataException()
        };
        var code = RegOpenKeyExW((nint)root, path.SubKey, 0, notifyOnly ? Notify : QueryValue, out var key);
        if (code == 0) return key;
        key?.Dispose();
        if (code is NotFound or PathNotFound) return null;
        throw new Win32Exception(code);
    }

    private static Value? Read(RegPath path, string name)
    {
        using var key = Open(path);
        if (key == null) return null;
        uint length = 0;
        var code = RegQueryValueExW(key, name, 0, out _, null, ref length);
        if (code == NotFound) return null;
        if (code != 0) throw new Win32Exception(code);
        if (length > MaxValueBytes) throw new InvalidDataException();
        var buffer = new byte[Math.Max(1u, length)];
        code = RegQueryValueExW(key, name, 0, out int type, buffer, ref length);
        if (code == NotFound) return null;
        if (code != 0) throw new Win32Exception(code);
        if (length > buffer.Length) throw new InvalidDataException();

        // 沿用 2.x 可移植值编码，不展开环境变量。
        var bytes = buffer.AsSpan(0, (int)length);
        var kind = (RegistryValueKind)type;
        var data = kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => Utf16.GetString(bytes).TrimEnd('\0'),
            RegistryValueKind.MultiString => Utf16.GetString(bytes).TrimEnd('\0').Replace('\0', '\n'),
            RegistryValueKind.Binary => Convert.ToBase64String(bytes),
            RegistryValueKind.DWord when length == 4 => BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
            RegistryValueKind.QWord when length == 8 => BinaryPrimitives.ReadInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
            _ => throw new InvalidDataException()
        };
        return new Value(kind.ToString(), data);
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint hive, string path, int options, int access, out SafeRegistryHandle key);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out int kind,
        [Out] byte[]? data, ref uint size);
}
