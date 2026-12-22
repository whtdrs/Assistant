extern alias VpnBrokerAssembly;
using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Principal;
using BrokerProgram = VpnBrokerAssembly::VpnBroker.Program;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBrokerPipeLifecycleTests
{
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
}
