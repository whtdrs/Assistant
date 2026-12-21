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
            var brokerDirectory = Path.Combine(root, "Assistant", "VpnBroker");
            Directory.CreateDirectory(brokerDirectory);
            var broker = Path.Combine(brokerDirectory, "VpnBroker.exe");
            File.WriteAllBytes(broker, [0x4D, 0x5A]);

            var result = VpnBrokerPathPolicy.GetTrustedBrokerPath([broker], [root]);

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
            var broker = Path.Combine(root, "VpnBroker.exe");
            File.WriteAllBytes(broker, [0x4D, 0x5A]);

            Assert.Null(VpnBrokerPathPolicy.GetTrustedBrokerPath([broker], []));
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
            var lookalike = Path.Combine(root, "Program Files-Evil", "Assistant", "VpnBroker");
            Directory.CreateDirectory(lookalike);
            var broker = Path.Combine(lookalike, "VpnBroker.exe");
            File.WriteAllBytes(broker, [0x4D, 0x5A]);

            Assert.Null(VpnBrokerPathPolicy.GetTrustedBrokerPath([broker], [trustedRoot]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RejectsMissingBroker()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var broker = Path.Combine(root, "Assistant", "VpnBroker", "VpnBroker.exe");

            Assert.Null(VpnBrokerPathPolicy.GetTrustedBrokerPath([broker], [root]));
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
