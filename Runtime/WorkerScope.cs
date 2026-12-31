using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace EverDefault.Next;

// Scope controls scheduling. It never grants access to a registry target.
public readonly record struct WorkerScope(bool SplitDefaults, string? BlockReason = null)
{
    public static WorkerScope Conflict => new(false, "检测到 2.x 后台。请先停止旧后台，或到设置开启「与 2.x 分工」。");
    public static WorkerScope Unknown => new(false, "无法确认 2.x 后台状态，未启用 Next。");
    public void EnsureAllowed()
    {
        if (BlockReason != null) throw new InvalidOperationException(BlockReason);
    }

    // Only reuse validation of identical bytes. Process, file and transaction
    // checks are repeated on every probe, even on a digest hit.
    private sealed record Validated(byte[] Digest, int Count);
    private static Validated? _lastValid;
    public int? CheckedRuleCount { get; init; }

    // Check only the local rule types. Never deserialize a legacy type, start
    // another application or store legacy rule names, contents or identifiers.
    internal static WorkerScope Inspect(bool running, bool split, string? folder)
    {
        if (!running) return new(split);
        if (!split) return Conflict;
        if (string.IsNullOrWhiteSpace(folder)) return new(true, Unreadable);
        try
        {
            var path = Path.Combine(folder, "rules.json");
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return new(true, Unreadable);
            LegacyReader.EnsureStablePair(folder);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = file.Length;
            if (length is 0 or > LegacyReader.MaxFileBytes) return new(true, Unreadable);
            var buffer = ArrayPool<byte>.Shared.Rent((int)length);
            try
            {
                var bytes = buffer.AsMemory(0, (int)length);
                file.ReadExactly(bytes.Span);
                if (file.ReadByte() != -1) return new(true, Unreadable);
                Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
                SHA256.HashData(bytes.Span, digest);
                var cached = Volatile.Read(ref _lastValid);
                if (cached == null || !digest.SequenceEqual(cached.Digest))
                {
                    if (bytes.Span.StartsWith(System.Text.Encoding.UTF8.Preamble)) bytes = bytes[3..];
                    var result = Validate(bytes);
                    if (result.BlockReason != null) return result;
                    cached = new(digest.ToArray(), result.CheckedRuleCount!.Value);
                    Volatile.Write(ref _lastValid, cached);
                }
                LegacyReader.EnsureStablePair(folder, waitForWriter: false);
                // The old writer publishes by replacement. Don't keep using
                // the old handle if the path changed while we parsed it.
                var current = new FileInfo(path);
                if (current.Length != length || current.LastWriteTimeUtc != File.GetLastWriteTimeUtc(file.SafeFileHandle))
                    return new(true, "检查期间 2.x 的规则文件发生变化，请重新核对。");
                return new(true) { CheckedRuleCount = cached.Count };
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch (InvalidDataException e) { return new(true, e.Message); }
        catch (IOException e) when (e.InnerException is IOException inner && (inner.HResult & 0xffff) is 32 or 33)
        {
            return new(true, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or System.Security.SecurityException or ArgumentException or InvalidOperationException)
        {
            return new(true, Unreadable);
        }
    }

    private const string Unreadable = "无法核实 2.x 规则范围。请检查原版规则文件是否完整、可读。";

    private static WorkerScope Validate(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is 0 or > LegacyReader.MaxRules)
            return new(true, Unreadable);
        var ids = new HashSet<Guid>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return new(true, Unreadable);
            keys.Clear();
            foreach (var field in item.EnumerateObject())
                if (!keys.Add(field.Name)) return new(true, Unreadable);
            if (!item.TryGetProperty("$type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "EverDefault.Core.Model.DefaultAppRule, EverDefault.Core" ||
                !item.TryGetProperty("Module", out var module) || module.ValueKind != JsonValueKind.Number ||
                !module.TryGetInt32(out int value) || value != (int)EverDefault.Core.Model.RuleModule.DefaultApp)
                return new(true, "分工要求 2.x 只有默认应用规则。发现其他类型或无法识别的规则，Next 已阻止运行。");
            if (!item.TryGetProperty("Id", out var id) || id.ValueKind != JsonValueKind.String ||
                !id.TryGetGuid(out var guid) || guid == Guid.Empty || !ids.Add(guid)) return new(true, Unreadable);
        }
        return new(true) { CheckedRuleCount = ids.Count };
    }
}
