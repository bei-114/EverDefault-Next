using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using EverDefault.Core.Model;

namespace EverDefault.Next;

public sealed record DefaultAssociation(string Category, string Target, string ProgId, string AppName)
{
    public bool IsProtocol => !Target.StartsWith('.');
    public string Label => IsProtocol ? Target + ":" : Target;

    public bool Matches(string query) => string.IsNullOrWhiteSpace(query) ||
        Label.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
        Category.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
        AppName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
        ProgId.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);
}

public sealed record DefaultScan(IReadOnlyList<DefaultAssociation> Items, int Missing, int Unavailable);

/// <summary>仅查询当前用户明确指定的常见关联。不会枚举文件、解析打开命令或设置默认值。</summary>
public static class DefaultCatalog
{
    private static readonly (string Category, string Targets)[] Formats =
    [
        ("网页", "http https .htm .html .xhtml"),
        ("邮件和日历", "mailto .eml .ics"),
        ("文档", ".pdf .doc .docx .xls .xlsx .ppt .pptx .odt .rtf .epub"),
        ("文本和数据", ".txt .md .csv .json .xml .log"),
        ("图片", ".jpg .jpeg .png .gif .bmp .webp .heic .avif .tif .tiff .svg"),
        ("视频", ".mp4 .mkv .avi .mov .webm .wmv .m4v"),
        ("音频", ".mp3 .flac .wav .aac .ogg .m4a .wma"),
        ("压缩包", ".zip .7z .rar .tar .gz")
    ];

    [SupportedOSPlatform("windows")]
    public static DefaultScan ReadCurrent()
    {
        using var reader = new Reader();
        return ScanCurrent(reader.Query, target =>
        {
            // 友好名称查询只接受固定格式表中的扩展名和协议。
            const uint noTruncate = 0x20, noFixups = 0x100, isProtocol = 0x1000, friendlyAppName = 4;
            var flags = noTruncate | noFixups | (target.StartsWith('.') ? 0u : isProtocol);
            var name = new StringBuilder(512);
            var count = (uint)name.Capacity;
            int result = AssocQueryStringW(flags, friendlyAppName, target, null, name, ref count);
            return result == 0 ? name.ToString() : null;
        });
    }

    internal readonly record struct Choice(string? Saved, string? Effective)
    {
        // 已卸载应用的旧选择可能仍然存在，Shell 却返回 Undecided。
        public bool Confirmed => !string.IsNullOrWhiteSpace(Saved) &&
            !Saved.Equals("Undecided", StringComparison.OrdinalIgnoreCase) &&
            Saved.Equals(Effective, StringComparison.OrdinalIgnoreCase);
    }

    internal static DefaultScan ScanCurrent(Func<string, Choice> query, Func<string, string?> friendlyName) =>
        Scan(target =>
        {
            var choice = query(target);
            if (choice.Saved == null) return (null, null);
            if (!choice.Confirmed) throw new InvalidDataException("无法确认用户选择仍在生效。");
            return (choice.Saved, friendlyName(target));
        });

    internal delegate int CurrentDefault(string target, int type, int level, out string? progId);

    internal static Choice QueryBoth(string target, CurrentDefault query)
    {
        const int user = 2, effective = 1; // AL_USER 和 AL_EFFECTIVE
        int type = target.StartsWith('.') ? 0 : 1; // AT_FILEEXTENSION 或 AT_URLPROTOCOL
        var saved = Read(user);
        // 即使用户未指定，也显示 Shell 的实际结果。仅有系统回退仍不能算作匹配。
        return new(saved, Read(effective));

        string? Read(int level)
        {
            int hr = query(target, type, level, out var id);
            if (hr == unchecked((int)0x80070483)) return null; // ERROR_NO_ASSOCIATION
            if (hr == unchecked((int)0x80070005)) throw new UnauthorizedAccessException();
            if (hr != 0) throw new COMException("无法查询默认应用。", hr);
            if (string.IsNullOrWhiteSpace(id) || !ValidId(id)) throw new InvalidDataException();
            return id;
        }
    }

    // 为每批检查创建一个只读 COM 对象。查询和释放都留在创建它的线程。
    [SupportedOSPlatform("windows")]
    internal sealed class Reader : IDisposable
    {
        private readonly IAssociations _registration;

        public Reader()
        {
            // 服务只查询进程自身的用户配置。禁止借助模拟身份或系统账户推断桌面选择。
            using var impersonation = WindowsIdentity.GetCurrent(ifImpersonating: true);
            using var identity = WindowsIdentity.GetCurrent();
            if (impersonation != null || !identity.IsAuthenticated || identity.IsSystem ||
                identity.User is not { } sid || sid.IsWellKnown(WellKnownSidType.LocalServiceSid) ||
                sid.IsWellKnown(WellKnownSidType.NetworkServiceSid))
                throw new UnauthorizedAccessException();
            _registration = (IAssociations)new AssociationRegistration();
        }

        public Choice Query(string target) => QueryBoth(target, _registration.QueryCurrentDefault);

        public void Dispose() => Marshal.ReleaseComObject(_registration);
    }

    public static DefaultScan Scan(Func<string, (string? ProgId, string? AppName)> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var items = new List<DefaultAssociation>();
        int missing = 0, unavailable = 0;
        foreach (var (category, targets) in Formats)
        foreach (var target in targets.Split(' '))
        {
            try
            {
                var (id, name) = query(target);
                if (string.IsNullOrWhiteSpace(id))
                {
                    missing++;
                    continue;
                }
                if (!ValidId(id))
                {
                    unavailable++;
                    continue;
                }

                var display = string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.Any(char.IsControl)
                    ? id : name.Trim();
                items.Add(new(category, target, id, display));
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or InvalidDataException)
            {
                unavailable++;
            }
        }
        return new(items.AsReadOnly(), missing, unavailable);
    }

    internal static bool ValidId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 255 || id != id.Trim() || id.Any(char.IsControl) ||
            id.IndexOfAny(['"', ':', '/', '*', '?', '%', '|', '<', '>']) >= 0)
            return false;
        // Windows 也可能返回 Applications\程序名.exe 形式的标识。只把它当作数据。
        const string prefix = @"Applications\";
        return !id.Contains('\\') ||
               (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && id.Length > prefix.Length &&
                !id[prefix.Length..].Contains('\\'));
    }

    public static IReadOnlyList<DefaultAppRule> CreateRules(IEnumerable<DefaultAssociation> selected)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var unique = new Dictionary<string, DefaultAssociation>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in selected)
        {
            if (unique.TryGetValue(item.Target, out var prior) &&
                !StringComparer.OrdinalIgnoreCase.Equals(prior.ProgId, item.ProgId))
                throw new InvalidOperationException("所选格式的默认应用有变动，请刷新后重新选择。");
            unique.TryAdd(item.Target, item);
        }

        var rules = new List<DefaultAppRule>();
        foreach (var app in unique.Values.GroupBy(item => item.AppName, StringComparer.OrdinalIgnoreCase))
        {
            var files = app.Where(item => !item.IsProtocol).ToList();
            // 每条规则只能有一个链接 ProgId。文件可以在同一应用内逐个映射。
            var links = app.Where(item => item.IsProtocol)
                .GroupBy(item => item.ProgId, StringComparer.OrdinalIgnoreCase).ToList();
            for (int i = 0; i < Math.Max(1, links.Count); i++)
            {
                var rule = new DefaultAppRule
                {
                    AppName = app.Key, Mode = RuleMode.Monitor, Action = RuleAction.LogOnly,
                    ManageFileAssociation = false, ManageOpenWith = false
                };
                if (i == 0)
                {
                    foreach (var file in files)
                    {
                        rule.Extensions.Add(file.Target);
                        rule.ProgIdMap.Add(file.Target, file.ProgId);
                    }
                }
                if (i < links.Count)
                {
                    rule.Protocols.AddRange(links[i].Select(item => item.Target));
                    rule.ProtocolProgId = links[i].Key;
                }
                var labels = rule.Extensions.Concat(rule.Protocols.Select(p => p + ":")).ToArray();
                var sample = string.Join("、", labels.Take(3));
                rule.Name = $"{app.Key} · {sample}" + (labels.Length > 3 ? $" 等 {labels.Length} 项" : "");
                rules.Add(rule);
            }
        }
        return rules.AsReadOnly();
    }

    [ComImport, Guid("591209C7-767B-42B2-9FBA-44EE4615F2C7")]
    private class AssociationRegistration { }

    // IApplicationAssociationRegistration 的首个方法。只声明只读查询。
    [ComImport, Guid("4E530B0A-E611-4C77-A3AC-9031D022281B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAssociations
    {
        [PreserveSig]
        int QueryCurrentDefault([MarshalAs(UnmanagedType.LPWStr)] string target, int type, int level,
            [MarshalAs(UnmanagedType.LPWStr)] out string? progId);
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint kind, string target, string? extra,
        [Out] StringBuilder buffer, ref uint length);
}
