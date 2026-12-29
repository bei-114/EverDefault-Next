using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EverDefault.Core.Model;

namespace EverDefault.Next;

/// <summary>
/// Captures an offline 2.x tree without reserializing its files. A version is committed
/// by one same-parent directory rename. Choosing the active version belongs to the host.
/// </summary>
public sealed class HandoverStore(string root)
{
    private const int MaxEntries = 2048;
    private const int MaxDepth = 16;
    private const long MaxFileBytes = 64L << 20;
    private const long MaxTotalBytes = 256L << 20;
    private const string Stamp = "yyyyMMddHHmmssfffffff";
    private readonly string _root = Full(root);
    private string VersionsPath => Path.Combine(_root, "versions");

    public string Capture(string sourceDirectory)
    {
        var source = Full(sourceDirectory);
        Disjoint(_root, source);
        RequireDirectory(source);
        if (!DirectoryPresent(VersionsPath))
        {
            Directory.CreateDirectory(VersionsPath);
            RequireDirectory(VersionsPath);
        }

        var stamp = DateTime.UtcNow.ToString(Stamp, CultureInfo.InvariantCulture);
        using var stage = new Staging(VersionsPath);
        var data = Path.Combine(stage.Path, "data");
        Directory.CreateDirectory(data);
        var digest = ReadTree(source, stamp, data, out _);
        // Verify the bytes actually written, including sidecars and empty directories.
        Verify(data, stamp, digest);
        var version = stamp + "-" + digest;
        stage.Commit(Path.Combine(VersionsPath, version));
        return version;
    }

    public PreviewData Load(string version)
    {
        var path = DataPath(version);
        var data = Verify(path, version[..Stamp.Length], version[(Stamp.Length + 1)..]);
        return data with { SourceName = version };
    }

    public IReadOnlyList<string> Versions()
    {
        if (!DirectoryPresent(VersionsPath)) return [];
        return Directory.EnumerateDirectories(VersionsPath)
            .Where(d => IsVersion(Path.GetFileName(d)) && IsDirectory(d))
            .Select(d => Path.GetFileName(d)!)
            .OrderDescending(StringComparer.Ordinal)
            .ToArray();
    }

    public void Export(string version, string newDirectory)
    {
        var source = DataPath(version);
        var destination = Full(newDirectory);
        Disjoint(_root, destination);
        if (DirectoryPresent(destination))
            throw new IOException("回退目标必须是尚未存在的新目录。");
        var parent = Path.GetDirectoryName(destination) ?? throw Invalid();
        RequireDirectory(parent);

        var stamp = version[..Stamp.Length];
        var digest = version[(Stamp.Length + 1)..];
        using var stage = new Staging(parent);
        if (ReadTree(source, stamp, stage.Path, out _) != digest) throw Invalid();
        Verify(stage.Path, stamp, digest);
        stage.Commit(destination);
    }

    private string DataPath(string version)
    {
        if (!IsVersion(version)) throw Invalid();
        var path = Path.Combine(VersionsPath, version, "data");
        RequireDirectory(path);
        return path;
    }

    private static bool IsVersion(string? value) =>
        value is { Length: 86 } && value[Stamp.Length] == '-' &&
        DateTime.TryParseExact(value[..Stamp.Length], Stamp, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _) &&
        value[(Stamp.Length + 1)..].All(char.IsAsciiHexDigitUpper);

    private static PreviewData Verify(string source, string stamp, string digest)
    {
        if (ReadTree(source, stamp, null, out var preview) != digest) throw Invalid();
        return preview;
    }

    private static string Full(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw Invalid();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsWindows() && (full.StartsWith(@"\\", StringComparison.Ordinal) ||
            full.AsSpan(2).Contains(':')))
            throw new InvalidDataException("请选择本机的普通离线目录。");
        var live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EverDefault");
        if (Path.IsPathFullyQualified(live)) Disjoint(full, live);
        return full;
    }

    private static void Disjoint(string one, string two)
    {
        static bool Inside(string path, string parent) => path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
        if (Inside(one, two) || Inside(two, one))
            throw new InvalidDataException("旧版数据、离线副本、本地版本库与回退目录必须相互独立。");
    }

    private static bool IsDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("数据交接不接受链接、联接点或设备。");
        return (attributes & FileAttributes.Directory) != 0;
    }

    // A symlink in a parent directory is just as significant as one at the leaf.
    private static bool DirectoryPresent(string path)
    {
        var parts = new Stack<DirectoryInfo>();
        for (DirectoryInfo? part = new(path); part != null; part = part.Parent)
            parts.Push(part);
        foreach (var part in parts)
        {
            if (part.Name.EndsWith('.') || part.Name.EndsWith(' ')) throw Invalid();
            try
            {
                if (!IsDirectory(part.FullName)) throw new IOException("目标位置已有文件。");
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
        return true;
    }

    private static void RequireDirectory(string path)
    {
        if (!DirectoryPresent(path)) throw new DirectoryNotFoundException("所选数据目录不存在。");
    }

    private readonly record struct Entry(string Relative, bool Directory);

    private static Entry[] Inventory(string root)
    {
        RequireDirectory(root);
        var entries = new List<Entry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string folder, int depth)
        {
            if (depth > MaxDepth) throw Invalid();
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var name = Path.GetFileName(path);
                var relative = Path.GetRelativePath(root, path);
                if (entries.Count >= MaxEntries || !names.Add(relative) || relative.Length > 1024 ||
                    Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) ||
                    name.EndsWith('.') || name.EndsWith(' ') || name.Contains(':') || name.Contains('\\'))
                    throw Invalid();
                var directory = IsDirectory(path);
                entries.Add(new Entry(relative, directory));
                if (directory) Visit(path, depth + 1);
            }
        }
        Visit(root, 0);
        return entries.OrderBy(e => e.Relative, StringComparer.Ordinal).ToArray();
    }

    private static string ReadTree(string source, string stamp, string? copy, out PreviewData preview)
    {
        var entries = Inventory(source);
        // Hold all source files with no write/delete sharing while reading and validating.
        // No individual file can be replaced midway through a multi-file capture on Windows.
        var files = new Dictionary<string, FileStream>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try
        {
            long total = 0;
            foreach (var entry in entries)
            {
                if (entry.Directory) continue;
                var path = Path.Combine(source, entry.Relative);
                if (IsDirectory(path)) throw Invalid();
                var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                files.Add(entry.Relative, input);
                if (input.Length > MaxFileBytes || (total += input.Length) > MaxTotalBytes) throw Invalid();
            }
            if (!files.ContainsKey("rules.json") || !files.ContainsKey("settings.json"))
                throw new InvalidDataException("完整交接需要提供离线 rules.json 和 settings.json。");
            preview = LegacyReader.Read(source);
            if (preview.Settings == null ||
                (!files.ContainsKey("baselines.json") && preview.Rules.Any(r => r is CustomRegistryRule)))
                throw new InvalidDataException("缺少设置或自定义规则所需的 baselines.json，不能确认基线。");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes("EverDefault.Next/1/" + stamp));
            var buffer = new byte[64 * 1024];
            foreach (var entry in entries)
            {
                // Canonical framing includes the exact name, kind and length of every entry.
                var name = entry.Relative.Replace(Path.DirectorySeparatorChar, '/');
                hash.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
                var output = copy == null ? null : Path.Combine(copy, entry.Relative);
                if (entry.Directory)
                {
                    AppendLength(hash, -1);
                    if (output != null) Directory.CreateDirectory(output);
                    continue;
                }

                var input = files[entry.Relative];
                var remaining = input.Length;
                AppendLength(hash, remaining);
                using var target = output == null ? null :
                    new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                while (remaining > 0)
                {
                    var n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (n == 0) throw Invalid();
                    hash.AppendData(buffer, 0, n);
                    target?.Write(buffer, 0, n);
                    remaining -= n;
                }
                if (input.ReadByte() != -1) throw Invalid();
                target?.Flush(true);
            }
            if (!entries.SequenceEqual(Inventory(source))) throw Invalid();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            foreach (var file in files.Values) file.Dispose();
        }
    }

    private static void AppendLength(IncrementalHash hash, long length)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, length);
        hash.AppendData(bytes);
    }

    private sealed class Staging : IDisposable
    {
        public string Path { get; }
        private bool _committed;

        public Staging(string parent)
        {
            Path = System.IO.Path.Combine(parent, ".partial-" + Guid.NewGuid().ToString("N"));
            if (DirectoryPresent(Path)) throw Invalid();
            Directory.CreateDirectory(Path);
            RequireDirectory(Path);
        }

        public void Commit(string destination)
        {
            Directory.Move(Path, destination);
            _committed = true;
        }

        public void Dispose()
        {
            if (_committed) return;
            try
            {
                if (DirectoryPresent(Path)) Directory.Delete(Path, recursive: true);
            }
            catch (InvalidDataException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static InvalidDataException Invalid() =>
        new("交接副本损坏、内容在读取时发生变化，或超出允许的大小和目录范围。");
}
