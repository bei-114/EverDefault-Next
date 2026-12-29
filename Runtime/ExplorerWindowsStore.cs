using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace EverDefault.Next;

// The host supplies no paths. Open every component separately and keep the
// ordinary parent handle pinned throughout each single-key transaction.
[SupportedOSPlatform("windows")]
internal class ExplorerWindowsStore : IExplorerStore
{
    private const int Query = 1, Set = 2, Create = 4, OpenLink = 8, Delete = 0x10000, ReadControl = 0x20000;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);

    protected virtual SafeRegistryHandle Parent(bool desktop)
    {
        using var user = WindowsIdentity.GetCurrent();
        if (!Environment.UserInteractive || !user.IsAuthenticated || user.IsSystem ||
            user.User?.IsAccountSid() != true || new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("请在未提升权限的普通用户桌面端操作。");
        string root = desktop ? ExplorerCatalog.UserDesktop : ExplorerCatalog.UserComputer;
        return OpenPath(root[5..]);
    }

    protected static SafeRegistryHandle OpenPath(string subKey)
    {
        var current = new SafeRegistryHandle(new IntPtr(unchecked((int)0x80000001)), ownsHandle: false);
        try
        {
            var parts = subKey.Split('\\');
            for (int i = 0; i < parts.Length; i++)
            {
                var next = Open(current, parts[i], i == parts.Length - 1 ? Query | Create | ReadControl : Query);
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static SafeRegistryHandle Open(SafeRegistryHandle parent, string name, int access)
    {
        var result = RegOpenKeyExW(parent, name, OpenLink, access, out var key);
        if (result != 0)
        {
            key?.Dispose();
            throw new InvalidOperationException($"入口不存在或没有必要的权限（系统代码 {result}）。");
        }
        uint bytes = 0;
        if (RegQueryValueExW(key, "SymbolicLinkValue", 0, out _, null, ref bytes) != 2)
        {
            key.Dispose();
            throw new InvalidOperationException("位置包含链接或无法验证，请仅观察此入口。");
        }
        return key;
    }

    private static InvalidOperationException Complex() =>
        new("仅限普通叶项，可包含一个默认字符串。带子项、其他值或特殊权限的入口仅供观察。");

    private static RawSecurityDescriptor Permissions(SafeRegistryHandle key)
    {
        uint size = 65536;
        byte[] buffer = new byte[size];
        // Read owner and DACL only. Never set or relax permissions.
        if (RegGetKeySecurity(key, 1 | 4, buffer, ref size) != 0) throw Complex();
        return new RawSecurityDescriptor(buffer, 0);
    }

    private static void CheckPermissions(SafeRegistryHandle parent, SafeRegistryHandle child)
    {
        var inherited = Permissions(parent);
        var current = Permissions(child);
        if (current.Owner != inherited.Owner || current.DiscretionaryAcl is not { } acl ||
            acl.Count == 0 || current.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected))
            throw Complex();
        // Registry children created without an explicit security descriptor
        // can have the same default permissions without the inherited marker.
        // Do not infer this from the owner alone. Compare every propagating
        // entry in order, including its type, identity, flags and access mask.
        if (!acl.Cast<GenericAce>().All(a => a.IsInherited) &&
            !MatchesParentDefaults(inherited.DiscretionaryAcl, acl)) throw Complex();
    }

    internal static bool MatchesParentDefaults(RawAcl? parent, RawAcl child)
    {
        if (parent == null || child.Count == 0 || parent.Revision != child.Revision) return false;
        int index = 0;
        foreach (GenericAce source in parent)
        {
            if (source is not CommonAce || source.PropagationFlags != PropagationFlags.None) return false;
            if ((source.AceFlags & AceFlags.ContainerInherit) == 0)
            {
                if ((source.AceFlags & AceFlags.ObjectInherit) != 0) return false;
                continue;
            }
            if (index >= child.Count) return false;
            var expected = source.Copy();
            var actual = child[index++].Copy();
            expected.AceFlags &= ~AceFlags.Inherited;
            actual.AceFlags &= ~AceFlags.Inherited;
            if (!expected.Equals(actual)) return false;
        }
        return index == child.Count;
    }

    private static ExplorerLeaf Read(SafeRegistryHandle key)
    {
        uint chars = 1;
        if (RegQueryInfoKeyW(key, new char[1], ref chars, 0, out var children, 0, 0, out var values, 0, 0, 0,
            out var modified) != 0 || chars != 0 || children != 0 || values > 1) throw Complex();
        if (values == 0) return new(modified, null);

        // Read bytes directly. RegistryKey.GetValue can silently normalize
        // incomplete REG_SZ strings and cannot distinguish an extra terminator.
        var bytes = new byte[2050];
        uint length = (uint)bytes.Length;
        if (RegQueryValueExW(key, "", 0, out var type, bytes, ref length) != 0 || type != 1 ||
            length < 2 || length % 2 != 0 || length > bytes.Length ||
            bytes[length - 1] != 0 || bytes[length - 2] != 0) throw Complex();
        try
        {
            var value = Utf16.GetString(bytes, 0, (int)length - 2);
            if (value.Contains('\0')) throw Complex();
            return new(modified, value);
        }
        catch (DecoderFallbackException) { throw Complex(); }
    }

    public ExplorerLeaf Inspect(bool desktop, Guid id)
    {
        using var parent = Parent(desktop);
        using var key = Open(parent, id.ToString("B"), Query | ReadControl | Delete);
        CheckPermissions(parent, key);
        return Read(key);
    }

    private static void Transaction(Action<SafeFileHandle> operation)
    {
        using var tx = CreateTransaction(0, 0, 0, 0, 0, 10000, 0);
        if (tx.IsInvalid) throw new InvalidOperationException("Windows 注册表事务不可用，操作已取消。");
        try
        {
            operation(tx);
            if (!CommitTransaction(tx))
                throw new InvalidOperationException("未能提交操作，请重新扫描并核对备份。");
        }
        catch
        {
            RollbackTransaction(tx);
            throw;
        }
    }

    public void Remove(bool desktop, Guid id, ExplorerLeaf expected)
    {
        using var parent = Parent(desktop);
        var name = id.ToString("B");
        using var pinned = Open(parent, name, Query | ReadControl | Delete);
        CheckPermissions(parent, pinned);
        if (Read(pinned) != expected) throw Changed();
        Transaction(tx =>
        {
            var result = RegOpenKeyTransactedW(parent, name, 0, Query | Delete, out var key, tx, 0);
            using (key)
            {
                if (result != 0 || Read(key) != expected) throw Changed();
                if (RegDeleteKeyTransactedW(parent, name, 0, 0, tx, 0) != 0) throw Changed();
            }
        });
    }

    private static InvalidOperationException Changed() =>
        new("入口发生变化或无法独占操作。已保留备份，请重新扫描。");

    public void Restore(bool desktop, Guid id, string? value)
    {
        using var parent = Parent(desktop);
        var name = id.ToString("B");
        // Probe the link itself, including dangling links. Only an explicit
        // ERROR_FILE_NOT_FOUND permits a create attempt. The transaction must
        // still report a new key even if the probe was successful.
        var probe = RegOpenKeyExW(parent, name, OpenLink, Query, out var existing);
        existing?.Dispose();
        if (probe != 2)
            throw new InvalidOperationException("同名入口已存在或无法确认其状态，未覆盖原项。");
        Transaction(tx =>
        {
            var result = RegCreateKeyTransactedW(parent, name, 0, 0, 0, Query | Set, 0, out var key,
                out var disposition, tx, 0);
            using (key)
            {
                // REG_CREATED_NEW_KEY is mandatory. Never write to a reopened key,
                // even if it has the same GUID, no values or the original name.
                if (result != 0 || disposition != 1)
                    throw new InvalidOperationException("同名入口已经存在或无法新建，未覆盖原项。");
                if (value != null)
                {
                    var bytes = Utf16.GetBytes(value + '\0');
                    if (RegSetValueExW(key, "", 0, 1, bytes, bytes.Length) != 0)
                        throw new InvalidOperationException("无法写入默认名称，恢复已取消。");
                }
                if (Read(key).Value != value) throw new InvalidOperationException("未能核实恢复内容，操作已取消。");
            }
        });
    }

    public byte[] Protect(byte[] data) => ExplorerDataProtection.Transform(data, protect: true);
    public byte[] Unprotect(byte[] data) => ExplorerDataProtection.Transform(data, protect: false);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle parent, string name, int options, int access,
        out SafeRegistryHandle key);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegGetKeySecurity(SafeRegistryHandle key, int information, [Out] byte[] data, ref uint length);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryInfoKeyW(SafeRegistryHandle key, [Out] char[] keyClass, ref uint length,
        nint reserved, out uint subKeys, nint maxKeyName, nint maxClass, out uint values, nint maxValueName,
        nint maxData, nint security, out long lastWrite);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out int type,
        [Out] byte[]? data, ref uint length);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(SafeRegistryHandle key, string name, int reserved, int type,
        byte[] bytes, int length);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyTransactedW(SafeRegistryHandle parent, string name, int options, int access,
        out SafeRegistryHandle key, SafeFileHandle tx, nint extended);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegDeleteKeyTransactedW(SafeRegistryHandle parent, string name, int view, int reserved,
        SafeFileHandle tx, nint extended);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyTransactedW(SafeRegistryHandle parent, string name, int reserved, nint keyClass,
        int options, int access, nint security, out SafeRegistryHandle key, out int disposition, SafeFileHandle tx, nint extended);

    [DllImport("ktmw32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle CreateTransaction(nint security, nint id, int options, int isolation,
        int flags, int timeout, nint description);

    [DllImport("ktmw32.dll", ExactSpelling = true)]
    private static extern bool CommitTransaction(SafeFileHandle tx);

    [DllImport("ktmw32.dll", ExactSpelling = true)]
    private static extern bool RollbackTransaction(SafeFileHandle tx);
}
