using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBrokerPathPolicyTests
{
    [Fact]
    public void AllowsBrokerUnderTrustedProgramFilesRoot()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var appDirectory = Path.Combine(root, "Assistant");
            Directory.CreateDirectory(appDirectory);
            var broker = Path.Combine(appDirectory, "VpnBroker.exe");
            File.WriteAllBytes(broker, [0x4D, 0x5A]);

            var result = VpnBrokerPathPolicy.GetTrustedBrokerPath(appDirectory, [root]);

            Assert.Equal(Path.GetFullPath(broker), result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RejectsBrokerInUserWritableDirectory()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var appDirectory = Path.Combine(root, "Assistant");
            Directory.CreateDirectory(appDirectory);
            File.WriteAllBytes(Path.Combine(appDirectory, "VpnBroker.exe"), [0x4D, 0x5A]);

            Assert.Null(VpnBrokerPathPolicy.GetTrustedBrokerPath(appDirectory, []));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RejectsPathThatOnlySharesTrustedRootPrefix()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var trustedRoot = Path.Combine(root, "Program Files");
            var lookalike = Path.Combine(root, "Program Files-Evil", "Assistant");
            Directory.CreateDirectory(lookalike);
            File.WriteAllBytes(Path.Combine(lookalike, "VpnBroker.exe"), [0x4D, 0x5A]);

            Assert.Null(VpnBrokerPathPolicy.GetTrustedBrokerPath(lookalike, [trustedRoot]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RejectsApplicationDirectoryEqualToTrustedRoot()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(root, "VpnBroker.exe"), [0x4D, 0x5A]);

            Assert.Null(VpnBrokerPathPolicy.GetTrustedBrokerPath(root, [root]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "AssistantVpnBrokerPath-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
