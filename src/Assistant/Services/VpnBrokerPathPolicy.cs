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
        IEnumerable<string> candidatePaths,
        IEnumerable<string> trustedProgramFilesRoots)
    {
        ArgumentNullException.ThrowIfNull(candidatePaths);
        ArgumentNullException.ThrowIfNull(trustedProgramFilesRoots);

        var roots = trustedProgramFilesRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var candidateValue in candidatePaths)
        {
            if (string.IsNullOrWhiteSpace(candidateValue))
                continue;

            var candidate = Path.GetFullPath(candidateValue);
            if (!File.Exists(candidate))
                continue;

            foreach (var root in roots)
            {
                if (IsWithinRoot(candidate, root) && !HasReparsePointBetween(candidate, root))
                    return candidate;
            }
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
