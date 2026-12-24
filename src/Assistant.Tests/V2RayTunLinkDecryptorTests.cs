using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class V2RayTunLinkDecryptorTests
{
    [Fact]
    public void RejectsMalformedCryptLinkWithoutEchoingTheInput()
    {
        const string input = "v2raytun://crypt/not-a-valid-secret-payload";
        var error = Assert.Throws<InvalidOperationException>(() => V2RayTunLinkDecryptor.DecryptLink(input));
        Assert.DoesNotContain(input, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsOversizedCryptLinkBeforeCallingNativeCode()
    {
        var input = "v2raytun://crypt/" + new string('A', 3 * 1024 * 1024);
        var error = Assert.Throws<InvalidOperationException>(() => V2RayTunLinkDecryptor.DecryptLink(input));
        Assert.Contains("3 МБ", error.Message, StringComparison.Ordinal);
    }
}
