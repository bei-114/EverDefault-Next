using System.Text.Json;
using System.Text.Json.Serialization;

namespace EverDefault.Next;

internal sealed record PauseOverrides(DateTime? Global, Dictionary<Guid, DateTime> Rules);
internal sealed record Selection(int Schema, string? Version, bool Paused,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PauseOverrides? Overrides = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Grants = null);
internal sealed record Progress(int Schema, string Version, Dictionary<Guid, DateTime> Due, long Checks, Observation[] Recent);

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
        return value;
    }

    public void Select(string? version, bool paused, PauseOverrides? overrides = null, string? grants = null) =>
        Write(SelectionFile, new Selection(1, version, paused, overrides, grants));

    // A separate generation makes a stale selection unusable after revocation,
    // even when a concurrent reader prevents replacement of selection.json.
    private string GrantEpochFile => Path.Combine(root, "grant-epoch.json");
    public Guid GrantEpoch => Read<Epoch>(GrantEpochFile)?.Id ?? Guid.Empty;
    private sealed record Epoch(Guid Id);
    public void PublishEpoch(Guid id) => Write(GrantEpochFile, new Epoch(id));
    public void RevokeEpoch() => File.Delete(GrantEpochFile);
    public void Save(Progress state) => Write(ProgressFile(state.Version), state);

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
