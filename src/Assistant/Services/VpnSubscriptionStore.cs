using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Assistant.Services;

public sealed class VpnSubscriptionStore
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "Vpn", "subscriptions.dat");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    public IReadOnlyList<VpnSubscription> Load()
    {
        if (!File.Exists(StorePath))
            return Array.Empty<VpnSubscription>();

        try
        {
            var encrypted = File.ReadAllBytes(StorePath);
            var decrypted = Unprotect(encrypted);
            try
            {
                var json = Encoding.UTF8.GetString(decrypted);
                return JsonSerializer.Deserialize<List<VpnSubscription>>(json, JsonOptions)
                    ?? new List<VpnSubscription>();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(decrypted);
            }
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException(
                "Не удалось расшифровать локальные VPN-подписки текущего пользователя Windows.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                "Локальное хранилище VPN-подписок повреждено. Исходный файл не изменён.");
        }
    }

    public void Save(IEnumerable<VpnSubscription> subscriptions)
    {
        var directory = Path.GetDirectoryName(StorePath)!;
        Directory.CreateDirectory(directory);

        var json = JsonSerializer.Serialize(subscriptions, JsonOptions);
        var encrypted = Protect(Encoding.UTF8.GetBytes(json));
        var temporaryPath = StorePath + ".tmp";

        try
        {
            File.WriteAllBytes(temporaryPath, encrypted);
            File.Move(temporaryPath, StorePath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static byte[] Protect(byte[] input) => Transform(input, protect: true);
    private static byte[] Unprotect(byte[] input) => Transform(input, protect: false);

    private static byte[] Transform(byte[] input, bool protect)
    {
        var inputPointer = Marshal.AllocHGlobal(input.Length);
        Marshal.Copy(input, 0, inputPointer, input.Length);
        var inputBlob = new DataBlob { Size = input.Length, Data = inputPointer };
        DataBlob outputBlob = default;

        try
        {
            var success = protect
                ? CryptProtectData(ref inputBlob, "Assistant VPN subscriptions", IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, 0, out outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, 0, out outputBlob);

            if (!success)
                throw new CryptographicException(Marshal.GetLastWin32Error());

            var output = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, output, 0, output.Length);
            return output;
        }
        finally
        {
            Marshal.FreeHGlobal(inputPointer);
            if (outputBlob.Data != IntPtr.Zero)
                LocalFree(outputBlob.Data);
            CryptographicOperations.ZeroMemory(input);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob input, string description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob input, IntPtr description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
