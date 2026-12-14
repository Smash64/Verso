using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Runtime.Versioning;

namespace Verso.Core.Providers;

[SupportedOSPlatform("macos")]
internal static class MacKeychain
{
    const string Security = "/System/Library/Frameworks/Security.framework/Security";
    const string Service = "com.smash64.verso.secrets", Account = "workspace-v1";
    [DllImport(Security)]
    static extern int SecKeychainFindGenericPassword(IntPtr chain, int n, string service, int m, string account,
        out int length, out IntPtr data, IntPtr item);
    [DllImport(Security)]
    static extern int SecKeychainAddGenericPassword(IntPtr chain, int n, string service, int m, string account,
        int length, byte[] data, IntPtr item);
    [DllImport(Security)]
    static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);

    static readonly object Gate = new();
    static byte[] ReadKey(bool create)
    {
        lock (Gate)
        {
            int result = SecKeychainFindGenericPassword(0, Service.Length, Service, Account.Length, Account, out int len, out var ptr, 0);
            if (result == 0)
            {
                try
                {
                    if (len != 32) throw new CryptographicException("无效的钥匙串记录");
                    var key = new byte[len];
                    Marshal.Copy(ptr,key,0,len);
                    return key;
                }
                finally { SecKeychainItemFreeContent(0,ptr); }
            }
            if (result == -25300 && create)
            {
                var key = RandomNumberGenerator.GetBytes(32);
                result = SecKeychainAddGenericPassword(0, Service.Length,Service,Account.Length,Account,key.Length,key,0);
                if (result == 0) return key;
                CryptographicOperations.ZeroMemory(key);
                if (result == -25299) return ReadKey(false);
            }
            throw new CryptographicException($"无法访问 macOS 钥匙串 ({result})");
        }
    }

    public static byte[] Transform(byte[] input, bool protect)
    {
        var key = ReadKey(protect);
        try
        {
            using var aes = new AesGcm(key,16);
            if (protect)
            {
                var output = new byte[input.Length+28];
                RandomNumberGenerator.Fill(output.AsSpan(0,12));
                aes.Encrypt(output.AsSpan(0,12),input,output.AsSpan(28),output.AsSpan(12,16));
                return output;
            }
            if (input.Length<28) throw new CryptographicException();
            var plain = new byte[input.Length-28];
            aes.Decrypt(input.AsSpan(0,12),input.AsSpan(28),input.AsSpan(12,16),plain);
            return plain;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
