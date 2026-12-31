using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using EverDefault.Core.Model;

namespace EverDefault.Next;

/// <summary>只预览用户选中的 2.x 导出文档或离线副本。不会探测本机数据目录。</summary>
public static class LegacyReader
{
    public const int MaxFileBytes = 16 * 1024 * 1024;
    public const int MaxRules = 10_000;
    private const int MaxBaselines = 100_000;
    private const int MaxTargets = 4_096;

    // 2.x TypeNameHandling.Objects 只给对象加类型名，不给数组和 ProgIdMap 加。
    // 类型标记仅作为固定格式的判别值，绝不用于加载程序集。
    private const string AppType = "EverDefault.Core.Model.DefaultAppRule, EverDefault.Core";
    private const string NamespaceType = "EverDefault.Core.Model.NameSpaceRule, EverDefault.Core";
    private const string CustomType = "EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core";
    private const string SettingsType = "EverDefault.Core.Model.AppSettings, EverDefault.Core";
    private const string BaselineType = "EverDefault.Core.Model.BaselineRecord, EverDefault.Core";

    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };

    public static PreviewData Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("请先选择 2.x 导出文件或离线副本目录。");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var liveData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EverDefault");
        if (full.Equals(liveData, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请先复制 2.x 的数据目录，再选择离线副本，避免读取正在更新的文件。");
        var name = Path.GetFileName(full);
        var attributes = CheckedAttributes(full);
        var warnings = new List<string>();
        var rules = new List<RuleBase>();
        var baselines = new List<BaselineRecord>();
        AppSettings? settings = null;
        try
        {
            if ((attributes & FileAttributes.Directory) == 0)
            {
                ReadExport(ReadBytes(full).Span, rules);
                warnings.Add("2.x 导出文件不保留规则 ID 和单项暂停时间。预览已生成新 ID，不代表原规则未暂停。");
                warnings.Add("导出文件不包含全局设置和基线。未提供的基线状态未知。");
            }
            else
            {
                EnsureStablePair(full);
                // Keep an offline snapshot stable across the subsequent reads.
                // Live monitoring deliberately never takes this handle.
                var rulePath = Path.Combine(full, "rules.json");
                using var snapshot = OpenRead(rulePath);
                using (var raw = Parse(ReadBytes(snapshot)))
                    ReadRules(raw.RootElement, rules);

                using (var config = Optional(full, "settings.json"))
                {
                    if (config is null)
                        warnings.Add("缺少 settings.json，无法确认全局保护与暂停状态。");
                    else
                        settings = ReadSettings(config.RootElement);
                }

                using (var history = Optional(full, "baselines.json"))
                {
                    if (history is null)
                        warnings.Add("缺少 baselines.json，所有基线状态未知。");
                    else
                        ReadBaselines(history.RootElement, rules, baselines, warnings);
                }
                EnsureStablePair(full, waitForWriter: false);
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("2.x JSON 内容不完整、字段重复或字段类型不匹配。", ex);
        }
        // Fields ending in Utc in 2.x may be offset ISO timestamps. System.Text.Json
        // converts these to Local, while the scheduler compares UTC ticks.
        static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Local
            ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc);
        if (settings?.PauseUntilUtc is DateTime global) settings.PauseUntilUtc = Utc(global);
        foreach (var rule in rules)
        {
            rule.CreatedUtc = Utc(rule.CreatedUtc);
            rule.UpdatedUtc = Utc(rule.UpdatedUtc);
            if (rule.PausedUntilUtc is DateTime until) rule.PausedUntilUtc = Utc(until);
        }
        foreach (var row in baselines) row.CapturedUtc = Utc(row.CapturedUtc);
        return new PreviewData(name.Length == 0 ? "离线副本" : name,
            rules.AsReadOnly(), baselines.AsReadOnly(), settings, warnings.AsReadOnly());
    }

    // 2.x commits rules and baselines under one exclusive lock. The lock
    // file survives a successful commit, the pending marker does not.
    // Never acquire a write lock, create a missing file or recover 2.x data.
    public static void EnsureStablePair(string directory, bool waitForWriter = true)
    {
        var path = Path.Combine(directory, "rules.json.pair.lock");
        // A regular 2.x save briefly holds the file exclusively. Do not
        // mistake that for an abandoned transaction on the first attempt.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var flags = new FileInfo(path).Attributes;
                if (flags == (FileAttributes)(-1)) break;
                if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("2.x 的规则锁文件无效。");
                using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                break;
            }
            catch (FileNotFoundException) { break; }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33)
            {
                if (!waitForWriter || attempt == 3) throw new IOException("2.x 正在更新规则和基线，请稍后重试。", e);
                Thread.Sleep(10 << attempt);
            }
        }
        if (new FileInfo(Path.Combine(directory, "rules.json.pending")).Attributes != (FileAttributes)(-1))
            throw new InvalidDataException("2.x 的规则和基线尚未完成保存。请等待原版保存或恢复完成后再试。");
    }

    private static FileAttributes CheckedAttributes(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("请直接选择普通文件或目录，离线副本不读取链接。");
        return attributes;
    }

    private static JsonDocument? Optional(string directory, string file)
    {
        try { return Open(Path.Combine(directory, file)); }
        catch (FileNotFoundException) { return null; }
    }

    private static FileStream OpenRead(string path)
    {
        if ((CheckedAttributes(path) & FileAttributes.Directory) != 0)
            throw new InvalidDataException($"{Path.GetFileName(path)} 应为文件。");
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static ReadOnlyMemory<byte> ReadBytes(string path)
    {
        using var stream = OpenRead(path);
        return ReadBytes(stream);
    }

    private static ReadOnlyMemory<byte> ReadBytes(FileStream stream)
    {
        var length = stream.Length;
        if (length is <= 0 or > MaxFileBytes)
            throw new InvalidDataException($"{Path.GetFileName(stream.Name)} 为空或超过 16 MiB。");

        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new IOException("读取期间文件发生变化，请重新选择稳定的离线副本。");
        var offset = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
        return bytes.AsMemory(offset);
    }

    private static JsonDocument Open(string path) => Parse(ReadBytes(path));

    private static JsonDocument Parse(ReadOnlyMemory<byte> bytes) =>
        JsonDocument.Parse(bytes, new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
            MaxDepth = Strict.MaxDepth
        });

    private static void ArrayOf(JsonElement array, string name, int limit)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > limit)
            throw new InvalidDataException($"{name} 应为不超过 {limit} 项的数组。");
    }

    private static void CheckRecord(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("记录必须是 JSON 对象。");

        foreach (var field in record.EnumerateObject())
        {
            if (field.Value.ValueKind == JsonValueKind.Array)
                ArrayOf(field.Value, field.Name, MaxTargets);
            if (field.NameEquals("ProgIdMap") && field.Value.ValueKind == JsonValueKind.Object)
            {
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in field.Value.EnumerateObject())
                {
                    var key = DefaultAppRule.NormalizeExtension(pair.Name);
                    if (key is null || pair.Name.StartsWith('$') || !keys.Add(key) || keys.Count > MaxTargets ||
                        pair.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pair.Value.GetString()))
                        throw new InvalidDataException("ProgIdMap 有无效、重复或过多的映射。");
                }
            }
        }
    }

    // Unlike RuleDocument, missing Version and Rules must not acquire valid defaults.
    private sealed record Portable(int Version, List<RuleDto>? Rules, DateTime ExportedUtc);

    private static void ReadExport(ReadOnlySpan<byte> bytes, List<RuleBase> rules)
    {
        // Bound collections before the serializer allocates them. Portable v1
        // contains one root array, rule objects and their target lists/maps.
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = Strict.MaxDepth });
        int count = 0, targets = 0;
        while (reader.Read())
        {
            if (reader.CurrentDepth == 2 && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("规则必须为 JSON 对象。");
                if (++count > MaxRules) throw new InvalidDataException($"Rules 不能超过 {MaxRules} 项。");
            }
            if (reader.CurrentDepth == 3 && reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
                targets = 0;
            if (reader.CurrentDepth == 4 && reader.TokenType is JsonTokenType.String or JsonTokenType.Null &&
                ++targets > MaxTargets)
                throw new InvalidDataException($"每个规则目标列表或映射不能超过 {MaxTargets} 项。");
        }

        var document = JsonSerializer.Deserialize<Portable>(bytes, Strict);
        if (document is not { Version: 1, Rules: not null } || document.Rules.Count != count)
            throw new InvalidDataException("所选文件应为含 Version 1 和 Rules 的 2.x 导出文档。");

        rules.EnsureCapacity(count);
        foreach (var dto in document.Rules)
        {
            if (dto == null) throw new InvalidDataException("规则必须为 JSON 对象。");
            if (dto.ProgIdMap != null) LegacyValidation.CheckMap(dto.ProgIdMap);
            // 旧映射器会把拼错的枚举静默替换成默认值，预览前必须先校验。
            LegacyValidation.CheckDto(dto);
            var rule = RuleDocumentMapper.ToRule(dto, out var error);
            if (rule is null)
                throw new InvalidDataException(error);
            LegacyValidation.CheckRule(rule);
            rules.Add(rule);
        }
    }

    private static void ReadRules(JsonElement array, List<RuleBase> rules)
    {
        ArrayOf(array, "rules.json", MaxRules);
        var ids = new HashSet<Guid>();
        foreach (var item in array.EnumerateArray())
        {
            CheckRecord(item);
            if (!item.TryGetProperty("Id", out var id) || id.ValueKind != JsonValueKind.String ||
                !id.TryGetGuid(out var guid) || guid == Guid.Empty || !ids.Add(guid))
                throw new InvalidDataException("离线规则 ID 缺失、无效或重复。");

            var node = JsonObject.Create(item)!;
            var type = TypeTag(node);
            RuleBase rule = type switch
            {
                AppType => node.Deserialize<DefaultAppRule>(Strict)!,
                NamespaceType => node.Deserialize<NameSpaceRule>(Strict)!,
                CustomType => node.Deserialize<CustomRegistryRule>(Strict)!,
                _ => throw new InvalidDataException("离线规则的 $type 缺失或不受支持。")
            };
            if (item.TryGetProperty("Module", out var module) &&
                (module.ValueKind != JsonValueKind.Number ||
                 !module.TryGetInt32(out var number) || number != (int)rule.Module))
                throw new InvalidDataException("规则的 Module 与 $type 不一致。");
            LegacyValidation.CheckRule(rule);
            if (rule is DefaultAppRule app && app.ProgIdMap.Count != 0)
                app.ProgIdMap = app.ProgIdMap.ToDictionary(
                    pair => DefaultAppRule.NormalizeExtension(pair.Key), pair => pair.Value.Trim());
            rules.Add(rule);
        }
    }

    private static string? TypeTag(JsonObject node)
    {
        if (!node.TryGetPropertyValue("$type", out var tag))
            return null;
        node.Remove("$type");
        if (tag is not JsonValue value || !value.TryGetValue<string>(out var text) || text is null)
            throw new InvalidDataException("无效的 $type 标记。");
        return text;
    }

    private static T ReadFixed<T>(JsonElement item, string expected) where T : class
    {
        CheckRecord(item);
        var node = JsonObject.Create(item)!;
        if (TypeTag(node) is { } tag && tag != expected)
            throw new InvalidDataException("设置或基线的 $type 与文件不匹配。");
        return node.Deserialize<T>(Strict)!;
    }

    private static AppSettings ReadSettings(JsonElement item)
    {
        var settings = ReadFixed<AppSettings>(item, SettingsType);
        if (!item.TryGetProperty("MonitoringEnabled", out _) ||
            !Enum.IsDefined(settings.Theme) || !Enum.IsDefined(settings.OsOverride) ||
            !Enum.IsDefined(settings.UpdateCheckInterval) || !Enum.IsDefined(settings.TargetUserScope) ||
            settings.LogRetentionDays <= 0 || settings.ServiceAuthorizedSids is null ||
            settings.ServiceAuthorizedSids.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("settings.json 缺少保护开关或包含无效选项。");
        return settings;
    }

    private static void ReadBaselines(JsonElement array, List<RuleBase> rules,
        List<BaselineRecord> baselines, List<string> warnings)
    {
        ArrayOf(array, "baselines.json", MaxBaselines);
        var ruleIds = rules.Select(r => r.Id).ToHashSet();
        var keys = new HashSet<(Guid, string, string)>();
        var covered = new HashSet<Guid>();
        foreach (var item in array.EnumerateArray())
        {
            var row = ReadFixed<BaselineRecord>(item, BaselineType);
            // 缺少 Exists 不能让 bool 的默认值 false 变成“确认不存在”。
            if (!item.TryGetProperty("Exists", out _) || !ruleIds.Contains(row.RuleId) ||
                string.IsNullOrWhiteSpace(row.KeyPath) ||
                !keys.Add((row.RuleId, row.KeyPath.ToUpperInvariant(), (row.ValueName ?? "").ToUpperInvariant())))
                throw new InvalidDataException("基线缺少明确的存在状态、规则或路径，或包含重复目标。");
            baselines.Add(row);
            covered.Add(row.RuleId);
        }
        if (rules.OfType<CustomRegistryRule>().Any(r => !covered.Contains(r.Id)))
            warnings.Add("部分自定义规则没有基线记录，目标状态未知，不能推断为不存在。");
    }
}
