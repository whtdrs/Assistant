using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Assistant.Services;

public static class RememberedUsernameStore
{
    private static readonly string DirectoryPath = Path.Combine(
        AppContext.BaseDirectory, "Data", "Auth");
    private static readonly string UsernamePath = Path.Combine(
        DirectoryPath, "remembered-username.dat");
    private static readonly string LegacyCredentialsPath = Path.Combine(
        DirectoryPath, "remembered-credentials.dat");

    public static void Save(string username)
    {
        Directory.CreateDirectory(DirectoryPath);
        byte[]? plainText = null;
        var temporaryPath = UsernamePath + ".tmp";
        try
        {
            plainText = JsonSerializer.SerializeToUtf8Bytes(new { Username = username });
            var protectedBytes = ProtectedData.Protect(
                plainText, optionalEntropy: null, scope: DataProtectionScope.CurrentUser);
            File.WriteAllBytes(temporaryPath, protectedBytes);
            File.Move(temporaryPath, UsernamePath, overwrite: true);
        }
        finally
        {
            if (plainText is not null)
                CryptographicOperations.ZeroMemory(plainText);

            TryDelete(temporaryPath);
        }
    }

    public static string? Load()
    {
        var username = TryReadUsername(UsernamePath);
        if (username is not null)
            return username;

        // Migrate old DPAPI credentials by extracting only the username, then
        // deleting the legacy file that also contained the user's password.
        username = TryReadUsername(LegacyCredentialsPath);
        if (File.Exists(LegacyCredentialsPath))
            TryDelete(LegacyCredentialsPath);

        if (!string.IsNullOrWhiteSpace(username))
            Save(username);

        return username;
    }

    private static string? TryReadUsername(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var protectedBytes = File.ReadAllBytes(path);
            var plainText = ProtectedData.Unprotect(
                protectedBytes, optionalEntropy: null, scope: DataProtectionScope.CurrentUser);
            try
            {
                using var document = JsonDocument.Parse(plainText);
                return document.RootElement.TryGetProperty("Username", out var value) &&
                       value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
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
            TryDelete(path);
            return null;
        }
    }

    public static void Clear()
    {
        TryDelete(UsernamePath);
        TryDelete(UsernamePath + ".tmp");
        TryDelete(LegacyCredentialsPath);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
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
