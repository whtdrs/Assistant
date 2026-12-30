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

        try
        {
            SaveStored(new StoredAuthSession(session.Username, session.RefreshToken));
        }
        catch (Win32Exception exception)
        {
            // Session persistence is best-effort. A temporary Credential Manager
            // failure must not turn a successful login or token refresh into a failure.
            System.Diagnostics.Trace.TraceWarning(
                "Assistant could not persist the authentication session: {0}", exception.Message);

            try
            {
                WindowsCredentialStore.Delete(CredentialTarget);
            }
            catch (Win32Exception)
            {
                // The old credential cannot be trusted after a failed replacement.
            }

            TryDeleteLegacyFile();
        }
    }

    private static void SaveStored(StoredAuthSession stored)
    {
        var plainText = JsonSerializer.SerializeToUtf8Bytes(stored);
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
                    {
                        TryDeleteLegacyFile();
                        return stored;
                    }

                    WindowsCredentialStore.Delete(CredentialTarget);
                    TryDeleteLegacyFile();
                    return null;
                }
                catch (JsonException)
                {
                    WindowsCredentialStore.Delete(CredentialTarget);
                    TryDeleteLegacyFile();
                    return null;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(storedBytes);
                }
            }

            var legacy = LoadLegacySession();
            if (legacy is null)
            {
                TryDeleteLegacyFile();
                return null;
            }

            SaveStored(legacy);
            return legacy;
        }
        catch (InvalidDataException)
        {
            try { WindowsCredentialStore.Delete(CredentialTarget); }
            catch (Win32Exception) { }
            TryDeleteLegacyFile();
            return null;
        }
        catch (Win32Exception)
        {
            // Do not leave a legacy refresh-token file behind when Credential
            // Manager is unavailable; the user can sign in again.
            TryDeleteLegacyFile();
            return null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
            CryptographicException or JsonException)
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
    }

    public static void Clear()
    {
        try
        {
            WindowsCredentialStore.Delete(CredentialTarget);
        }
        catch (Win32Exception)
        {
            // A failed credential cleanup must not prevent the app from signing out.
        }
        finally
        {
            TryDeleteLegacyFile();
        }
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
