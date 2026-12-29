using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace EverDefault.Next;

/// <summary>只处理策略允许的当前用户软件设置，永远不创建键。异常不包含路径、值名或值数据。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsValueStore : IValueStore
{
    private const int QueryValue = 0x0001, SetValue = 0x0002;
    private const int OpenLink = 0x0008, LinkType = 6;
    private const int NotFound = 2;
    private const int MaxBytes = 8192 * sizeof(char);
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private static readonly object WriteGate = new();

    public ProtectedValue Read(ValueTarget target)
    {
        ValidateTarget(target);
        using var key = Open(target.SubKey, write: false);
        return ReadValue(key, target.Name);
    }

    public bool TryReplace(ValueTarget target, ProtectedValue expected, ProtectedValue desired)
    {
        ValidateTarget(target);
        if (expected is null || desired is null || !ProtectionPolicy.Valid(expected) || !ProtectionPolicy.Valid(desired))
            throw new ArgumentException("值或类型不符合保护条件。");

        // 只串行化本进程内的写入。跨进程没有原子比较交换，必须在同一个句柄上核对两次。
        lock (WriteGate)
        {
            bool change = expected != desired;
            using var key = Open(target.SubKey, write: change);
            var payload = change && desired.Exists
                ? Encode(desired)
                : (Kind: RegistryValueKind.Unknown, Data: Array.Empty<byte>());
            if (ReadValue(key, target.Name) != expected) return false;
            if (!change) return true;

            int code = desired.Exists
                ? RegSetValueExW(key, target.Name, 0, payload.Kind, payload.Data, payload.Data.Length)
                : RegDeleteValueW(key, target.Name);
            if (code != 0) throw new IOException($"指定值更新失败（系统代码 {code}）。");
            if (ReadValue(key, target.Name) != desired)
                throw new IOException("写入后复核失败，当前状态可能已改变。");
            return true;
        }
    }

    private static void ValidateTarget(ValueTarget target)
    {
        if (target is null || !ProtectionPolicy.IsAllowed(target))
            throw new ArgumentException("目标不在允许的用户设置范围内。");
    }

    private static SafeRegistryHandle Open(string subKey, bool write)
    {
        // 按段打开链接本身，避免任一中间键把后续访问引向其他位置。
        var current = new SafeRegistryHandle(new IntPtr(unchecked((int)0x80000001)), ownsHandle: false);
        try
        {
            var parts = subKey.Split('\\');
            for (int i = 0; i < parts.Length; i++)
            {
                var rights = QueryValue;
                if (write && i == parts.Length - 1) rights |= SetValue;
                var code = RegOpenKeyExW(current, parts[i], OpenLink, rights, out var child);
                if (code != 0)
                {
                    child?.Dispose();
                    throw new IOException($"无法打开现有设置键（系统代码 {code}）。");
                }

                current.Dispose();
                current = child;
                // 只查询类型，不读取链接内容。无法判断时终止访问。
                uint size = 0;
                code = RegQueryValueExW(current, "SymbolicLinkValue", 0, out var type, null, ref size);
                if (code != NotFound && (code != 0 || type == LinkType))
                    throw new IOException("无法确认目标是普通设置键。");
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static ProtectedValue ReadValue(SafeRegistryHandle key, string name)
    {
        // 一次读取，避免先询问长度再取数据期间值被替换。超出上限或读取失败一律报错。
        var buffer = ArrayPool<byte>.Shared.Rent(MaxBytes);
        try
        {
            uint length = MaxBytes;
            int code = RegQueryValueExW(key, name, 0, out int type, buffer, ref length);
            if (code == NotFound) return new ProtectedValue(false);
            if (code != 0 || length > MaxBytes)
                throw new IOException($"无法完整读取指定值（系统代码 {code}）。");

            var bytes = buffer.AsSpan(0, (int)length);
            var kind = (RegistryValueKind)type;
            var data = kind switch
            {
                RegistryValueKind.String when length >= 2 && length % 2 == 0 &&
                    bytes[^1] == 0 && bytes[^2] == 0 => Utf16.GetString(bytes[..^2]),
                RegistryValueKind.DWord when length == 4 =>
                    BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
                RegistryValueKind.QWord when length == 8 =>
                    BinaryPrimitives.ReadInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
                _ => throw new InvalidDataException("指定值的类型或长度不支持无损还原。")
            };
            var result = new ProtectedValue(true, kind.ToString(), data);
            if (!ProtectionPolicy.Valid(result))
                throw new InvalidDataException("指定值无法无损还原。");
            return result;
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("指定值的字符编码无效。");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static (RegistryValueKind Kind, byte[] Data) Encode(ProtectedValue value)
    {
        // Valid 已保证十进制规范格式和字符可编码。Windows 整数按小端序写入。
        switch (value.Kind)
        {
            case "String":
                return (RegistryValueKind.String, Utf16.GetBytes(value.Data + '\0'));
            case "DWord":
                var dword = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(dword, int.Parse(value.Data!, CultureInfo.InvariantCulture));
                return (RegistryValueKind.DWord, dword);
            case "QWord":
                var qword = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(qword, long.Parse(value.Data!, CultureInfo.InvariantCulture));
                return (RegistryValueKind.QWord, qword);
            default:
                throw new InvalidDataException("不支持此值类型。");
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle parent, string path, int options, int access,
        out SafeRegistryHandle key);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out int kind,
        [Out] byte[]? data, ref uint length);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(SafeRegistryHandle key, string name, int reserved,
        RegistryValueKind kind, byte[] data, int length);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int RegDeleteValueW(SafeRegistryHandle key, string name);
}
