using System.Text.Json;
using System.Text.Json.Serialization;

namespace EverDefault.Next;

internal sealed record PauseOverrides(DateTime? Global, Dictionary<Guid, DateTime> Rules);
internal sealed record Selection(int Schema, string? Version, bool Paused,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PauseOverrides? Overrides = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Grants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ScopeKey Scope = default);
internal sealed record UnresolvedCheck(bool Success, bool? Matches, string? Pattern = null)
{
    [JsonIgnore] public int? HandlerKey { get; init; }

    public bool ChangedFrom(UnresolvedCheck old) =>
        Success != old.Success || Matches != old.Matches ||
        (old.Pattern != null && Pattern != old.Pattern) ||
        (old.HandlerKey.HasValue && HandlerKey.HasValue && old.HandlerKey != HandlerKey);
}

internal sealed record Progress(int Schema, string Version, Dictionary<Guid, DateTime> Due, long Checks, Observation[] Recent)
{
    [JsonIgnore] public Dictionary<Guid, UnresolvedCheck>? Issues { get; init; }
}

// The selection is committed last. Its referenced tree is immutable and the
// checkpoint for each version is independently replaceable and recoverable.
internal sealed class RuntimeJournal(string root)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private string SelectionFile => Path.Combine(root, "selection.json");
    // Keep the strict Preview 8 checkpoint readable by the previous version.
    // This optional cache can only affect alert deduplication, never permissions.
    private sealed record IssueCache(string Version, long Checks, DateTime LastUtc, Dictionary<Guid, UnresolvedCheck> Items);
    private string ProgressFile(string version)
    {
        if (version.Length is < 1 or > 128 || !version.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new InvalidDataException("版本编号无效。");
        return Path.Combine(root, "checkpoints", version + ".json");
    }

    public Selection? ReadSelection()
    {
        var value = Read<Selection>(SelectionFile);
        if (value != null && value.Schema != 1) throw new InvalidDataException("未知运行配置版本。");
        if (value?.Overrides is { } pauses && (pauses.Global is { Kind: not DateTimeKind.Utc } ||
            pauses.Rules == null || pauses.Rules.Count > 10_000 ||
            pauses.Rules.Values.Any(t => t.Kind != DateTimeKind.Utc)))
            throw new InvalidDataException("暂停记录无效。");
        return value;
    }

    public Progress? ReadProgress(string version)
    {
        var value = Read<Progress>(ProgressFile(version));
        if (value is not null && (value.Schema != 1 || value.Version != version || value.Checks < 0 ||
            value.Due == null || value.Due.Count > 10_000 || value.Due.Values.Any(t => t.Kind != DateTimeKind.Utc) ||
            value.Recent == null || value.Recent.Length > 60 ||
            value.Recent.Any(e => e == null || e.RuleName == null || e.Message == null)))
            throw new InvalidDataException("运行检查点无效。");
        if (value == null || value.Recent.Length == 0) return value;
        try
        {
            var cached = Read<IssueCache>(IssueFile(version));
            if (cached != null && cached.Version == version && cached.Checks == value.Checks &&
                cached.LastUtc == value.Recent[^1].CheckedUtc && cached.Items is { Count: > 0 and <= 10_000 } &&
                cached.Items.All(p => p.Key != Guid.Empty && p.Value != null && p.Value.Matches != true &&
                    (p.Value.Pattern == null || p.Value.Pattern.Length == 64 && p.Value.Pattern.All(char.IsAsciiHexDigit))))
                return value with { Issues = cached.Items };
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // An older worker, interrupted write or damaged cache must not prevent observation.
        }
        return value;
    }

    public void Select(string? version, bool paused, PauseOverrides? overrides = null, string? grants = null,
        ScopeKey scope = default) =>
        Write(SelectionFile, new Selection(1, version, paused, overrides, grants, scope));

    // A separate generation makes a stale selection unusable after revocation,
    // even when a concurrent reader prevents replacement of selection.json.
    private string GrantEpochFile => Path.Combine(root, "grant-epoch.json");
    private string RevokedFile => Path.Combine(root, "grant-revoked.json");
    public Guid GrantEpoch
    {
        get
        {
            var id = Read<Epoch>(GrantEpochFile)?.Id ?? Guid.Empty;
            if (id == Guid.Empty) return Guid.Empty;
            // Only a confirmed absence permits restoration. File.Exists would
            // also report false on access errors. The marker has no payload to trust.
            try { File.GetAttributes(RevokedFile); return Guid.Empty; }
            catch (FileNotFoundException) { return id; }
        }
    }
    private sealed record Epoch(Guid Id);
    public void PublishEpoch(Guid id)
    {
        // Never clear the fallback while the previous generation still matches.
        Write(GrantEpochFile, new Epoch(id));
        File.Delete(RevokedFile);
    }

    public void RevokeEpoch()
    {
        try { File.Delete(GrantEpochFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Readers may block replacement of both the selection and epoch.
            // A single durable marker invalidates both until a new opt-in.
            Write(RevokedFile, new Epoch(Guid.Empty));
        }
    }
    private string IssueFile(string version) => Path.ChangeExtension(ProgressFile(version), ".issues.json");

    public void Save(Progress state)
    {
        Write(ProgressFile(state.Version), state);
        var file = IssueFile(state.Version);
        try
        {
            if (state.Issues is { Count: > 0 } issues && state.Recent.Length > 0)
                Write(file, new IssueCache(state.Version, state.Checks, state.Recent[^1].CheckedUtc, issues));
            else if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The primary checkpoint is durable. An out-of-date cache will be ignored.
        }
    }

    private static T? Read<T>(string file) where T : class
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > 4_194_304) throw new InvalidDataException("运行文件大小异常。");
            return JsonSerializer.Deserialize<T>(stream, Options) ?? throw new InvalidDataException("运行文件为空。");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void Write<T>(string file, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data, Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
