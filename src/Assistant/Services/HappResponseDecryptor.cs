using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Assistant.Services;

internal static class HappResponseDecryptor
{
    private const int MaximumBodyBytes = 2 * 1024 * 1024;
    private const int MaximumOutputBytes = 2 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    [DllImport("assistant_happ", EntryPoint = "assistant_happ_response_decrypt",
        CallingConvention = CallingConvention.Cdecl)]
    private static extern int DecryptNative(
        byte[] keyName, nuint keyNameLength,
        byte[] body, nuint bodyLength,
        byte[] tag, nuint tagLength,
        out IntPtr output, out nuint outputLength);

    [DllImport("assistant_happ", EntryPoint = "assistant_happ_free",
        CallingConvention = CallingConvention.Cdecl)]
    private static extern void FreeNative(IntPtr buffer, nuint length);

    internal static bool TryDecrypt(Uri source, string body, string? encryptTag, out string plaintext)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(body);
        plaintext = body;
        if (string.IsNullOrWhiteSpace(encryptTag) || !TryGetKeyName(source, out var keyName))
            return false;

        var keyBytes = Encoding.ASCII.GetBytes(keyName);
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var tagBytes = Encoding.UTF8.GetBytes(encryptTag.Trim());
        if (bodyBytes.Length > MaximumBodyBytes || tagBytes.Length > 128)
        {
            CryptographicOperations.ZeroMemory(keyBytes);
            CryptographicOperations.ZeroMemory(bodyBytes);
            CryptographicOperations.ZeroMemory(tagBytes);
            throw new InvalidOperationException("Зашифрованный ответ Happ превышает допустимый размер.");
        }

        IntPtr output = IntPtr.Zero;
        nuint outputLength = 0;
        try
        {
            var status = DecryptNative(
                keyBytes, (nuint)keyBytes.Length,
                bodyBytes, (nuint)bodyBytes.Length,
                tagBytes, (nuint)tagBytes.Length,
                out output, out outputLength);
            if (status != 0 || output == IntPtr.Zero || outputLength == 0 ||
                outputLength > (nuint)MaximumOutputBytes)
                throw new InvalidOperationException(
                    "Не удалось расшифровать зашифрованный ответ Happ. Проверьте целостность подписки.");

            var plaintextBytes = new byte[checked((int)outputLength)];
            try
            {
                Marshal.Copy(output, plaintextBytes, 0, plaintextBytes.Length);
                plaintext = StrictUtf8.GetString(plaintextBytes);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintextBytes);
            }
        }
        finally
        {
            if (output != IntPtr.Zero)
                FreeNative(output, outputLength);
            CryptographicOperations.ZeroMemory(keyBytes);
            CryptographicOperations.ZeroMemory(bodyBytes);
            CryptographicOperations.ZeroMemory(tagBytes);
        }
    }

    private static bool TryGetKeyName(Uri source, out string keyName)
    {
        keyName = string.Empty;
        foreach (var part in source.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator < 0)
                continue;

            string name;
            string value;
            try
            {
                name = Uri.UnescapeDataString(part[..separator].Replace('+', ' '));
                if (!name.Equals("key", StringComparison.Ordinal))
                    continue;
                value = Uri.UnescapeDataString(part[(separator + 1)..].Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                return false;
            }

            if (value.Length != 5 || !value.StartsWith("key", StringComparison.Ordinal) ||
                !int.TryParse(value.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) ||
                ordinal is < 1 or > 90)
                return false;

            keyName = value;
            return true;
        }
        return false;
    }
}
