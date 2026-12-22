using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class HappResponseDecryptorTests
{
    [Fact]
    public void DoesNotAttemptDecryptionWithoutHappKeyOrTag()
    {
        var url = new Uri("https://sub.example.test/profile?key=key01");
        Assert.False(HappResponseDecryptor.TryDecrypt(url, "plain response", null, out var plaintext));
        Assert.Equal("plain response", plaintext);
        Assert.False(HappResponseDecryptor.TryDecrypt(
            new Uri("https://sub.example.test/profile"), "plain response", "AA==", out plaintext));
    }

    [Fact]
    public void RejectsMalformedEncryptedResponseWithoutEchoingBodyOrTag()
    {
        var body = "not-a-valid-encrypted-body";
        var tag = "not-a-valid-tag";
        var error = Assert.Throws<InvalidOperationException>(() =>
            HappResponseDecryptor.TryDecrypt(
                new Uri("https://sub.example.test/profile?key=key01"), body, tag, out _));

        Assert.DoesNotContain(body, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(tag, error.Message, StringComparison.Ordinal);
    }
}
