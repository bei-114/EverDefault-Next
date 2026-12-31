using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next;

/// <summary>只打开 Windows 设置。导入的规则只能指定需要核对的关联，不能指定启动地址或应用名。</summary>
public static class DefaultSettingsLink
{
    public const string General = "ms-settings:defaultapps";
    internal const int MaxRegistrations = 512;
    internal readonly record struct Registration(bool User, string Name, string? Capabilities);

    public static string Resolve(string target, string expectedProgId)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return General;
        return Resolve(target, expectedProgId, Environment.OSVersion.Version.Build, Revision, Registrations, ReadString);
    }

    // https://learn.microsoft.com/windows/apps/develop/launch/launch-default-apps-settings
    // 21H2 / 22H2 need their April 2023 update. Never probe the registry on Windows 10.
    internal static string Resolve(string target, string expectedProgId, int build, Func<int> revision,
        Func<IEnumerable<Registration>> registrations, Func<bool, string, string, string?> read)
    {
        try
        {
            if (!ValidTarget(target) || !ValidText(expectedProgId, 255) ||
                expectedProgId.Equals("Undecided", StringComparison.OrdinalIgnoreCase) ||
                expectedProgId.IndexOfAny(['"', ':', '/', '*', '?', '%', '|', '<', '>']) >= 0)
                return General;
            bool supported = build switch
            {
                22000 => revision() >= 1817,
                22621 => revision() >= 1555,
                >= 22631 => true,
                _ => false
            };
            if (!supported) return General;

            string suffix = target[0] == '.' ? @"\FileAssociations" : @"\URLAssociations";
            Registration? match = null;
            int count = 0;
            foreach (var app in registrations())
            {
                // A truncated enumeration cannot prove uniqueness, even after a match.
                if (++count > MaxRegistrations) return General;
                if (!ValidCapabilities(app.Capabilities)) continue;
                string? id = read(app.User, app.Capabilities + suffix, target);
                if (!string.Equals(id, expectedProgId, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null || !ValidText(app.Name, 256)) return General;
                match = app;
            }
            if (match is not { } unique) return General;
            string parameter = unique.User ? "registeredAppUser" : "registeredAppMachine";
            return General + "?" + parameter + "=" + Uri.EscapeDataString(unique.Name);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return General; }
    }

    private static bool ValidText(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value == value.Trim() &&
        !value.Any(c => char.IsControl(c) || char.IsSurrogate(c));

    private static bool ValidTarget(string value) => ValidText(value, 128) &&
        (value[0] != '.' ? Uri.CheckSchemeName(value) :
            value.Length > 1 && value[^1] != '.' && !value.Contains("..", StringComparison.Ordinal) &&
            value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+'));

    private static bool ValidCapabilities(string? path) => path != null && ValidText(path, 512) &&
        path.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(@"\Capabilities", StringComparison.OrdinalIgnoreCase) &&
        path.IndexOfAny(['/', ':', '%', '*', '?']) < 0 &&
        path.Split('\\').All(s => ValidText(s, 255) && s is not ("." or ".."));

    [SupportedOSPlatform("windows")]
    private static int Revision() =>
        WinRegistry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", null)
            is int revision ? revision : 0;

    [SupportedOSPlatform("windows")]
    private static IEnumerable<Registration> Registrations()
    {
        const string path = @"Software\RegisteredApplications";
        foreach (bool user in new[] { true, false })
        {
            using var key = (user ? WinRegistry.CurrentUser : WinRegistry.LocalMachine).OpenSubKey(path, writable: false);
            if (key == null) continue;
            if (key.ValueCount > MaxRegistrations) throw new InvalidDataException();
            foreach (var name in key.GetValueNames())
                yield return new(user, name, ReadString(user, path, name));
        }
    }

    // Fixed buffer limits the cost of malformed values. Never expand environment
    // variables or follow application paths, commands, icons or executable names.
    [SupportedOSPlatform("windows")]
    private static string? ReadString(bool user, string path, string name)
    {
        const uint plainString = 0x00000002, noExpand = 0x10000000;
        using var hive = RegistryKey.OpenBaseKey(user ? RegistryHive.CurrentUser : RegistryHive.LocalMachine,
            RegistryView.Default);
        var text = new char[513];
        int bytes = text.Length * sizeof(char);
        int result = RegGetValueW(hive.Handle, path, name, plainString | noExpand, out _, text, ref bytes);
        if (result is 2 or 3) return null; // Key or named value absent.
        if (result != 0 || bytes < 2 || bytes % 2 != 0 || text[bytes / 2 - 1] != '\0')
            throw new InvalidDataException();
        return new string(text, 0, bytes / 2 - 1);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegGetValueW(SafeRegistryHandle hive, string path, string name,
        uint flags, out uint type, [Out] char[] value, ref int bytes);
}
