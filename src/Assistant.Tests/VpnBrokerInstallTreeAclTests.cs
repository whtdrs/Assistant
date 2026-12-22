extern alias VpnBrokerAssembly;

using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using BrokerProgram = VpnBrokerAssembly::VpnBroker.Program;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBrokerInstallTreeAclTests
{
    [Fact]
    public async Task RepairsExplicitUsersModifyAcesAndSetsAdministratorsAsOwner()
    {
        var temporaryRoot = Path.Combine(
            Path.GetTempPath(), "AssistantVpnTreeAcl-" + Guid.NewGuid().ToString("N"));
        var assistantRoot = Path.Combine(temporaryRoot, "Assistant");
        var vpnRoot = Path.Combine(assistantRoot, "Vpn");
        var nestedDirectory = Path.Combine(vpnRoot, "SingBox", "1.14.10", "X64");
        Directory.CreateDirectory(nestedDirectory);

        try
        {
            var executable = Path.Combine(nestedDirectory, "sing-box.exe");
            await File.WriteAllTextAsync(executable, "ACL integration fixture");

            await RunIcaclsAsync(vpnRoot, "/grant", "*S-1-5-32-545:(M)");
            await RunIcaclsAsync(Path.Combine(vpnRoot, "SingBox"), "/grant", "*S-1-5-32-545:(M)");
            await RunIcaclsAsync(nestedDirectory, "/grant", "*S-1-5-32-545:(M)");
            await RunIcaclsAsync(executable, "/grant", "*S-1-5-32-545:(M)");

            using var vpnLock = await BrokerProgram.SecureVpnInstallTreeAsync(vpnRoot, assistantRoot);
            Assert.NotNull(vpnLock);

            var competingLock = await BrokerProgram.SecureVpnInstallTreeAsync(vpnRoot, assistantRoot);
            Assert.Null(competingLock);

            // Closing the broker's lock handle (including on process termination) must
            // allow the next broker instance to acquire the exclusive installation lock.
            vpnLock!.Dispose();
            using var reacquiredLock = await BrokerProgram.SecureVpnInstallTreeAsync(vpnRoot, assistantRoot);
            Assert.NotNull(reacquiredLock);

            AssertProtected(assistantRoot, isDirectory: true);
            AssertProtected(vpnRoot, isDirectory: true);
            AssertProtected(Path.Combine(vpnRoot, "SingBox"), isDirectory: true);
            AssertProtected(Path.Combine(vpnRoot, "SingBox", "1.14.10"), isDirectory: true);
            AssertProtected(nestedDirectory, isDirectory: true);
            AssertProtected(executable, isDirectory: false);
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    private static void AssertProtected(string path, bool isDirectory)
    {
        FileSystemSecurity security = isDirectory
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);

        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        Assert.Equal(administrators, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);

        var writeRights =
            FileSystemRights.WriteData |
            FileSystemRights.AppendData |
            FileSystemRights.CreateFiles |
            FileSystemRights.CreateDirectories |
            FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes |
            FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;

        var rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            targetType: typeof(SecurityIdentifier));

        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.IdentityReference.Equals(users) &&
                rule.AccessControlType == AccessControlType.Allow)
            {
                Assert.False((rule.FileSystemRights & writeRights) != 0);
            }
        }
    }

    private static async Task RunIcaclsAsync(string path, params string[] arguments)
    {
        var icaclsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "icacls.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = icaclsPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(path);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start icacls for the ACL test.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        Assert.True(process.ExitCode == 0, $"icacls failed: {output} {error}");
    }
}
