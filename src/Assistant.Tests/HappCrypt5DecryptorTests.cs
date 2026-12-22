using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class HappCrypt5DecryptorTests
{
    [Fact]
    public void RejectsMalformedCrypt5WithoutEchoingTheInput()
    {
        const string input = "happ://crypt5/not-a-valid-secret-payload";
        var error = Assert.Throws<InvalidOperationException>(
            () => HappCrypt5Decryptor.DecryptLink(input));

        Assert.DoesNotContain(input, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsOversizedCrypt5BeforeCallingNativeCode()
    {
        var input = "happ://crypt5/" + new string('A', 3 * 1024 * 1024);
        var error = Assert.Throws<InvalidOperationException>(
            () => HappCrypt5Decryptor.DecryptLink(input));

        Assert.Contains("3 МБ", error.Message, StringComparison.Ordinal);
    }
}
