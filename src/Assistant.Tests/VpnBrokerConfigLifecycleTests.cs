extern alias VpnBrokerAssembly;

using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using BrokerProgram = VpnBrokerAssembly::VpnBroker.Program;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBrokerConfigLifecycleTests
{
    [Fact]
    public void ProtectedConfigIsReadableByRequestingUserButNotWritable()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = Path.Combine(
            Path.GetTempPath(), "AssistantVpnConfig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string? configPath = null;

        try
        {
            var userSid = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
            const string config = "{\"log\":{\"level\":\"warn\"}}";

            configPath = BrokerProgram.WriteProtectedConfig(directory, userSid, config);

            Assert.Equal(config, File.ReadAllText(configPath, Encoding.UTF8));
            Assert.False((File.GetAttributes(configPath) & FileAttributes.ReparsePoint) != 0);

            var security = new FileInfo(configPath).GetAccessControl(
                AccessControlSections.Access);
            Assert.True(security.AreAccessRulesProtected);

            var rules = security.GetAccessRules(
                includeExplicit: true,
                includeInherited: true,
                targetType: typeof(SecurityIdentifier));

            var allRules = rules.Cast<FileSystemAccessRule>().ToArray();
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administratorsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            foreach (var rule in allRules.Where(rule => rule.AccessControlType == AccessControlType.Allow))
            {
                Assert.True(
                    rule.IdentityReference.Equals(userSid) ||
                    rule.IdentityReference.Equals(systemSid) ||
                    rule.IdentityReference.Equals(administratorsSid),
                    $"Unexpected principal can access the temporary VPN config: {rule.IdentityReference}");
            }

            Assert.Contains(allRules, rule =>
                rule.IdentityReference.Equals(systemSid) &&
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);
            Assert.Contains(allRules, rule =>
                rule.IdentityReference.Equals(administratorsSid) &&
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);

            var userRules = allRules
                .Where(rule => rule.IdentityReference.Equals(userSid) &&
                               rule.AccessControlType == AccessControlType.Allow)
                .ToArray();

            Assert.Contains(userRules, rule =>
                (rule.FileSystemRights & FileSystemRights.ReadData) != 0);
            Assert.All(userRules, rule =>
                Assert.False((rule.FileSystemRights &
                    (FileSystemRights.WriteData |
                     FileSystemRights.AppendData |
                     FileSystemRights.Delete |
                     FileSystemRights.ChangePermissions |
                     FileSystemRights.TakeOwnership)) != 0));
        }
        finally
        {
            if (configPath is not null && File.Exists(configPath))
                File.Delete(configPath);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void StaleConfigCleanupPreservesCurrentBrokerAndRemovesReusedPidFile()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = Path.Combine(
            Path.GetTempPath(), "AssistantVpnConfigCleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            using var current = Process.GetCurrentProcess();
            var processId = current.Id;
            var startTicks = current.StartTime.ToUniversalTime().Ticks;

            var activePath = Path.Combine(
                directory, $"active-{processId}-{startTicks}-{Guid.NewGuid():N}.json");
            var reusedPidPath = Path.Combine(
                directory, $"active-{processId}-{startTicks - 1}-{Guid.NewGuid():N}.json");
            File.WriteAllText(activePath, "active");
            File.WriteAllText(reusedPidPath, "stale");

            BrokerProgram.CleanupStaleConfigFiles(directory);

            Assert.True(File.Exists(activePath));
            Assert.False(File.Exists(reusedPidPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ConfigOwnerCheckMatchesPidAndProcessCreationTime()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var current = Process.GetCurrentProcess();
        var startTicks = current.StartTime.ToUniversalTime().Ticks;

        Assert.True(BrokerProgram.IsConfigOwnerProcessRunning(current.Id, startTicks));
        Assert.False(BrokerProgram.IsConfigOwnerProcessRunning(current.Id, startTicks - 1));
        Assert.False(BrokerProgram.IsConfigOwnerProcessRunning(int.MaxValue, startTicks));
    }
}
