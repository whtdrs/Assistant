extern alias VpnBrokerAssembly;
using System.Diagnostics;
using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Principal;
using BrokerProgram = VpnBrokerAssembly::VpnBroker.Program;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBrokerPipeLifecycleTests
{
    [Fact]
    public async Task BrokerAuthenticatesNamedPipeClientSidByImpersonation()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pipeName = "AssistantVpn_ClientSid_" + Guid.NewGuid().ToString("N");
        var currentSid = new SecurityIdentifier(WindowsIdentity.GetCurrent().User!.Value);
        var unrelatedSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var serverTask = Task.Run(() => BrokerProgram.CreateConnectedPipe(pipeName, currentSid));

        using var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        await client.ConnectAsync(5_000);
        using var server = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        using var clientWriter = new StreamWriter(
            client, System.Text.Encoding.UTF8, 1024, leaveOpen: true)
        {
            AutoFlush = true
        };
        using var serverReader = new StreamReader(
            server, System.Text.Encoding.UTF8, false, 1024, leaveOpen: true);

        await clientWriter.WriteLineAsync("authenticate");
        Assert.Equal("authenticate", await serverReader.ReadLineAsync());

        Assert.True(BrokerProgram.IsPipeClientSid(server, currentSid));
        Assert.False(BrokerProgram.IsPipeClientSid(server, unrelatedSid));
    }

    [Fact]
    public void BrokerPipeRejectsAnExistingLocalPipeInstance()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pipeName = "AssistantVpn_Squat_" + Guid.NewGuid().ToString("N");
        var userSid = new SecurityIdentifier(WindowsIdentity.GetCurrent().User!.Value);
        using var existingServer = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var exception = Assert.Throws<Win32Exception>(
            () => BrokerProgram.CreateConnectedPipe(pipeName, userSid));

        Assert.True(
            exception.NativeErrorCode is 5 or 231,
            $"Unexpected named-pipe collision error: {exception.NativeErrorCode}");
    }

    [Fact]
    public async Task OverlappedBrokerPipeAcceptsLocalClientAndTransfersCommands()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pipeName = "AssistantVpn_Test_" + Guid.NewGuid().ToString("N");
        var userSid = new SecurityIdentifier(WindowsIdentity.GetCurrent().User!.Value);

        var serverTask = Task.Run(() => BrokerProgram.CreateConnectedPipe(pipeName, userSid));
        using var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await client.ConnectAsync(5_000);
            using var server = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

            var command = System.Text.Encoding.UTF8.GetBytes("start\n");
            await client.WriteAsync(command);
            await client.FlushAsync();

            var received = new byte[command.Length];
            var read = await server.ReadAsync(received).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(command.Length, read);
            Assert.Equal(command, received);

            var response = System.Text.Encoding.UTF8.GetBytes("started\n");
            await server.WriteAsync(response);
            await server.FlushAsync();

            var reply = new byte[response.Length];
            var replyRead = await client.ReadAsync(reply).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(response.Length, replyRead);
            Assert.Equal(response, reply);
        }
        finally
        {
            if (serverTask.IsCompletedSuccessfully)
                (await serverTask).Dispose();
            else if (serverTask.IsFaulted)
                _ = serverTask.Exception;
        }
    }

    [Fact]
    public async Task PendingBrokerReadCanBeCancelledWhenEngineExits()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pipeName = "AssistantVpn_CancelRead_" + Guid.NewGuid().ToString("N");
        var userSid = new SecurityIdentifier(WindowsIdentity.GetCurrent().User!.Value);
        var serverTask = Task.Run(() => BrokerProgram.CreateConnectedPipe(pipeName, userSid));

        using var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        await client.ConnectAsync(5_000);
        using var server = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(
            server, System.Text.Encoding.UTF8, false, 4096, leaveOpen: true);
        using var cancellation = new CancellationTokenSource();

        var pendingRead = BrokerProgram.ReadBoundedLineAsync(
            reader, 128 * 1024, cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await pendingRead.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task BrokerDetectsActualClientProcessTerminationAsPipeEof()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pipeName = "AssistantVpn_ClientExit_" + Guid.NewGuid().ToString("N");
        var userSid = new SecurityIdentifier(WindowsIdentity.GetCurrent().User!.Value);
        var serverTask = Task.Run(() => BrokerProgram.CreateConnectedPipe(pipeName, userSid));
        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");

        using var clientProcess = Process.Start(new ProcessStartInfo
        {
            FileName = powershell,
            Arguments = "-NoProfile -NonInteractive -Command " +
                "\"$p = [IO.Pipes.NamedPipeClientStream]::new('.', '" + pipeName +
                "', [IO.Pipes.PipeDirection]::InOut); $p.Connect(10000); Start-Sleep -Seconds 60\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start pipe-client test process.");

        try
        {
            using var server = await serverTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(clientProcess.HasExited);

            clientProcess.Kill();
            await clientProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            using var reader = new StreamReader(
                server, System.Text.Encoding.UTF8, false, 4096, leaveOpen: true);
            var command = await BrokerProgram.ReadBoundedLineAsync(reader, 128 * 1024)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(command);
        }
        finally
        {
            if (!clientProcess.HasExited)
            {
                clientProcess.Kill();
                await clientProcess.WaitForExitAsync();
            }

            if (serverTask.IsFaulted)
                _ = serverTask.Exception;
        }
    }

    [Fact]
    public async Task BrokerDetectsClientProcessTerminationAsPipeEof()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pipeName = "AssistantVpn_Eof_" + Guid.NewGuid().ToString("N");
        var userSid = new SecurityIdentifier(WindowsIdentity.GetCurrent().User!.Value);
        var serverTask = Task.Run(() => BrokerProgram.CreateConnectedPipe(pipeName, userSid));

        using var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        await client.ConnectAsync(5_000);
        using var server = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(
            server, System.Text.Encoding.UTF8, false, 4096, leaveOpen: true);

        client.Dispose();

        var command = await BrokerProgram.ReadBoundedLineAsync(reader, 128 * 1024)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(command);
    }
    [Fact]
    public async Task BrokerReportsEngineExitAndCancelsPendingPipeRead()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pipeName = "AssistantVpn_EngineExit_" + Guid.NewGuid().ToString("N");
        var userSid = new SecurityIdentifier(WindowsIdentity.GetCurrent().User!.Value);
        var serverTask = Task.Run(() => BrokerProgram.CreateConnectedPipe(pipeName, userSid));
        using var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        await client.ConnectAsync(5_000);
        using var server = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(
            server, System.Text.Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(
            server, System.Text.Encoding.UTF8, 4096, leaveOpen: true)
        {
            AutoFlush = true
        };
        using var clientReader = new StreamReader(
            client, System.Text.Encoding.UTF8, false, 4096, leaveOpen: true);

        var pingPath = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingPath));
        using var engineProcess = Process.Start(new ProcessStartInfo
        {
            FileName = pingPath,
            ArgumentList = { "-n", "2", "-w", "100", "127.0.0.1" },
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the VPN engine lifecycle fixture.");

        try
        {
            var brokerLoop = BrokerProgram.RunEngineCommandLoopAsync(
                reader, writer, engineProcess);

            var responseLine = await clientReader.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
            await brokerLoop.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.NotNull(responseLine);
            using var response = System.Text.Json.JsonDocument.Parse(responseLine);
            Assert.Equal("exited", response.RootElement.GetProperty("status").GetString());
            Assert.True(engineProcess.HasExited);
        }
        finally
        {
            if (!engineProcess.HasExited)
            {
                engineProcess.Kill(entireProcessTree: true);
                await engineProcess.WaitForExitAsync();
            }
        }
    }

}
