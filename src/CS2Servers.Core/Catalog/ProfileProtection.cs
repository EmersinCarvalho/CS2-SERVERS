using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CS2Servers.Core.Catalog;

// Protect the entire document, including unknown imported fields and options containing secrets.
public static class ProfileProtection
{
    private static readonly byte[] Header = Encoding.ASCII.GetBytes("CS2V2-DPAPI-1\n");
    public static bool IsProtected(byte[] bytes) => bytes.AsSpan().StartsWith(Header);
    public static byte[] Encode(byte[] plain) => Header.Concat(Transform(plain, true)).ToArray();
    public static byte[] Decode(byte[] stored) => IsProtected(stored) ? Transform(stored[Header.Length..], false) : stored;

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);

    private static byte[] Transform(byte[] bytes, bool encrypt)
    {
        if (!OperatingSystem.IsWindows()) throw new IOException("O perfil protegido requer Windows.");
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var input = new Blob { Length = bytes.Length, Data = pin.AddrOfPinnedObject() };
        Blob output = default;
        try
        {
            bool ok = encrypt
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new IOException("Não foi possível aceder ao perfil protegido deste utilizador Windows.");
            byte[] result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally { if (output.Data != IntPtr.Zero) LocalFree(output.Data); pin.Free(); }
    }
}
