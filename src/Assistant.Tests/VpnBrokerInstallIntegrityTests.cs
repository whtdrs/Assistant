extern alias VpnBrokerAssembly;

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using BrokerProgram = VpnBrokerAssembly::VpnBroker.Program;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBrokerInstallIntegrityTests
{
    [Fact]
    public void AcceptsInstallOnlyWhenBothFilesMatchProtectedMarker()
    {
        WithInstallFixture((directory, marker, executable, runtime) =>
        {
            Assert.True(BrokerProgram.HasValidInstallMarker(
                marker, executable, runtime, "1.14.10", "a".PadRight(64, 'a')));
        });
    }

    [Fact]
    public void RejectsModifiedEngineExecutable()
    {
        WithInstallFixture((_, marker, executable, runtime) =>
        {
            File.WriteAllText(executable, "modified engine");
            Assert.False(BrokerProgram.HasValidInstallMarker(
                marker, executable, runtime, "1.14.10", "a".PadRight(64, 'a')));
        });
    }

    [Fact]
    public void RejectsModifiedRuntimeLibrary()
    {
        WithInstallFixture((_, marker, executable, runtime) =>
        {
            File.WriteAllText(runtime, "modified runtime");
            Assert.False(BrokerProgram.HasValidInstallMarker(
                marker, executable, runtime, "1.14.10", "a".PadRight(64, 'a')));
        });
    }

    [Fact]
    public void RejectsWrongVersionOrArchiveDigest()
    {
        WithInstallFixture((_, marker, executable, runtime) =>
        {
            Assert.False(BrokerProgram.HasValidInstallMarker(
                marker, executable, runtime, "9.9.9", "a".PadRight(64, 'a')));
            Assert.False(BrokerProgram.HasValidInstallMarker(
                marker, executable, runtime, "1.14.10", "b".PadRight(64, 'b')));
        });
    }

    [Fact]
    public void RejectsLegacyMarkerWithoutExtractedFileDigests()
    {
        WithInstallFixture((_, marker, executable, runtime) =>
        {
            File.WriteAllText(marker, "1.14.10\n" + "a".PadRight(64, 'a') + "\n");
            Assert.False(BrokerProgram.HasValidInstallMarker(
                marker, executable, runtime, "1.14.10", "a".PadRight(64, 'a')));
        });
    }

    [Fact]
    public void ReadsInstalledFileDigestFromNestedPinnedArchiveEntry()
    {
        var fileBytes = Encoding.UTF8.GetBytes("pinned engine fixture");
        var archiveBytes = CreateArchive("release/sing-box.exe", fileBytes);

        var actual = BrokerProgram.GetArchiveEntrySha256(archiveBytes, "sing-box.exe");
        var expected = Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void RejectsMissingPinnedArchiveEntry()
    {
        var archiveBytes = CreateArchive("release/other.dll", Encoding.UTF8.GetBytes("fixture"));

        Assert.Throws<InvalidOperationException>(
            () => BrokerProgram.GetArchiveEntrySha256(archiveBytes, "sing-box.exe"));
    }

    [Fact]
    public void BackupCleanupFailureDoesNotAffectCommittedInstall()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "AssistantVpnBackupCleanup-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(root, "engine.old");
        var committedInstall = Path.Combine(root, "engine");
        Directory.CreateDirectory(backup);
        Directory.CreateDirectory(committedInstall);

        var lockedFile = Path.Combine(backup, "locked.bin");
        File.WriteAllText(lockedFile, "old engine");
        var committedMarker = Path.Combine(committedInstall, ".assistant-install");
        File.WriteAllText(committedMarker, "verified new engine");

        try
        {
            using (var lockHandle = new FileStream(
                lockedFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                BrokerProgram.TryDeleteBackupDirectory(backup);
                Assert.True(Directory.Exists(committedInstall));
                Assert.Equal("verified new engine", File.ReadAllText(committedMarker));
                Assert.True(Directory.Exists(backup));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CleanupStaleBackupsDeletesOnlyGuidNamedSiblingDirectories()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "AssistantVpnStaleBackup-" + Guid.NewGuid().ToString("N"));
        var installPath = Path.Combine(root, "engine");
        var staleBackup = installPath + ".old-" + Guid.NewGuid().ToString("N");
        var unrelatedBackup = installPath + ".old-not-a-guid";

        Directory.CreateDirectory(staleBackup);
        Directory.CreateDirectory(unrelatedBackup);
        File.WriteAllText(Path.Combine(staleBackup, "old.bin"), "stale");
        File.WriteAllText(Path.Combine(unrelatedBackup, "keep.bin"), "keep");

        try
        {
            BrokerProgram.CleanupStaleBackupDirectories(installPath);

            Assert.False(Directory.Exists(staleBackup));
            Assert.True(Directory.Exists(unrelatedBackup));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(unrelatedBackup, "keep.bin")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CleanupStaleStagingDirectoriesDeletesOnlyMatchingGuidDirectories()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "AssistantVpnStaleStaging-" + Guid.NewGuid().ToString("N"));
        var staleStaging = Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N"));
        var unrelatedStaging = Path.Combine(root, ".install-not-a-guid");
        var otherEngineStaging = Path.Combine(root, ".install-singbox-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(staleStaging);
        Directory.CreateDirectory(unrelatedStaging);
        Directory.CreateDirectory(otherEngineStaging);
        File.WriteAllText(Path.Combine(unrelatedStaging, "keep.bin"), "keep");
        File.WriteAllText(Path.Combine(otherEngineStaging, "keep.bin"), "other");

        try
        {
            BrokerProgram.CleanupStaleStagingDirectories(root, ".install-");

            Assert.False(Directory.Exists(staleStaging));
            Assert.True(Directory.Exists(unrelatedStaging));
            Assert.True(Directory.Exists(otherEngineStaging));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(unrelatedStaging, "keep.bin")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] CreateArchive(string entryName, byte[] contents)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryName);
            using var entryStream = entry.Open();
            entryStream.Write(contents);
        }

        return stream.ToArray();
    }

    private static void WithInstallFixture(
        Action<string, string, string, string> action)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "AssistantVpnIntegrity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var executable = Path.Combine(directory, "engine.exe");
            var runtime = Path.Combine(directory, "runtime.dll");
            var marker = Path.Combine(directory, ".assistant-install");
            File.WriteAllText(executable, "verified engine");
            File.WriteAllText(runtime, "verified runtime");

            var archiveHash = "a".PadRight(64, 'a');
            var executableHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable))).ToLowerInvariant();
            var runtimeHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(runtime))).ToLowerInvariant();
            File.WriteAllText(marker,
                "1.14.10\n" + archiveHash + "\n" + executableHash + "\n" + runtimeHash + "\n",
                new UTF8Encoding(false));

            action(directory, marker, executable, runtime);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
