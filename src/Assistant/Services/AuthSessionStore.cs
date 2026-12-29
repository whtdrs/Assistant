using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Assistant.Services;

public sealed record StoredAuthSession(string Username, string RefreshToken);

public static class AuthSessionStore
{
    private static readonly string SessionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant",
        "auth-session.dat");

    public static void Save(AuthSession session)
    {
        var directory = Path.GetDirectoryName(SessionPath)
            ?? throw new InvalidOperationException("Could not resolve the session directory.");

        Directory.CreateDirectory(directory);

        byte[]? plainText = null;
        var temporaryPath = SessionPath + ".tmp";
        try
        {
            var stored = new StoredAuthSession(session.Username, session.RefreshToken);
            plainText = JsonSerializer.SerializeToUtf8Bytes(stored);
            var protectedBytes = ProtectedData.Protect(
                plainText,
                optionalEntropy: null,
                scope: DataProtectionScope.CurrentUser);

            File.WriteAllBytes(temporaryPath, protectedBytes);
            File.Move(temporaryPath, SessionPath, overwrite: true);
        }
        finally
        {
            if (plainText is not null)
                CryptographicOperations.ZeroMemory(plainText);

            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    public static StoredAuthSession? Load()
    {
        if (!File.Exists(SessionPath))
            return null;

        try
        {
            var protectedBytes = File.ReadAllBytes(SessionPath);
            var plainText = ProtectedData.Unprotect(
                protectedBytes,
                optionalEntropy: null,
                scope: DataProtectionScope.CurrentUser);

            try
            {
                return JsonSerializer.Deserialize<StoredAuthSession>(plainText);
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
        TryDeleteTemporaryFile(SessionPath + ".tmp");
        try
        {
            if (File.Exists(SessionPath))
                File.Delete(SessionPath);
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

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // A later save or launch can retry cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // A later save or launch can retry cleanup.
        }
    }
}
