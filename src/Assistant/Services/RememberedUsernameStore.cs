using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Assistant.Services;

public static class RememberedUsernameStore
{
    private const string CredentialTarget = "Assistant/RememberedUsername/v1";
    private static readonly string DirectoryPath = Path.Combine(
        AppContext.BaseDirectory, "Data", "Auth");
    private static readonly string UsernamePath = Path.Combine(
        DirectoryPath, "remembered-username.dat");
    private static readonly string LegacyCredentialsPath = Path.Combine(
        DirectoryPath, "remembered-credentials.dat");

    public static void Save(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            Clear();
            return;
        }

        var plainText = JsonSerializer.SerializeToUtf8Bytes(username);
        try
        {
            WindowsCredentialStore.Write(CredentialTarget, plainText);
        }
        catch (Win32Exception)
        {
            // Remembering a username is optional; do not block sign-in if
            // Windows Credential Manager is temporarily unavailable.
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainText);
            TryDeleteLegacyFiles();
        }
    }

    public static string? Load()
    {
        try
        {
            var storedBytes = WindowsCredentialStore.Read(CredentialTarget);
            if (storedBytes is not null)
            {
                try
                {
                    var username = JsonSerializer.Deserialize<string>(storedBytes);
                    if (!string.IsNullOrWhiteSpace(username))
                    {
                        TryDeleteLegacyFiles();
                        return username;
                    }

                    WindowsCredentialStore.Delete(CredentialTarget);
                    TryDeleteLegacyFiles();
                    return null;
                }
                catch (JsonException)
                {
                    WindowsCredentialStore.Delete(CredentialTarget);
                    TryDeleteLegacyFiles();
                    return null;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(storedBytes);
                }
            }
        }
        catch (InvalidDataException)
        {
            try { WindowsCredentialStore.Delete(CredentialTarget); }
            catch (Win32Exception) { }
            TryDeleteLegacyFiles();
            return null;
        }
        catch (Win32Exception)
        {
            // Preserve only the username in memory, then remove legacy files
            // even when Credential Manager cannot be reached.
            var legacyUsername = TryReadUsername(UsernamePath)
                ?? TryReadUsername(LegacyCredentialsPath);
            TryDeleteLegacyFiles();
            return legacyUsername;
        }

        // Migrate old username-only and legacy credential files. The legacy
        // credential reader extracts only the username; the password is never
        // copied to Credential Manager and the old file is then deleted.
        var usernameFromFile = TryReadUsername(UsernamePath)
            ?? TryReadUsername(LegacyCredentialsPath);

        if (!string.IsNullOrWhiteSpace(usernameFromFile))
            Save(usernameFromFile);
        else
            TryDeleteLegacyFiles();

        return usernameFromFile;
    }

    public static void Clear()
    {
        try
        {
            WindowsCredentialStore.Delete(CredentialTarget);
        }
        catch (Win32Exception)
        {
            // The preference is non-sensitive; local cleanup still proceeds.
        }
        finally
        {
            TryDeleteLegacyFiles();
        }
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
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("Username", out var value) ||
                    value.ValueKind != JsonValueKind.String)
                    return null;

                return value.GetString();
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
            return null;
        }
    }

    private static void TryDeleteLegacyFiles()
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
            // A later launch can retry cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // A later launch can retry cleanup.
        }
    }
}
