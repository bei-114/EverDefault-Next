using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EverDefault.Next;

// DPAPI, current user only. No prompts, machine-wide key or application secret.
[SupportedOSPlatform("windows")]
internal static class ExplorerDataProtection
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public nint Bytes;
    }

    public static byte[] Transform(byte[] data, bool protect)
    {
        const int noPrompt = 1;
        var input = new Blob { Size = data.Length, Bytes = Marshal.AllocHGlobal(data.Length) };
        Blob output = default;
        try
        {
            Marshal.Copy(data, 0, input.Bytes, data.Length);
            bool ok = protect
                ? CryptProtectData(ref input, 0, 0, 0, 0, noPrompt, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, noPrompt, out output);
            if (!ok || output.Size is <= 0 or > 65536 || output.Bytes == 0)
                throw new InvalidOperationException("无法保护或核实入口备份，请使用原 Windows 用户并检查文件完整性。");
            byte[] result = new byte[output.Size];
            Marshal.Copy(output.Bytes, result, 0, output.Size);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Bytes);
            if (output.Bytes != 0) LocalFree(output.Bytes);
        }
    }

    [DllImport("crypt32.dll", ExactSpelling = true)]
    private static extern bool CryptProtectData(ref Blob input, nint description, nint entropy,
        nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", ExactSpelling = true)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy,
        nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);
}
