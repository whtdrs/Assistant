using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Assistant.Services;

internal static class HappCrypt5Decryptor
{
    private const int MaximumInputBytes = 3 * 1024 * 1024;
    private const int MaximumOutputBytes = 2 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    [DllImport("assistant_happ", EntryPoint = "assistant_happ_crypt5_decrypt",
        CallingConvention = CallingConvention.Cdecl)]
    private static extern int DecryptNative(
        byte[] input, nuint inputLength, out IntPtr output, out nuint outputLength);

    [DllImport("assistant_happ", EntryPoint = "assistant_happ_free",
        CallingConvention = CallingConvention.Cdecl)]
    private static extern void FreeNative(IntPtr buffer, nuint length);

    internal static string DecryptLink(string link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (!link.StartsWith("happ://crypt5/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Поддерживается только формат Happ crypt5.");

        var input = Encoding.UTF8.GetBytes(link);
        if (input.Length > MaximumInputBytes)
        {
            CryptographicOperations.ZeroMemory(input);
            throw new InvalidOperationException("Ссылка Happ превышает допустимый размер 3 МБ.");
        }

        IntPtr output = IntPtr.Zero;
        nuint outputLength = 0;
        try
        {
            var status = DecryptNative(input, (nuint)input.Length, out output, out outputLength);
            if (status != 0 || output == IntPtr.Zero || outputLength == 0 ||
                outputLength > (nuint)MaximumOutputBytes)
                throw new InvalidOperationException(
                    "Не удалось расшифровать Happ crypt5. Проверьте ссылку и её целостность.");

            var plaintext = new byte[checked((int)outputLength)];
            try
            {
                Marshal.Copy(output, plaintext, 0, plaintext.Length);
                return StrictUtf8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            if (output != IntPtr.Zero)
                FreeNative(output, outputLength);
            CryptographicOperations.ZeroMemory(input);
        }
    }
}
