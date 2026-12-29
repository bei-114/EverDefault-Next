using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("Next.Tests")]

namespace EverDefault.Next;

public sealed record ExplorerSnapshot(ExplorerEntry Item, string? DefaultValue);
public sealed record ExplorerBackup(Guid Id, DateTime CreatedUtc, ExplorerSnapshot Snapshot);

internal sealed record ExplorerLeaf(long LastWrite, string? Value);

internal interface IExplorerStore
{
    ExplorerLeaf Inspect(bool desktop, Guid id);
    void Remove(bool desktop, Guid id, ExplorerLeaf expected);
    void Restore(bool desktop, Guid id, string? value);
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

/// <summary>
/// 只接受本实例供用户审阅过的单项快照。没有按路径、规则或批次执行的接口。
/// 备份历史包括中断的尝试，不能据此推断当前入口已删除。
/// </summary>
public sealed class ExplorerMaintenance
{
    // Never take a registry path, display name or file name from a backup.
    private sealed record Payload(int Schema, Guid Id, DateTime CreatedUtc, bool Desktop, Guid EntryId, string? Value);

    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    private readonly string _directory;
    private readonly IExplorerStore _store;
    private readonly ConditionalWeakTable<ExplorerSnapshot, ExplorerLeaf> _reviews = new();
    private readonly object _gate = new();

    [SupportedOSPlatform("windows")]
    public ExplorerMaintenance(string runtimeRoot) : this(runtimeRoot, new ExplorerWindowsStore()) { }

    internal ExplorerMaintenance(string runtimeRoot, IExplorerStore store)
    {
        if (!Path.IsPathFullyQualified(runtimeRoot)) throw new InvalidOperationException("找不到用户备份目录。");
        _directory = Path.Combine(Path.GetFullPath(runtimeRoot), "explorer-backups");
        _store = store;
    }

    public static bool CanReview(ExplorerEntry item) => Rejection(item) == null;

    public static string? Rejection(ExplorerEntry item)
    {
        if (item == null || item.Root is not (ExplorerCatalog.UserDesktop or ExplorerCatalog.UserComputer))
            return "仅允许当前用户的桌面和此电脑入口。";
        if (item.Id == Guid.Empty) return "缺少有效的入口标识。";
        if (ExplorerCatalog.BuiltIn(item.Id)) return "Windows 内置标识仅供观察。";
        return null;
    }

    private static ExplorerSnapshot Snapshot(bool desktop, Guid id, string? value)
    {
        var item = ExplorerCatalog.UserEntry(desktop, id, value);
        if (Rejection(item) is { } reason) throw new InvalidOperationException(reason);
        if (value is { Length: > 1024 } || value?.Any(c => char.IsControl(c) || char.IsSurrogate(c) ||
            char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator) == true)
            throw new InvalidOperationException("默认值过长或包含无法安全显示的字符。");
        return new(item, value);
    }

    public ExplorerSnapshot Review(ExplorerEntry item)
    {
        if (Rejection(item) is { } reason) throw new InvalidOperationException(reason);
        bool desktop = item.Root == ExplorerCatalog.UserDesktop;
        var original = _store.Inspect(desktop, item.Id);
        var snapshot = Snapshot(desktop, item.Id, original.Value);
        _reviews.Add(snapshot, original);
        return snapshot;
    }

    public ExplorerBackup Remove(ExplorerSnapshot confirmed)
    {
        lock (_gate)
        {
            if (!_reviews.TryGetValue(confirmed, out var expected) || !CanReview(confirmed.Item))
                throw new InvalidOperationException("请重新审阅并确认当前入口。");

            bool desktop = confirmed.Item.Root == ExplorerCatalog.UserDesktop;
            var id = confirmed.Item.Id;
            if (_store.Inspect(desktop, id) != expected)
                throw new InvalidOperationException("入口已发生变化，请重新扫描。");

            var payload = new Payload(1, Guid.NewGuid(), DateTime.UtcNow, desktop, id, expected.Value);
            var bytes = _store.Protect(JsonSerializer.SerializeToUtf8Bytes(payload, Options));
            CheckDirectory(create: true);
            string path = BackupPath(payload.Id);
            string temp = path + ".tmp";
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path);

            // Hold the verified backup open without delete/write sharing until
            // the registry transaction completes. Failed attempts retain it.
            using var file = OpenBackup(payload.Id);
            var saved = Read(file, payload.Id);
            if (saved.Snapshot != confirmed || saved.CreatedUtc != payload.CreatedUtc)
                throw InvalidBackup();
            _store.Remove(desktop, id, expected);
            _reviews.Remove(confirmed);
            return saved;
        }
    }

    public IReadOnlyList<ExplorerBackup> Backups() => ReadBackups(false, out _);

    public IReadOnlyList<ExplorerBackup> Backups(out int skipped) => ReadBackups(true, out skipped);

    private IReadOnlyList<ExplorerBackup> ReadBackups(bool tolerant, out int skipped)
    {
        lock (_gate)
        {
            skipped = 0;
            if (!CheckDirectory(create: false)) return [];
            var items = new List<ExplorerBackup>();
            foreach (var path in Directory.EnumerateFiles(_directory, "*.edx"))
            {
                try
                {
                    if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) ||
                        !string.Equals(path, BackupPath(id), StringComparison.Ordinal))
                        throw InvalidBackup();
                    using var file = OpenBackup(id);
                    items.Add(Read(file, id));
                }
                catch (Exception ex) when (tolerant && ex is InvalidOperationException or IOException or
                    InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    skipped++;
                }
            }
            return items.OrderByDescending(item => item.CreatedUtc).ToArray();
        }
    }

    public void Restore(ExplorerBackup confirmed)
    {
        lock (_gate)
        {
            if (!CheckDirectory(create: false)) throw InvalidBackup();
            using var file = OpenBackup(confirmed.Id);
            var current = Read(file, confirmed.Id);
            if (current != confirmed) throw InvalidBackup();
            var item = current.Snapshot.Item;
            _store.Restore(item.Root == ExplorerCatalog.UserDesktop, item.Id, current.Snapshot.DefaultValue);
        }
    }

    private bool CheckDirectory(bool create)
    {
        var parents = new Stack<DirectoryInfo>();
        for (var dir = new DirectoryInfo(_directory); dir != null; dir = dir.Parent) parents.Push(dir);
        foreach (var dir in parents)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(dir.FullName); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!create) return false;
                dir.Create();
                attributes = File.GetAttributes(dir.FullName);
            }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                throw InvalidBackup();
        }
        return true;
    }

    private string BackupPath(Guid id) => Path.Combine(_directory, $"{id:N}.edx");

    private FileStream OpenBackup(Guid id)
    {
        var path = BackupPath(id);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw InvalidBackup();
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private ExplorerBackup Read(FileStream file, Guid id)
    {
        if (file.Length is <= 0 or > 65536) throw InvalidBackup();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        Payload? data;
        try { data = JsonSerializer.Deserialize<Payload>(_store.Unprotect(bytes), Options); }
        catch (JsonException) { throw InvalidBackup(); }
        if (data == null || data.Schema != 1 || data.Id != id || id == Guid.Empty ||
            data.CreatedUtc.Kind != DateTimeKind.Utc) throw InvalidBackup();
        return new(id, data.CreatedUtc, Snapshot(data.Desktop, data.EntryId, data.Value));
    }

    private static InvalidOperationException InvalidBackup() =>
        new("入口备份已变化、无法验证或包含链接。请保留原文件并重新核对。");
}
