using System.Diagnostics;
using System.Text.Json;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class XrayConfigIntegrationTests
{
    [Fact]
    public async Task GeneratedTunnelConfigPassesPinnedXrayValidatorWhenAvailable()
    {
        const string link = "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?encryption=none&security=tls&sni=example.com&type=tcp";
        var config = new XrayConfigBuilder().BuildTunnelConfig("VLESS", link);

        using (var document = JsonDocument.Parse(config))
        {
            var tun = document.RootElement.GetProperty("inbounds")[0].GetProperty("settings");
            Assert.Equal("AssistantVPN", tun.GetProperty("name").GetString());
            Assert.Contains("dns", tun.GetProperty("autoSystemWfpBlockLeak").EnumerateArray()
                .Select(value => value.GetString()));
            Assert.Contains("misconfigtun", tun.GetProperty("autoSystemWfpBlockLeak").EnumerateArray()
                .Select(value => value.GetString()));
            Assert.Contains("0.0.0.0/0", tun.GetProperty("autoSystemRoutingTable").EnumerateArray()
                .Select(value => value.GetString()));
            Assert.Contains("::/0", tun.GetProperty("autoSystemRoutingTable").EnumerateArray()
                .Select(value => value.GetString()));
        }

        var executable = Environment.GetEnvironmentVariable("ASSISTANT_XRAY_EXE");
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            return;

        var configPath = Path.Combine(Path.GetTempPath(), $"assistant-xray-test-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(configPath, config);
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "run", "-test", "-c", configPath }
            }) ?? throw new InvalidOperationException("Pinned Xray validator did not start.");

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            var output = (await stdout) + Environment.NewLine + (await stderr);
            Assert.True(process.ExitCode == 0,
                $"Xray rejected the generated TUN configuration (exit {process.ExitCode}): {output}");
        }
        finally
        {
            try { File.Delete(configPath); } catch { }
        }
    }
}
