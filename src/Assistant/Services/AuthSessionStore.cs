using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Assistant.Services;

public sealed record StoredAuthSession(string Username, string RefreshToken);

public static class AuthSessionStore
{
    private const string CredentialTarget = "Assistant/AuthSession/v1";
    private static readonly string LegacySessionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant",
        "auth-session.dat");

    public static void Save(AuthSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var plainText = JsonSerializer.SerializeToUtf8Bytes(
            new StoredAuthSession(session.Username, session.RefreshToken));
        try
        {
            WindowsCredentialStore.Write(CredentialTarget, plainText);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainText);
        }

        TryDeleteLegacyFile();
    }

    public static StoredAuthSession? Load()
    {
        try
        {
            var storedBytes = WindowsCredentialStore.Read(CredentialTarget);
            if (storedBytes is not null)
            {
                try
                {
                    var stored = JsonSerializer.Deserialize<StoredAuthSession>(storedBytes);
                    if (stored is not null &&
                        !string.IsNullOrWhiteSpace(stored.Username) &&
                        !string.IsNullOrWhiteSpace(stored.RefreshToken))
                        return stored;

                    WindowsCredentialStore.Delete(CredentialTarget);
                    return null;
                }
                catch (JsonException)
                {
                    WindowsCredentialStore.Delete(CredentialTarget);
                    return null;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(storedBytes);
                }
            }

            var legacy = LoadLegacySession();
            if (legacy is null)
                return null;

            Save(new AuthSession(
                UserId: string.Empty,
                Username: legacy.Username,
                AccessToken: string.Empty,
                RefreshToken: legacy.RefreshToken,
                ExpiresAt: DateTimeOffset.MinValue));
            return legacy;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
            CryptographicException or JsonException or Win32Exception or InvalidDataException)
        {
            return null;
        }
    }

    private static StoredAuthSession? LoadLegacySession()
    {
        if (!File.Exists(LegacySessionPath))
            return null;

        try
        {
            var protectedBytes = File.ReadAllBytes(LegacySessionPath);
            var plainText = ProtectedData.Unprotect(
                protectedBytes,
                optionalEntropy: null,
                scope: DataProtectionScope.CurrentUser);
            try
            {
                var stored = JsonSerializer.Deserialize<StoredAuthSession>(plainText);
                if (stored is null ||
                    string.IsNullOrWhiteSpace(stored.Username) ||
                    string.IsNullOrWhiteSpace(stored.RefreshToken))
                    return null;

                return stored;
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
        finally
        {
            TryDeleteLegacyFile();
        }
    }

    public static void Clear()
    {
        WindowsCredentialStore.Delete(CredentialTarget);
        TryDeleteLegacyFile();
    }

    private static void TryDeleteLegacyFile()
    {
        try
        {
            if (File.Exists(LegacySessionPath))
                File.Delete(LegacySessionPath);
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
