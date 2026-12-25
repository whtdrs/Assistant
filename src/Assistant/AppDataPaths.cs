using System.IO;

namespace Assistant;

/// <summary>Centralized writable storage owned by Assistant.</summary>
internal static class AppDataPaths
{
    public static string Root => AppContext.BaseDirectory;
    public static string Data(params string[] parts) => Ensure(Path.Combine([Root, "Data", .. parts]));
    public static string VpnData(params string[] parts) => Data(["Vpn", .. parts]);
    public static string Cache(params string[] parts) => Ensure(Path.Combine([Root, "Cache", .. parts]));
    public static string Backups(params string[] parts) => Ensure(Path.Combine([Root, "Backups", .. parts]));
    public static string Reports(params string[] parts) => Ensure(Path.Combine([Root, "Reports", .. parts]));
    public static string Logs(params string[] parts) => Ensure(Path.Combine([Root, "Logs", .. parts]));
    public static string Temporary(params string[] parts) => Ensure(Path.Combine([Root, "Temp", .. parts]));

    public static void MigrateLegacyFile(string legacyPath, string destinationPath)
    {
        if (File.Exists(destinationPath) || !File.Exists(legacyPath)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var temporary = destinationPath + "." + Guid.NewGuid().ToString("N") + ".migration";
        try
        {
            File.Copy(legacyPath, temporary, overwrite: false);
            File.Move(temporary, destinationPath, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string Ensure(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Assistant storage path escaped the application directory.");
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        return fullPath;
    }
}
