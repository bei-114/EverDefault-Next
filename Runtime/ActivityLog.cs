using System.Text;

namespace EverDefault.Next;

public enum ActivityFilter : byte { All, Difference, Review, Failed, Matching, Repaired }

/// <summary>
/// Per-user, best-effort history. A fixed-size ring avoids rewriting the entire
/// history on every change. Only the worker appends; the UI opens short snapshots.
/// </summary>
public sealed class ActivityLog(string root)
{
    public const int Capacity = 500;
    private const int HeaderBytes = 4 + sizeof(long); // EDA1 + next sequence
    private const int RowBytes = sizeof(long) + sizeof(long) + 16 + 1; // sequence, UTC ticks, ID, outcome
    private readonly string _file = Path.Combine(Path.GetFullPath(root), "activity.bin");

    private static InvalidDataException Corrupt() =>
        new("活动记录损坏或版本不兼容。请先保留原文件，再决定是否清空。");

    private static ActivityFilter Result(Observation entry) =>
        !entry.Success ? ActivityFilter.Failed : entry.Repaired ? ActivityFilter.Repaired : entry.Matches switch
        {
            false => ActivityFilter.Difference,
            true => ActivityFilter.Matching,
            null => ActivityFilter.Review
        };

    private static string Label(ActivityFilter result) => result switch
    {
        ActivityFilter.Difference => "发现差异",
        ActivityFilter.Review => "需复核",
        ActivityFilter.Failed => "检查失败",
        ActivityFilter.Matching => "一致",
        ActivityFilter.Repaired => "已修复",
        _ => throw Corrupt()
    };

    private static void Validate(Observation entry)
    {
        if (entry == null || entry.CheckedUtc.Kind != DateTimeKind.Utc || entry.RuleId == Guid.Empty)
            throw new InvalidDataException("活动记录需要有效的规则编号和 UTC 时间。");
    }

    private bool Present()
    {
        try
        {
            var attributes = File.GetAttributes(_file);
            if ((attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw Corrupt();
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static long Offset(long sequence) => HeaderBytes + sequence % Capacity * RowBytes;

    private static long ReadHeader(BinaryReader reader)
    {
        var length = reader.BaseStream.Length;
        if (length < HeaderBytes || !reader.ReadBytes(4).AsSpan().SequenceEqual("EDA1"u8)) throw Corrupt();
        var next = reader.ReadInt64();
        if (next <= 0 || next == long.MaxValue || length != HeaderBytes + Math.Min(next, Capacity) * RowBytes)
            throw Corrupt();
        return next;
    }

    // Retry only a sharing conflict at open, never a possibly partial write.
    // The UI only holds its read handle while copying at most 16,512 bytes.
    internal static FileStream OpenSnapshot(Func<FileStream> open)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return open(); }
            catch (IOException e) when ((e.HResult & 0xffff) == 32 && attempt < 2)
            {
                Thread.Sleep(1);
            }
        }
    }

    public void Append(Observation entry)
    {
        Validate(entry);
        var exists = Present();
        if (!exists) Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        using var stream = OpenSnapshot(() => File.Open(_file, exists ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None));
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var next = exists ? ReadHeader(reader) : 0;
        if (next > 0)
        {
            stream.Position = Offset(next - 1);
            if (reader.ReadInt64() != next - 1) throw Corrupt();
        }

        using var writer = new BinaryWriter(stream);
        stream.Position = Offset(next);
        writer.Write(next);
        writer.Write(entry.CheckedUtc.Ticks);
        writer.Write(entry.RuleId.ToByteArray());
        writer.Write((byte)Result(entry));
        stream.Position = 0;
        writer.Write("EDA1"u8);
        writer.Write(next + 1);
    }

    public IReadOnlyList<Observation> Read(int limit = Capacity)
    {
        if (limit is < 0 or > Capacity) throw new ArgumentOutOfRangeException(nameof(limit));
        if (!Present() || limit == 0) return [];
        // Release the file before parsing so filtering and export never hold up the worker.
        byte[] bytes;
        using (var stream = OpenSnapshot(() => File.Open(_file, FileMode.Open, FileAccess.Read, FileShare.Read)))
        {
            if (stream.Length > HeaderBytes + Capacity * RowBytes) throw Corrupt();
            bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
        }

        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false));
        var next = ReadHeader(reader);
        var rows = new List<Observation>(limit);
        for (var sequence = next - 1; sequence >= Math.Max(0, next - limit); sequence--)
        {
            reader.BaseStream.Position = Offset(sequence);
            if (reader.ReadInt64() != sequence) throw Corrupt();
            var ticks = reader.ReadInt64();
            var id = new Guid(reader.ReadBytes(16));
            var result = (ActivityFilter)reader.ReadByte();
            if (ticks < 0 || ticks > DateTime.MaxValue.Ticks || id == Guid.Empty) throw Corrupt();
            rows.Add(new Observation(new DateTime(ticks, DateTimeKind.Utc), id, id.ToString("D"),
                result != ActivityFilter.Failed, result switch
                {
                    ActivityFilter.Difference => false,
                    ActivityFilter.Matching or ActivityFilter.Repaired => true,
                    _ => null
                }, Label(result), Repaired: result == ActivityFilter.Repaired));
        }
        return rows;
    }

    public void Clear()
    {
        if (Present()) File.Delete(_file);
    }

    public static IReadOnlyList<Observation> Filter(IEnumerable<Observation> entries, ActivityFilter state, string query)
    {
        var term = query.Trim().Replace("-", "");
        return entries.Where(e => (state == ActivityFilter.All || Result(e) == state) &&
            e.RuleId.ToString("N").Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static void Export(IEnumerable<Observation> entries, string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择新的 .csv 文件。");
        var csv = new StringBuilder("时间 (UTC),规则编号,结果\r\n");
        int count = 0;
        foreach (var entry in entries)
        {
            Validate(entry);
            if (++count > Capacity) throw new InvalidDataException("导出的活动记录数量超限。");
            // Do not trust the name or message of an arbitrary in-memory Observation either.
            csv.Append(FormattableString.Invariant($"{entry.CheckedUtc:O},{entry.RuleId:D},{Label(Result(entry))}\r\n"));
        }
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(file, new UTF8Encoding(true));
        writer.Write(csv.ToString());
    }
}
