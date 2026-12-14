using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Verso.Core.Providers;

internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static byte[] Transform(byte[] bytes, bool protect)
    {
        if (OperatingSystem.IsMacOS()) return MacKeychain.Transform(bytes, protect);
        var input = new Blob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        Blob output = default;
        try
        {
            Marshal.Copy(bytes, 0, input.Data, input.Size);
            const int forbidUi = 1;
            var success = protect
                ? CryptProtectData(ref input, 0, 0, 0, 0, forbidUi, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, forbidUi, out output);
            if (!success) throw new Win32Exception();
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            Marshal.Copy(new byte[input.Size], 0, input.Data, input.Size);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != 0)
            {
                if (!protect) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
    }
}
