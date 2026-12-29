using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EverDefault.Next;

/// <summary>
/// One worker owns this journal. Prepare must return before writing the target;
/// Forget is called only after undo is confirmed. Never resume from a damaged file.
/// </summary>
public sealed class RepairJournal(string root)
{
    private const int Limit = 256;
    private const int MaxBytes = 32 * 1024 * 1024;
    private sealed record Batch(int Schema, RepairEntry[] Entries, string Checksum);
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _path = Path.Combine(Path.GetFullPath(root), "repairs.json");
    private bool _hasFile;

    public IReadOnlyList<RepairEntry> Pending() => Array.AsReadOnly(Read());

    public void Prepare(RepairEntry entry)
    {
        Validate(entry);
        var entries = Read();
        var existing = Array.Find(entries, e => Same(e.Target, entry.Target));
        if (existing != null)
        {
            if (existing.Version != entry.Version || existing.RuleId != entry.RuleId ||
                existing.Desired != entry.Desired)
                throw new InvalidOperationException("该目标已有其他未撤销操作，请先处理原记录。");
            return; // Preserve the very first Before even after a restart.
        }
        if (entries.Length != 0 && entry.Version != entries[0].Version)
            throw new InvalidOperationException("请先撤销上个版本的操作。");
        if (entries.Length >= Limit)
            throw new InvalidOperationException("待撤销目标已达 256 个上限。");
        Write([.. entries, entry]);
    }

    public void Forget(ValueTarget target)
    {
        ValidateTarget(target);
        var entries = Read();
        var remaining = entries.Where(e => !Same(e.Target, target)).ToArray();
        if (remaining.Length != entries.Length) Write(remaining);
    }

    private static bool Same(ValueTarget a, ValueTarget b) =>
        StringComparer.OrdinalIgnoreCase.Equals(a.SubKey, b.SubKey) &&
        StringComparer.OrdinalIgnoreCase.Equals(a.Name, b.Name);

    private static void ValidateTarget(ValueTarget target)
    {
        if (target == null || string.IsNullOrWhiteSpace(target.SubKey) || string.IsNullOrWhiteSpace(target.Name) ||
            target.SubKey.Length > 32767 || target.Name.Length > 16383 ||
            target.SubKey.Contains('\0') || target.Name.Contains('\0'))
            throw Invalid();
        CheckText(target.SubKey);
        CheckText(target.Name);
    }

    // Do not silently replace unpaired surrogates in an undo value during JSON serialization.
    private static void CheckText(string value)
    {
        try { Utf8.GetByteCount(value); }
        catch (EncoderFallbackException) { throw Invalid(); }
    }

    private static void ValidateValue(ProtectedValue value)
    {
        if (value == null) throw Invalid();
        if (!value.Exists)
        {
            if (value.Kind != null || value.Data != null) throw Invalid();
            return;
        }
        if (string.IsNullOrWhiteSpace(value.Kind) || value.Kind.Length > 64 ||
            value.Data is null or { Length: > 8191 }) throw Invalid();
        CheckText(value.Kind);
        CheckText(value.Data);
    }

    private static void Validate(RepairEntry entry)
    {
        if (entry == null || !HandoverStore.IsVersion(entry.Version) || entry.RuleId == Guid.Empty)
            throw Invalid();
        ValidateTarget(entry.Target);
        ValidateValue(entry.Before);
        ValidateValue(entry.Desired);
    }

    // Detect accidental changes even when the resulting JSON is still well formed.
    private static string Checksum(RepairEntry[] entries) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries, Options)));

    private RepairEntry[] Read()
    {
        try
        {
            if ((File.GetAttributes(_path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw Invalid();
            _hasFile = true;
            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is 0 or > MaxBytes) throw Invalid();
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false, MaxDepth = Options.MaxDepth
            });
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("Entries", out var rows) ||
                rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > Limit) throw Invalid();
            var batch = json.Deserialize<Batch>(Options);
            if (batch == null || batch.Schema != 1 || batch.Checksum != Checksum(batch.Entries))
                throw Invalid();
            for (int i = 0; i < batch.Entries.Length; i++)
            {
                var entry = batch.Entries[i];
                Validate(entry);
                if (entry.Version != batch.Entries[0].Version ||
                    Array.FindIndex(batch.Entries, 0, i, e => Same(e.Target, entry.Target)) >= 0)
                    throw Invalid();
            }
            return batch.Entries;
        }
        catch (FileNotFoundException) when (!_hasFile) { return []; }
        catch (DirectoryNotFoundException) when (!_hasFile) { return []; }
        catch (JsonException) { throw Invalid(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("无法读取撤销日志，操作已停止。");
        }
    }

    private void Write(RepairEntry[] entries)
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Batch(1, entries, Checksum(entries)), Options);
                if (stream.Length > MaxBytes) throw Invalid();
                stream.Flush(flushToDisk: true);
            }
            if (_hasFile) File.Replace(temp, _path, null);
            else File.Move(temp, _path);
            _hasFile = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("撤销日志未能安全保存，操作已停止。");
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static InvalidDataException Invalid() =>
        new("撤销记录不完整、已损坏或版本不兼容，操作已停止。");
}
