using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Assistant.Services;

public sealed class VpnSubscriptionStore
{
    private readonly string _storePath;

    public VpnSubscriptionStore()
        : this(AppDataPaths.VpnData("subscriptions.dat"))
    {
        var legacyPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Assistant", "Vpn", "subscriptions.dat");
        AppDataPaths.MigrateLegacyFile(legacyPath, _storePath);
    }

    internal VpnSubscriptionStore(string storePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storePath);
        _storePath = Path.GetFullPath(storePath);
    }

    private const int MaximumStoreBytes = 32 * 1024 * 1024;
    private const int MaximumEncryptedStoreBytes = MaximumStoreBytes + 64 * 1024;
    private const int MaximumSubscriptions = 128;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        MaxDepth = 16
    };

    public IReadOnlyList<VpnSubscription> Load()
    {
        if (!File.Exists(_storePath))
            return Array.Empty<VpnSubscription>();

        try
        {
            var fileLength = new FileInfo(_storePath).Length;
            if (fileLength is <= 0 or > MaximumEncryptedStoreBytes)
                throw new InvalidOperationException("Локальное хранилище VPN превышает допустимый размер.");

            var encrypted = File.ReadAllBytes(_storePath);
            var decrypted = Unprotect(encrypted);
            try
            {
                var subscriptionCount = CountSubscriptions(decrypted);
                ValidateStoreLimits(decrypted.Length, subscriptionCount);
                return JsonSerializer.Deserialize<List<VpnSubscription>>(decrypted, JsonOptions)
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
        var directory = Path.GetDirectoryName(_storePath)!;
        Directory.CreateDirectory(directory);

        var items = subscriptions.ToList();
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(items, JsonOptions);
        byte[]? encrypted = null;
        // A unique sibling temp file avoids collisions between concurrent app instances.
        var temporaryPath = _storePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            ValidateStoreLimits(plainBytes.Length, items.Count);
            encrypted = Protect(plainBytes);
            if (encrypted.Length > MaximumEncryptedStoreBytes)
                throw new InvalidOperationException("Зашифрованное хранилище VPN превышает допустимый размер.");

            File.WriteAllBytes(temporaryPath, encrypted);
            File.Move(temporaryPath, _storePath, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            if (encrypted is not null)
                CryptographicOperations.ZeroMemory(encrypted);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    internal static void ValidateStoreLimits(int contentBytes, int subscriptionCount)
    {
        if (contentBytes is < 0 or > MaximumStoreBytes)
            throw new InvalidOperationException("Локальное хранилище VPN превышает допустимый размер 32 МБ.");

        if (subscriptionCount is < 0 or > MaximumSubscriptions)
            throw new InvalidOperationException("Можно хранить не более 128 VPN-подписок.");
    }

    private static int CountSubscriptions(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("VPN subscription store must be a JSON array.");

        var count = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == 0)
                return count;

            if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 1)
            {
                count++;
                if (count > MaximumSubscriptions)
                    throw new InvalidOperationException("Можно хранить не более 128 VPN-подписок.");
            }
        }

        throw new JsonException("VPN subscription store is incomplete.");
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
            // DPAPI copies input into unmanaged memory. Wipe that buffer before releasing it.
            ZeroNativeMemory(inputPointer, input.Length);
            Marshal.FreeHGlobal(inputPointer);

            if (outputBlob.Data != IntPtr.Zero)
            {
                // Unprotect returns plaintext in a native allocation; clear it before LocalFree.
                if (!protect)
                    ZeroNativeMemory(outputBlob.Data, outputBlob.Size);
                LocalFree(outputBlob.Data);
            }

            CryptographicOperations.ZeroMemory(input);
        }
    }

    private static void ZeroNativeMemory(IntPtr pointer, int length)
    {
        if (pointer == IntPtr.Zero || length <= 0)
            return;

        var zeroBuffer = new byte[Math.Min(length, 64 * 1024)];
        for (var offset = 0; offset < length; offset += zeroBuffer.Length)
        {
            var count = Math.Min(zeroBuffer.Length, length - offset);
            Marshal.Copy(zeroBuffer, 0, IntPtr.Add(pointer, offset), count);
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
