using System.IO;
using System.Text.Json;

namespace EverDefault.Next.Desktop;

/// <summary>仅保存桌面偏好。规则库、后台状态与登录启动均独立管理。</summary>
public sealed record NextPreferences(bool DarkMode = false, bool CloseToTray = false, bool Notifications = false)
{
    private static string Location(string? directory)
    {
        directory ??= Path.GetDirectoryName(WindowsEnvironment.Root);
        if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory))
            throw new IOException("找不到本机用户配置目录。");
        return Path.Combine(directory, "preferences.json");
    }

    public static NextPreferences Load(string? directory = null)
    {
        try
        {
            using var file = File.OpenRead(Location(directory));
            if (file.Length > 65536) return new();
            return JsonSerializer.Deserialize<NextPreferences>(file) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or System.Security.SecurityException)
        {
            return new();
        }
    }

    public void Save(string? directory = null)
    {
        var path = Location(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, this);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
