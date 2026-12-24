using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class HappLinkDecryptorTests
{
    [Fact]
    public void RejectsMalformedCrypt4WithoutEchoingTheInput()
    {
        const string input = "happ://crypt4/not-a-valid-secret-payload";
        var error = Assert.Throws<InvalidOperationException>(() => HappLinkDecryptor.DecryptLink(input));
        Assert.DoesNotContain(input, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsOversizedHappCryptLinkBeforeCallingNativeCode()
    {
        var input = "happ://crypt5/" + new string('A', 3 * 1024 * 1024);
        var error = Assert.Throws<InvalidOperationException>(() => HappLinkDecryptor.DecryptLink(input));
        Assert.Contains("3 МБ", error.Message, StringComparison.Ordinal);
    }
}
