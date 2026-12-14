using System.Security.Cryptography;
using System.Text;

namespace Verso.Core.Providers;

public sealed class LocalSecrets(string credentialsDirectory)
{
    public string? Read(string key)
    {
        byte[] encrypted;
        try { encrypted = File.ReadAllBytes(SecretPath(key)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var plaintext = Dpapi.Transform(encrypted, false);
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public void Write(string key, string secret)
    {
        var path = SecretPath(key);
        if (string.IsNullOrWhiteSpace(secret) || secret.Length > 8192 || secret.Any(char.IsControl))
            throw new ArgumentException("API 密钥为空或包含无效字符。", nameof(secret));
        Directory.CreateDirectory(credentialsDirectory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var plaintext = Encoding.UTF8.GetBytes(secret.Trim());
        try
        {
            File.WriteAllBytes(temporary, Dpapi.Transform(plaintext, true));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            File.Delete(temporary);
        }
    }

    public void Remove(string key)
    {
        try { File.Delete(SecretPath(key)); }
        catch (DirectoryNotFoundException) { }
    }

    private string SecretPath(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(credentialsDirectory, "api-" + hash + ".dpapi");
    }
}
