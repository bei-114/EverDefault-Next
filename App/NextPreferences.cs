using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EverDefault.Next.Desktop;

/// <summary>桌面偏好中的分工设置也用于核对后台权限。规则库与登录快捷方式独立管理。</summary>
public sealed record NextPreferences(bool DarkMode = false, bool CloseToTray = false, bool Notifications = false)
{
    public bool HideOnLogin { get; init; }
    public bool ResumeObservationOnLogin { get; init; }
    public bool SplitDefaults { get; init; }
    // Separate from Revision so theme changes and update checks leave ownership intact.
    [JsonInclude] public Guid ScopeRevision { get; private set; }
    public UpdateSchedule Updates { get; init; } = new();
    [JsonInclude] public Guid Revision { get; private set; }

    public static string CurrentVersion { get; } = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0] ?? "未知版本";

    private static string Location(string? directory)
    {
        directory ??= Path.GetDirectoryName(WindowsEnvironment.Root);
        if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory))
            throw new IOException("找不到本机用户配置目录。");
        return Path.Combine(directory, "preferences.json");
    }

    private const int MaxBytes = 64 * 1024;
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = true
    };

    // The desktop can still open with defaults. Never treat that fallback as
    // evidence of exclusive ownership or permission to overwrite the file.
    public static NextPreferences Load(string? directory = null)
    {
        try { return ReadForScope(directory); }
        // Even if a locked legacy file becomes readable before the user saves,
        // its missing revision (Guid.Empty) must not match this fallback draft.
        catch (InvalidDataException) { return new() { Revision = Guid.NewGuid() }; }
    }

    internal static NextPreferences ReadForScope(string? directory = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var file = new FileStream(Location(directory), FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
                if (file.Length is 0 or > MaxBytes) throw new JsonException();
                var saved = JsonSerializer.Deserialize<NextPreferences>(file, ReadOptions) ?? throw new JsonException();
                return saved.Updates is { IsValid: true } ? saved : saved with { Updates = new() };
            }
            catch (FileNotFoundException) { return new(); }
            catch (DirectoryNotFoundException) { return new(); }
            catch (IOException ex) when (attempt < 3 && (ex.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(10 << attempt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                            or System.Security.SecurityException)
            {
                throw new InvalidDataException("无法核实桌面设置。请检查 preferences.json 是否完整可读，再重新加载。", ex);
            }
        }
    }

    public void Save(string? directory = null)
    {
        var path = Location(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var lease = Acquire(path) ?? throw new IOException("其他窗口正在保存设置，请稍后重试。");
        var saved = ReadForScope(directory);
        if (saved.Revision != Revision)
            throw new IOException("偏好已更改，请重新打开设置。");
        var next = this with { ScopeRevision = saved.SplitDefaults == SplitDefaults
            ? saved.ScopeRevision : Guid.NewGuid() };
        next.Write(path);
        Revision = next.Revision;
        ScopeRevision = next.ScopeRevision;
    }

    // 定时器与登录会话可能重叠。只在认领或完成请求时短暂持锁，不持锁联网。
    public static NextPreferences? TryBeginUpdate(DateTime utc, string? directory = null)
    {
        var path = Location(directory);
        if (!File.Exists(path)) return null;
        using var lease = Acquire(path);
        if (lease == null) return null;
        var saved = ReadForScope(directory);
        if (!saved.Updates.IsDue(utc)) return null;
        var next = saved with { Updates = saved.Updates.Begin(utc) };
        next.Write(path);
        return next;
    }

    public static NextPreferences? FinishUpdate(DateTime startUtc, DateTime utc, ReleaseResult? result,
        out bool notify, string? directory = null)
    {
        notify = false;
        var path = Location(directory);
        if (!File.Exists(path) || startUtc.Kind != DateTimeKind.Utc || utc.Kind != DateTimeKind.Utc) return null;
        using var lease = Acquire(path);
        if (lease == null) return null;
        var saved = ReadForScope(directory);
        if (!saved.Updates.Pending || saved.Updates.LastAttemptUtc != startUtc) return null;
        var next = saved with { Updates = saved.Updates.Complete(utc, result, out bool announce) };
        next.Write(path);
        notify = announce;
        return next;
    }

    private static FileStream? Acquire(string path)
    {
        try
        {
            return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private void Write(string path)
    {
        if (Updates is not { IsValid: true }) throw new InvalidDataException("更新计划无效。");
        var copy = this with { Revision = Guid.NewGuid() };
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, copy);
                if (file.Length > MaxBytes) throw new InvalidDataException("设置过大，未覆盖原文件。");
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            Revision = copy.Revision;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
