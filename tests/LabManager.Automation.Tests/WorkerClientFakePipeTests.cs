using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using LabManager.Automation.Protocol;

namespace LabManager.Automation.Tests;

/// <summary>
/// WorkerClient framing and failure handling against a fake pipe server. No
/// PowerShell, no AutomatedLab: nothing here touches the host.
/// </summary>
public class WorkerClientFakePipeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>It has found out the name of the pipe and was faster than the worker.</summary>
    [ElevatedFact]
    public async Task AProgramWithoutAdministratorRights_CannotAnswerInPlaceOfTheWorker()
    {
        // This is the owner that Windows gives to the pipe of such a program. That of the worker belongs to the administrators.
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));

        var name = $"LabManager.Test.{Guid.NewGuid():N}";
        await using var server = NamedPipeServerStreamAcl.Create(
            name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);

        var error = await Assert.ThrowsAsync<WorkerConnectionException>(() => WorkerClient.ConnectAsync(name, Limit));
        Assert.Contains("Another program", error.Message);
    }

    /// <summary>Windows PowerShell makes the pipe here as worker.ps1 does. The other tests have one of .NET.</summary>
    [Fact]
    public async Task ThePipeOfTheWorker_IsAccepted()
    {
        var name = $"LabManager.Test.{Guid.NewGuid():N}";
        var start = new System.Diagnostics.ProcessStartInfo(WorkerHost.WindowsPowerShellPath) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in (string[])["-NoProfile", "-NonInteractive", "-Command",
            $"$pipe = New-Object System.IO.Pipes.NamedPipeServerStream('{name}', 'InOut', 1, 'Byte', 'Asynchronous'); $pipe.WaitForConnection(); Start-Sleep 30"])
            start.ArgumentList.Add(argument);

        using var worker = System.Diagnostics.Process.Start(start)!;
        try
        {
            await using var client = await WorkerClient.ConnectAsync(name, TimeSpan.FromSeconds(30));
            Assert.True(client.IsConnected);
        }
        finally
        {
            worker.Kill();
        }
    }

    /// <summary>The worker outlives the app, so it has to notice itself that there is no app any more.</summary>
    [Fact]
    public async Task TheWorker_WaitsForTheApp_UntilTheAppIsUninstalled()
    {
        using var worker = new WorkerFunctions();
        var answers = await worker.RunAsync(AppContext.BaseDirectory, $$"""
            $name = 'LabManager.Test.{{Guid.NewGuid():N}}'
            function New-TestPipe { New-Object System.IO.Pipes.NamedPipeServerStream($name, 'InOut', 1, 'Byte', 'Asynchronous') }

            $pipe = New-TestPipe
            $app = New-Object System.IO.Pipes.NamedPipeClientStream('.', $name, 'InOut')
            $app.Connect(5000)
            "the app connects: $(Wait-ForApp -Pipe $pipe -ScriptPath 'C:\Elsewhere\worker.ps1' -Seconds 1)"
            $app.Dispose(); $pipe.Dispose()

            $pipe = New-TestPipe
            "its script is gone: $(Wait-ForApp -Pipe $pipe -ScriptPath 'C:\Elsewhere\worker.ps1' -Seconds 1)"
            $pipe.Dispose()
            """);

        Assert.Equal(["the app connects: True", "its script is gone: False"], answers);
    }

    [Fact]
    public async Task ARequestThatIsStillBeingSent_FindsTheConnectionLost_WhenTheClientIsClosed()
    {
        await using var server = new FakePipeServer();
        var client = await server.ConnectClientAsync();

        // Nobody reads it, so it does not get through.
        var send = client.SendAsync("Ping", new Dictionary<string, object?> { ["text"] = new string('x', 1_000_000) });
        await client.DisposeAsync().AsTask().WaitAsync(Limit);

        await Assert.ThrowsAsync<WorkerConnectionException>(() => send.WaitAsync(Limit));
    }

    [Fact]
    public async Task ARecordSplitAcrossTwoWrites_IsReassembled()
    {
        await using var server = new FakePipeServer();
        await using var client = await server.ConnectClientAsync();

        var send = client.SendAsync("Ping");
        var (id, command) = await server.ReadRequestAsync();
        Assert.Equal("Ping", command);

        await server.WriteRawAsync($$"""{"type":"res""");
        await Task.Delay(50);
        await server.WriteRawAsync($$$"""ult","id":"{{{id}}}","data":{"x":1}}""" + "\n");

        var record = await send.WaitAsync(Limit);

        Assert.Equal(WorkerRecordType.Result, record.Type);
        Assert.Equal(1, record.Data!.Value.GetProperty("x").GetInt32());
    }

    [Fact]
    public async Task SeveralRecordsInOneWrite_AreAllDelivered()
    {
        await using var server = new FakePipeServer();
        await using var client = await server.ConnectClientAsync();

        var send = client.SendAsync("Ping");
        var (id, _) = await server.ReadRequestAsync();

        await server.WriteRawAsync(
            $$"""{"type":"log","id":"{{id}}","message":"one"}""" + "\n" +
            $$"""{"type":"log","id":"{{id}}","message":"two"}""" + "\n" +
            $$"""{"type":"result","id":"{{id}}","data":null}""" + "\n");

        await send.WaitAsync(Limit);

        var seen = new List<string>();
        while (seen.Count < 3)
        {
            var record = await client.Records.ReadAsync().AsTask().WaitAsync(Limit);
            seen.Add(record.Type == WorkerRecordType.Log ? record.Message : record.Type.ToString());
        }

        Assert.Equal(["one", "two", "Result"], seen);
    }

    [Fact]
    public async Task JunkLinesBetweenRecords_AreSkipped()
    {
        await using var server = new FakePipeServer();
        await using var client = await server.ConnectClientAsync();

        var send = client.SendAsync("Ping");
        var (id, _) = await server.ReadRequestAsync();

        await server.WriteLineAsync("WARNING: something that is not JSON");
        await server.WriteLineAsync("");
        await server.WriteLineAsync("[1,2,3]");
        await server.WriteLineAsync($$$"""{"type":"result","id":"{{{id}}}","data":{"ok":true}}""");

        var record = await send.WaitAsync(Limit);

        Assert.Equal(WorkerRecordType.Result, record.Type);
    }

    [Fact]
    public async Task ARecordForAnotherRequest_DoesNotCompleteThisOne()
    {
        await using var server = new FakePipeServer();
        await using var client = await server.ConnectClientAsync();

        var send = client.SendAsync("Ping");
        var (id, _) = await server.ReadRequestAsync();

        await server.WriteLineAsync("""{"type":"result","id":"someone-else","data":1}""");
        await Task.Delay(100);
        Assert.False(send.IsCompleted);

        await server.WriteLineAsync($$"""{"type":"result","id":"{{id}}","data":2}""");
        var record = await send.WaitAsync(Limit);

        Assert.Equal(2, record.Data!.Value.GetInt32());
    }

    [Fact]
    public async Task AnErrorRecord_ThrowsWithTheWorkersMessageAndDetails()
    {
        await using var server = new FakePipeServer();
        await using var client = await server.ConnectClientAsync();

        var send = client.SendAsync<object>("StartLab");
        var (id, _) = await server.ReadRequestAsync();

        await server.WriteLineAsync(
            $$"""{"type":"error","id":"{{id}}","message":"no such lab","details":"stack"}""");

        var ex = await Assert.ThrowsAsync<WorkerCommandException>(() => send.WaitAsync(Limit));

        Assert.Contains("no such lab", ex.Message);
        Assert.Equal("stack", ex.Details);
    }

    [Fact]
    public async Task WorkerDisconnectingMidRequest_FailsThePendingRequestInsteadOfHanging()
    {
        await using var server = new FakePipeServer();
        await using var client = await server.ConnectClientAsync();

        var send = client.SendAsync("Ping");
        await server.ReadRequestAsync();

        server.Disconnect();

        await Assert.ThrowsAsync<WorkerConnectionException>(() => send.WaitAsync(Limit));
    }

    [Fact]
    public async Task AfterTheWorkerIsGone_TheClientReportsDisconnectedAndFailsFast()
    {
        await using var server = new FakePipeServer();
        await using var client = await server.ConnectClientAsync();
        Assert.True(client.IsConnected);

        server.Disconnect();

        await WaitUntilAsync(() => !client.IsConnected);

        // A request on a dead client must fail at once, not wait for a reply that
        // can never come.
        await Assert.ThrowsAsync<WorkerConnectionException>(() => client.SendAsync("Ping").WaitAsync(Limit));
    }

    [Fact]
    public async Task CancellingARequest_ThrowsOperationCanceled()
    {
        await using var server = new FakePipeServer();
        await using var client = await server.ConnectClientAsync();

        using var cts = new CancellationTokenSource();
        var send = client.SendAsync("Ping", cancellationToken: cts.Token);
        await server.ReadRequestAsync();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(Limit));
    }

    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was never met.");
            await Task.Delay(20);
        }
    }
}
