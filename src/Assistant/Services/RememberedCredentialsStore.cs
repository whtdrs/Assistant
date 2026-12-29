using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Assistant.Services;

public sealed record StoredCredentials(string Username, string Password);

public static class RememberedCredentialsStore
{
    private static readonly string CredentialsPath = Path.Combine(
        AppContext.BaseDirectory, "Data", "Auth", "remembered-credentials.dat");

    public static void Save(string username, string password)
    {
        var directory = Path.GetDirectoryName(CredentialsPath)
            ?? throw new InvalidOperationException("Could not resolve the credentials directory.");
        Directory.CreateDirectory(directory);

        var plainText = JsonSerializer.SerializeToUtf8Bytes(
            new StoredCredentials(username, password));
        try
        {
            var protectedBytes = ProtectedData.Protect(
                plainText, optionalEntropy: null, scope: DataProtectionScope.CurrentUser);
            var temporaryPath = CredentialsPath + ".tmp";
            File.WriteAllBytes(temporaryPath, protectedBytes);
            File.Move(temporaryPath, CredentialsPath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainText);
        }
    }

    public static StoredCredentials? Load()
    {
        if (!File.Exists(CredentialsPath))
            return null;

        try
        {
            var protectedBytes = File.ReadAllBytes(CredentialsPath);
            var plainText = ProtectedData.Unprotect(
                protectedBytes, optionalEntropy: null, scope: DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<StoredCredentials>(plainText);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainText);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
            CryptographicException or JsonException)
        {
            Clear();
            return null;
        }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(CredentialsPath))
                File.Delete(CredentialsPath);
        }
        catch (IOException)
        {
            // A later login can retry cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // A later login can retry cleanup.
        }
    }
}
