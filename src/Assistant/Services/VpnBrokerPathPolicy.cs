using System.IO;

namespace Assistant.Services;

/// <summary>
/// Prevents elevating a broker executable from a user-writable application directory.
/// The broker must live below a Windows Program Files root, and no path component
/// between that root and the executable may be a reparse point.
/// </summary>
internal static class VpnBrokerPathPolicy
{
    internal static string? GetTrustedBrokerPath(
        string applicationBaseDirectory,
        IEnumerable<string> trustedProgramFilesRoots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationBaseDirectory);
        ArgumentNullException.ThrowIfNull(trustedProgramFilesRoots);

        var appDirectory = Path.GetFullPath(applicationBaseDirectory);
        var brokerPath = Path.GetFullPath(Path.Combine(appDirectory, "VpnBroker.exe"));
        if (!File.Exists(brokerPath))
            return null;

        foreach (var rootValue in trustedProgramFilesRoots)
        {
            if (string.IsNullOrWhiteSpace(rootValue))
                continue;

            var root = Path.GetFullPath(rootValue);
            if (!IsWithinRoot(appDirectory, root) ||
                !IsWithinRoot(brokerPath, root) ||
                HasReparsePointBetween(brokerPath, root))
            {
                continue;
            }

            return brokerPath;
        }

        return null;
    }

    internal static bool IsWithinRoot(string candidatePath, string rootPath)
    {
        var candidate = Path.GetFullPath(candidatePath);
        var root = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasReparsePointBetween(string candidatePath, string rootPath)
    {
        var root = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = Path.GetFullPath(candidatePath);

        while (true)
        {
            if (!File.Exists(current) && !Directory.Exists(current))
                return true;

            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return true;

            if (current.Equals(root, StringComparison.OrdinalIgnoreCase))
                return false;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) ||
                (!parent.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                 !IsWithinRoot(parent, root)))
            {
                return true;
            }

            current = parent;
        }
    }
}
