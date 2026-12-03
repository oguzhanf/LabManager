namespace LabManager.Automation.Tests;

/// <summary>
/// The service must drop a dead client and reconnect, rather than reusing a broken
/// pipe forever.
/// </summary>
public class WorkerConnectionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>Hands out one fake worker per connect, remembering them in order.</summary>
    private sealed class Farm
    {
        public readonly List<FakePipeServer> Servers = [];
        public int Connects;

        public async Task<WorkerClient> ConnectAsync(CancellationToken _)
        {
            Connects++;
            var server = new FakePipeServer();
            Servers.Add(server);
            return await server.ConnectClientAsync();
        }
    }

    private static async Task AnswerOneAsync(FakePipeServer server, string json)
    {
        var (id, _) = await server.ReadRequestAsync();
        await server.WriteLineAsync($$"""{"type":"result","id":"{{id}}","data":{{json}}}""");
    }

    [Fact]
    public async Task AHealthyClient_IsReusedAcrossRequests()
    {
        var farm = new Farm();
        await using var connection = new WorkerConnection(farm.ConnectAsync);

        var first = connection.SendAsync<int>("Ping");
        await AnswerOneAsync(farm.Servers[0], "1");
        await first.WaitAsync(Limit);

        var second = connection.SendAsync<int>("Ping");
        await AnswerOneAsync(farm.Servers[0], "2");

        Assert.Equal(2, await second.WaitAsync(Limit));
        Assert.Equal(1, farm.Connects);
    }

    [Fact]
    public async Task ADeadClient_IsDroppedAndReplacedOnTheNextRequest()
    {
        var farm = new Farm();
        await using var connection = new WorkerConnection(farm.ConnectAsync);

        var first = connection.SendAsync<int>("Ping");
        await AnswerOneAsync(farm.Servers[0], "1");
        await first.WaitAsync(Limit);

        farm.Servers[0].Disconnect();
        await WorkerClientFakePipeTests.WaitUntilAsync(() => !connection.IsConnected);

        var second = connection.SendAsync<int>("Ping");
        await WorkerClientFakePipeTests.WaitUntilAsync(() => farm.Servers.Count == 2);
        await AnswerOneAsync(farm.Servers[1], "7");

        Assert.Equal(7, await second.WaitAsync(Limit));
        Assert.Equal(2, farm.Connects);
    }

    [Fact]
    public async Task AConnectionLostMidRequest_IsRetriedOnceOnAFreshClient()
    {
        var farm = new Farm();
        await using var connection = new WorkerConnection(farm.ConnectAsync);

        var send = connection.SendAsync<int>("Ping");

        // The first worker takes the request and dies without answering.
        await WorkerClientFakePipeTests.WaitUntilAsync(() => farm.Servers.Count == 1);
        await farm.Servers[0].ReadRequestAsync();
        farm.Servers[0].Disconnect();

        await WorkerClientFakePipeTests.WaitUntilAsync(() => farm.Servers.Count == 2);
        await AnswerOneAsync(farm.Servers[1], "42");

        Assert.Equal(42, await send.WaitAsync(Limit));
    }

    [Fact]
    public async Task ResetDropsTheClient_SoTheNextRequestReconnects()
    {
        var farm = new Farm();
        await using var connection = new WorkerConnection(farm.ConnectAsync);

        var first = connection.SendAsync<int>("Ping");
        await AnswerOneAsync(farm.Servers[0], "1");
        await first.WaitAsync(Limit);

        await connection.ResetAsync();
        Assert.False(connection.IsConnected);

        var second = connection.SendAsync<int>("Ping");
        await WorkerClientFakePipeTests.WaitUntilAsync(() => farm.Servers.Count == 2);
        await AnswerOneAsync(farm.Servers[1], "3");

        Assert.Equal(3, await second.WaitAsync(Limit));
    }
}
