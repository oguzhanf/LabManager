using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LabManager.Agent.Chat;
using LabManager.Agent.Strata;
using LabManager.Agent.Tools;

namespace LabManager.Agent.Tests;

public class SseParserTests
{
    private static async Task<List<string>> Read(string text)
    {
        var list = new List<string>();
        await foreach (var d in SseParser.ReadDataAsync(new StringReader(text))) list.Add(d);
        return list;
    }

    [Fact]
    public async Task Yields_data_of_each_event_and_stops_at_done()
    {
        var result = await Read("data: {\"a\":1}\n\ndata: {\"a\":2}\n\ndata: [DONE]\n\ndata: {\"a\":3}\n\n");
        Assert.Equal(["{\"a\":1}", "{\"a\":2}"], result);
    }

    [Fact]
    public async Task Ignores_comments_and_other_fields_and_joins_multiline_data()
    {
        var result = await Read(": keepalive\nevent: message\nid: 7\ndata: one\ndata: two\n\n");
        Assert.Equal(["one\ntwo"], result);
    }

    [Fact]
    public async Task Delivers_final_event_without_trailing_blank_line()
    {
        Assert.Equal(["{\"x\":true}"], await Read("data: {\"x\":true}"));
    }

    [Fact]
    public async Task Handles_crlf_and_data_without_space()
    {
        Assert.Equal(["abc"], await Read("data:abc\r\n\r\n"));
    }

    [Fact]
    public async Task Survives_a_stream_that_delivers_three_bytes_at_a_time()
    {
        var text = "data: {\"k\":\"välue\"}\n\ndata: second\n\ndata: [DONE]\n\n";
        using var reader = new StreamReader(new TrickleStream(Encoding.UTF8.GetBytes(text), 3), Encoding.UTF8);
        var list = new List<string>();
        await foreach (var d in SseParser.ReadDataAsync(reader)) list.Add(d);
        Assert.Equal(["{\"k\":\"välue\"}", "second"], list);
    }
}

public class ChatStreamAccumulatorTests
{
    [Fact]
    public void Reassembles_tool_call_arguments_streamed_in_fragments()
    {
        var acc = new ChatStreamAccumulator();
        acc.Apply("""{"choices":[{"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call_a","type":"function","function":{"name":"lab_action","arguments":""}}]}}]}""");
        acc.Apply("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"labName\":"}}]}}]}""");
        acc.Apply("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"Demo\",\"action\""}}]}}]}""");
        acc.Apply("""{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":":\"start\"}"}}]}}]}""");
        acc.Apply("""{"choices":[{"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}""");

        var done = acc.Complete();
        var call = Assert.Single(done.ToolCalls);
        Assert.Equal("call_a", call.Id);
        Assert.Equal("lab_action", call.Name);
        Assert.Equal("{\"labName\":\"Demo\",\"action\":\"start\"}", call.Arguments);
        Assert.Equal("tool_calls", done.FinishReason);
        Assert.Equal(new TokenUsage(10, 5), done.Usage);
        Assert.True(ToolArgs.Parse(call.Arguments).GetString("labName") == "Demo");
    }

    [Fact]
    public void Keeps_parallel_calls_apart_by_index()
    {
        var acc = new ChatStreamAccumulator();
        acc.Apply("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"a","function":{"name":"list_labs","arguments":"{}"}},{"index":1,"id":"b","function":{"name":"list_switches","arguments":""}}]}}]}""");
        acc.Apply("""{"choices":[{"delta":{"tool_calls":[{"index":1,"function":{"arguments":"{}"}}]}}]}""");

        var calls = acc.Complete().ToolCalls;
        Assert.Equal(["list_labs", "list_switches"], calls.Select(c => c.Name));
        Assert.All(calls, c => Assert.Equal("{}", c.Arguments));
    }

    [Fact]
    public void Handles_calls_without_index_by_id()
    {
        var acc = new ChatStreamAccumulator();
        acc.Apply("""{"choices":[{"delta":{"tool_calls":[{"id":"a","function":{"name":"get_lab","arguments":"{\"name\":"}}]}}]}""");
        acc.Apply("""{"choices":[{"delta":{"tool_calls":[{"id":"a","function":{"arguments":"\"X\"}"}}]}}]}""");
        acc.Apply("""{"choices":[{"delta":{"tool_calls":[{"id":"b","function":{"name":"list_labs","arguments":"{}"}}]}}]}""");

        var calls = acc.Complete().ToolCalls;
        Assert.Equal(2, calls.Count);
        Assert.Equal("{\"name\":\"X\"}", calls[0].Arguments);
    }

    [Fact]
    public void Collects_text_and_reasoning_separately_and_defaults_empty_arguments()
    {
        var acc = new ChatStreamAccumulator();
        var (text, reasoning) = acc.Apply("""{"choices":[{"delta":{"reasoning_content":"hmm"}}]}""");
        Assert.Null(text);
        Assert.Equal("hmm", reasoning);
        acc.Apply("""{"choices":[{"delta":{"content":"Hel"}}]}""");
        acc.Apply("""{"choices":[{"delta":{"content":"lo","tool_calls":[{"index":0,"id":"z","function":{"name":"list_jobs"}}]}}]}""");

        var done = acc.Complete();
        Assert.Equal("Hello", done.Content);
        Assert.Equal("{}", Assert.Single(done.ToolCalls).Arguments);
    }

    [Fact]
    public void Ignores_malformed_chunks_and_throws_on_server_error()
    {
        var acc = new ChatStreamAccumulator();
        Assert.Equal((null, null), acc.Apply("not json"));
        Assert.Throws<ChatClientException>(() => acc.Apply("""{"error":{"message":"boom"}}"""));
    }
}

public class StrataSetupTests
{
    private const string Sample = """
        {"base_url":"http://192.168.1.10:8080/v1/","api_key":"sk-test","model":"m1","context_window":262144,
         "max_parallel_requests":1,"model_status":{"reachable":true,"loaded":false},
         "capabilities":{"streaming":true,"tools":true}}
        """;

    [Fact]
    public void Parses_the_setup_document()
    {
        var s = StrataSetup.Parse(Sample);
        Assert.Equal("http://192.168.1.10:8080/v1", s.BaseUrl);
        Assert.Equal("sk-test", s.ApiKey);
        Assert.Equal("m1", s.Model);
        Assert.Equal(262144, s.ContextWindow);
        Assert.True(s.Reachable);
        Assert.False(s.Loaded);
        Assert.True(s.SupportsStreaming && s.SupportsTools);
    }

    [Fact]
    public void Falls_back_to_the_authentication_block_for_the_key()
    {
        var s = StrataSetup.Parse("""{"base_url":"http://h/v1","model":"m","authentication":{"value":"Bearer sk-x"}}""");
        Assert.Equal("sk-x", s.ApiKey);
    }

    [Theory]
    [InlineData("""{"model":"m"}""")]
    [InlineData("""{"base_url":"http://h/v1"}""")]
    [InlineData("[]")]
    [InlineData("nope")]
    public void Rejects_incomplete_documents(string json) =>
        Assert.Throws<FormatException>(() => StrataSetup.Parse(json));

    [Fact]
    public void Overrides_win_over_setup_values()
    {
        var setup = StrataSetup.Parse(Sample);
        var c = StrataConnectionProvider.Resolve(
            new AssistantSettings { OverrideBaseUrl = "http://other/v1/", OverrideModel = "m2" }, "sk-own", setup);
        Assert.Equal("http://other/v1", c.BaseUrl);
        Assert.Equal("m2", c.Model);
        Assert.Equal("sk-own", c.ApiKey);

        var plain = StrataConnectionProvider.Resolve(new AssistantSettings(), null, setup);
        Assert.Equal("sk-test", plain.ApiKey);
        Assert.False(plain.Loaded);
    }

    [Fact]
    public async Task Provider_fetches_setup_once_and_refetches_on_refresh()
    {
        var handler = new StubHandler(StubHandler.Json(Sample));
        var provider = new StrataConnectionProvider(
            new StrataSetupClient(new HttpClient(handler)), () => new AssistantSettings { SetupUrl = "http://192.168.1.10:8081/setup" }, () => null);

        await provider.GetAsync();
        await provider.GetAsync();
        Assert.Single(handler.Requests);

        await provider.GetAsync(refresh: true);
        Assert.Equal(2, handler.Requests.Count);
    }
}

public class ChatClientTests
{
    private const string Setup = """{"base_url":"http://192.168.1.10:8080/v1","api_key":"sk-test","model":"m1"}""";

    private static ChatClient Make(StubHandler handler, int retries = 3)
    {
        var http = new HttpClient(handler);
        var provider = new StrataConnectionProvider(
            new StrataSetupClient(http), () => new AssistantSettings { SetupUrl = "http://192.168.1.10:8081/setup" }, () => null);
        return new ChatClient(http, provider) { MaxLoadRetries = retries, LoadRetryDelay = TimeSpan.Zero };
    }

    private static ChatRequest Request(bool thinking = false) => new()
    {
        Messages = [ChatMessage.User("hi")],
        EnableThinking = thinking,
    };

    private static async Task<List<ChatEvent>> Collect(ChatClient client, ChatRequest request)
    {
        var events = new List<ChatEvent>();
        await foreach (var e in client.StreamAsync(request)) events.Add(e);
        return events;
    }

    private const string Stream =
        "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}\n\n" +
        "data: {\"choices\":[{\"delta\":{\"content\":\" there\"},\"finish_reason\":\"stop\"}]}\n\n" +
        "data: [DONE]\n\n";

    [Fact]
    public async Task Streams_text_and_sends_bearer_key_and_thinking_flag()
    {
        var handler = new StubHandler(StubHandler.Json(Setup), StubHandler.Sse(Stream));
        var events = await Collect(Make(handler), Request(thinking: false));

        Assert.Equal(["Hi", " there"], events.OfType<ChatEvent.Text>().Select(t => t.Delta));
        Assert.Equal("Hi there", events.OfType<ChatEvent.Completed>().Single().Completion.Content);

        var chatRequest = handler.Requests[1];
        Assert.Equal("http://192.168.1.10:8080/v1/chat/completions", chatRequest.RequestUri!.ToString());
        Assert.Equal("Bearer", chatRequest.Headers.Authorization!.Scheme);
        Assert.Equal("sk-test", chatRequest.Headers.Authorization.Parameter);

        var body = JsonNode.Parse(handler.Bodies[1])!;
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.False(body["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal("m1", body["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task Retries_while_the_model_is_loading()
    {
        var handler = new StubHandler(
            StubHandler.Json(Setup),
            StubHandler.Status(HttpStatusCode.ServiceUnavailable, "model loading"),
            StubHandler.Status(HttpStatusCode.ServiceUnavailable, "model loading"),
            StubHandler.Sse(Stream));

        var events = await Collect(Make(handler), Request());

        Assert.Equal(2, events.OfType<ChatEvent.Status>().Count());
        Assert.Equal("Hi there", events.OfType<ChatEvent.Completed>().Single().Completion.Content);
    }

    [Fact]
    public async Task Gives_up_after_the_retry_limit()
    {
        var handler = new StubHandler(StubHandler.Json(Setup), StubHandler.Status(HttpStatusCode.ServiceUnavailable, "loading"));
        var ex = await Assert.ThrowsAsync<ChatClientException>(() => Collect(Make(handler, retries: 2), Request()));
        Assert.Equal(503, ex.StatusCode);
    }

    [Fact]
    public async Task Refreshes_setup_once_after_401()
    {
        var handler = new StubHandler(
            StubHandler.Json(Setup),
            StubHandler.Status(HttpStatusCode.Unauthorized, "bad key"),
            StubHandler.Json("""{"base_url":"http://192.168.1.10:8080/v1","api_key":"sk-new","model":"m1"}"""),
            StubHandler.Sse(Stream));

        await Collect(Make(handler), Request());

        Assert.Equal("sk-new", handler.Requests[3].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Cancellation_stops_the_stream()
    {
        var handler = new StubHandler(StubHandler.Json(Setup), StubHandler.Sse(Stream));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in Make(handler).StreamAsync(Request(), cts.Token)) { }
        });
    }

    [Fact]
    public void Body_carries_tool_specs_and_assistant_tool_calls()
    {
        var tool = new AgentTool("get_lab", "d", ToolRisk.ReadOnly, [ToolParam.Str("name", "n")],
            (_, _, _) => Task.FromResult(ToolResult.Ok(new { })));
        var request = new ChatRequest
        {
            Messages =
            [
                ChatMessage.User("x"),
                new ChatMessage { Role = ChatRoles.Assistant, ToolCalls = [new ToolCall("c1", "get_lab", "{\"name\":\"A\"}")] },
                ChatMessage.ToolResult("c1", "{}"),
            ],
            Tools = [new ToolSpec(tool.Name, tool.Description, tool.BuildSchema())],
        };

        var body = ChatClient.BuildBody(new StrataConnection { BaseUrl = "u", ApiKey = "k", Model = "m" }, request);

        Assert.Equal("auto", body["tool_choice"]!.GetValue<string>());
        Assert.Equal("get_lab", body["tools"]![0]!["function"]!["name"]!.GetValue<string>());
        var assistant = body["messages"]![1]!;
        Assert.Equal("function", assistant["tool_calls"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("{\"name\":\"A\"}", assistant["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
        Assert.Equal("c1", body["messages"]![2]!["tool_call_id"]!.GetValue<string>());
    }
}

public class StrataEndpointTests
{
    private const string Setup = """{"base_url":"http://10.0.0.1:8080/v1","api_key":"sk-setup","model":"m1"}""";

    private static StrataConnectionProvider Provider(StubHandler handler, AssistantSettings s, string? key = null,
        Func<EndpointPin?>? load = null, Action<EndpointPin>? save = null) =>
        new(new StrataSetupClient(new HttpClient(handler)), () => s, () => key, load, save);

    private static AssistantSettings At(string setupUrl) => new() { SetupUrl = setupUrl };

    [Theory]
    [InlineData("http://192.168.1.10:8080/v1", true)]
    [InlineData("http://10.1.2.3/v1", true)]
    [InlineData("http://172.16.0.1/v1", true)]
    [InlineData("http://172.31.255.254/v1", true)]
    [InlineData("http://169.254.10.10/v1", true)]
    [InlineData("http://127.0.0.1:8080/v1", true)]
    [InlineData("http://localhost:8080/v1", true)]
    [InlineData("http://[::1]:8080/v1", true)]
    [InlineData("http://[fd12:3456::1]/v1", true)]
    [InlineData("http://[fe80::1]/v1", true)]
    [InlineData("http://172.32.0.1/v1", false)]
    [InlineData("http://172.15.0.1/v1", false)]
    [InlineData("http://8.8.8.8/v1", false)]
    [InlineData("http://example.com/v1", false)]
    [InlineData("http://llm.lan/v1", false)]
    [InlineData("http://[2001:db8::1]/v1", false)]
    public void Plain_http_is_allowed_only_for_private_addresses(string url, bool allowed)
    {
        if (allowed) EndpointPolicy.Require(url, "url");
        else Assert.Throws<StrataEndpointException>(() => EndpointPolicy.Require(url, "url"));
    }

    [Theory]
    [InlineData("https://example.com/v1")]
    [InlineData("https://8.8.8.8:8443/v1")]
    public void Https_is_allowed_anywhere(string url) => EndpointPolicy.Require(url, "url");

    [Theory]
    [InlineData("ftp://10.0.0.1/x")]
    [InlineData("not a url")]
    [InlineData("")]
    public void Other_schemes_and_garbage_are_refused(string url) =>
        Assert.Throws<StrataEndpointException>(() => EndpointPolicy.Require(url, "url"));

    [Fact]
    public void Override_key_is_sent_only_to_the_override_base_url()
    {
        var setup = StrataSetup.Parse(Setup);

        var withUrl = StrataConnectionProvider.Resolve(
            new AssistantSettings { SetupUrl = "http://10.0.0.1:8081/setup", OverrideBaseUrl = "http://10.0.0.9/v1" }, "sk-own", setup);
        Assert.Equal("sk-own", withUrl.ApiKey);

        var withoutUrl = StrataConnectionProvider.Resolve(
            new AssistantSettings { SetupUrl = "http://10.0.0.1:8081/setup" }, "sk-own", setup);
        Assert.Equal("sk-setup", withoutUrl.ApiKey);
        Assert.Equal("http://10.0.0.1:8080/v1", withoutUrl.BaseUrl);
    }

    [Fact]
    public void Setup_key_is_never_sent_to_an_override_base_url()
    {
        var setup = StrataSetup.Parse(Setup);
        var c = StrataConnectionProvider.Resolve(
            new AssistantSettings { SetupUrl = "http://10.0.0.1:8081/setup", OverrideBaseUrl = "http://10.0.0.9/v1" }, null, setup);
        Assert.Equal("", c.ApiKey);
    }

    [Fact]
    public async Task Setup_base_url_on_another_host_is_refused()
    {
        var other = """{"base_url":"http://10.0.0.99:8080/v1","api_key":"sk-setup","model":"m1"}""";
        var provider = Provider(new StubHandler(StubHandler.Json(other)), At("http://10.0.0.1:8081/setup"));
        var ex = await Assert.ThrowsAsync<StrataEndpointException>(() => provider.GetAsync());
        Assert.Contains("different host", ex.Message);
    }

    [Fact]
    public async Task Plain_http_setup_url_on_a_public_address_is_refused_before_any_request()
    {
        var handler = new StubHandler(StubHandler.Json(Setup));
        var provider = Provider(handler, At("http://example.com/setup"));
        await Assert.ThrowsAsync<StrataEndpointException>(() => provider.GetAsync());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task First_connect_pins_both_origins_and_a_later_change_is_refused_until_confirmed()
    {
        EndpointPin? stored = null;
        var s = At("http://10.0.0.1:8081/setup");
        var moved = """{"base_url":"http://10.0.0.1:9999/v1","api_key":"k2","model":"m1"}""";
        var handler = new StubHandler(StubHandler.Json(Setup), StubHandler.Json(moved), StubHandler.Json(moved));
        var provider = Provider(handler, s, load: () => stored, save: p => stored = p);

        await provider.GetAsync();
        Assert.Equal(new EndpointPin("http://10.0.0.1:8081", "http://10.0.0.1:8080"), stored);

        var ex = await Assert.ThrowsAsync<StrataEndpointException>(() => provider.GetAsync(refresh: true));
        Assert.Contains("changed from http://10.0.0.1:8080", ex.Message);
        Assert.Contains("to http://10.0.0.1:9999", ex.Message);
        Assert.NotNull(provider.PendingChange);
        Assert.Equal("http://10.0.0.1:8080", stored!.BaseOrigin);

        var pending = provider.PendingChange!.Value;
        // The pending change moved on after the user was shown a different one: nothing is pinned.
        Assert.False(provider.ConfirmPendingChange(pending.From, new EndpointPin("http://10.0.0.1:8081", "http://10.0.0.1:1111")));
        Assert.Equal("http://10.0.0.1:8080", stored.BaseOrigin);

        Assert.True(provider.ConfirmPendingChange(pending.From, pending.To));
        var c = await provider.GetAsync(refresh: true);
        Assert.Equal("http://10.0.0.1:9999/v1", c.BaseUrl);
        Assert.Equal("http://10.0.0.1:9999", stored.BaseOrigin);
    }

    [Fact]
    public async Task Full_override_makes_no_setup_request_and_uses_only_the_override_key()
    {
        var handler = new StubHandler();
        var s = new AssistantSettings { OverrideBaseUrl = "http://10.0.0.9/v1", OverrideModel = "m" };
        var c = await Provider(handler, s, "sk-own").GetAsync();
        Assert.Empty(handler.Requests);
        Assert.Equal("sk-own", c.ApiKey);
    }
}
