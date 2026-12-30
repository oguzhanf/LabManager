using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using LabManager.Agent.Chat;
using LabManager.Agent.Tools;
using LabManager.Core.Capabilities;
using LabManager.Core.Inventory;
using LabManager.Core.Models;

namespace LabManager.Agent.Tests;

/// <summary>Replays scripted replies and records the requests it was given.</summary>
internal sealed class FakeChatClient(params Func<ChatRequest, ChatCompletion>[] replies) : IChatClient
{
    private int _next;
    public List<ChatRequest> Requests { get; } = [];

    public async IAsyncEnumerable<ChatEvent> StreamAsync(
        ChatRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Requests.Add(request);
        var reply = replies[Math.Min(_next++, replies.Length - 1)](request);
        if (reply.Content.Length > 0) yield return new ChatEvent.Text(reply.Content);
        await Task.Yield();
        yield return new ChatEvent.Completed(reply);
    }

    public static Func<ChatRequest, ChatCompletion> Say(string text) =>
        _ => new ChatCompletion(text, [], "stop", null);

    public static Func<ChatRequest, ChatCompletion> Call(string name, string args, string id = "c1") =>
        _ => new ChatCompletion("", [new ToolCall(id, name, args)], "tool_calls", null);
}

internal sealed class ScriptedApprovals(Func<ApprovalRequest, ApprovalDecision> decide) : IApprovalHandler
{
    public List<ApprovalRequest> Requests { get; } = [];

    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(decide(request));
    }
}

/// <summary>Access levels for a test: Manage everywhere, except where it says otherwise.</summary>
internal sealed class TestAccess(params (CapabilityArea Area, AccessLevel Level)[] levels) : IAccessPolicy
{
    private readonly Dictionary<CapabilityArea, AccessLevel> _levels = levels.ToDictionary(l => l.Area, l => l.Level);

    public static TestAccess All { get; } = new();

    public event EventHandler<AccessLevelChangedEventArgs>? Changed { add { } remove { } }

    public AccessLevel GetLevel(CapabilityArea area) => _levels.GetValueOrDefault(area, AccessLevel.Manage);

    public void Set(CapabilityArea area, AccessLevel level) => _levels[area] = level;
}

/// <summary>The services a test supplies. Tools of the ones it leaves out are not registered.</summary>
internal sealed record TestServices
{
    public IVmActionService? VmActions { get; init; }
    public ILabDraftSink? LabDrafts { get; init; }
    public ICleanupService? Cleanup { get; init; }
    public IGuestRunner? GuestRunner { get; init; }
    public IGuestSshEnabler? GuestSsh { get; init; }
}

internal static class TestTools
{
    /// <summary>All built-in tools, the way the app's features add them.</summary>
    public static ToolRegistry CreateRegistry(IAgentHost host, TestServices? services = null)
    {
        var registry = new ToolRegistry();
        BuiltInTools.AddHostTools(registry, host);
        BuiltInTools.AddLabTools(registry, host);
        BuiltInTools.AddMachineTools(registry, host, services?.VmActions);
        BuiltInTools.AddNetworkTools(registry, host);
        BuiltInTools.AddHostScriptTools(registry, host);

        if (services?.LabDrafts is { } drafts) BuiltInTools.AddProposeLab(registry, drafts);
        if (services?.Cleanup is { } cleanup) BuiltInTools.AddCleanup(registry, cleanup);
        if (services?.GuestRunner is { } guest) BuiltInTools.AddGuestRun(registry, guest);
        if (services?.GuestSsh is { } ssh) BuiltInTools.AddGuestEnableSsh(registry, ssh);

        return registry;
    }
}

internal sealed class FakeHost : IAgentHost
{
    public List<(string Command, IReadOnlyDictionary<string, object?> Parameters)> Started { get; } = [];

    public string? AutomatedLabVersion => "5.61.0";

    public Task<InventorySnapshot> GetInventoryAsync(CancellationToken ct)
    {
        var lab = new Lab
        {
            Name = "DemoLab",
            DirectoryPath = @"C:\ProgramData\AutomatedLab\Labs\DemoLab",
            Machines =
            [
                new LabMachine
                {
                    Name = "DC01",
                    InstallationPassword = "SuperSecret!",
                    ProductKey = "AAAAA-BBBBB",
                    Roles = [new MachineRole { Name = "RootDC" }],
                },
                new LabMachine { Name = "SRV01" },
            ],
        };

        var vms = new[]
        {
            new HostVirtualMachine { Id = "1", Name = "DC01", State = VmState.Running },
            new HostVirtualMachine { Id = "2", Name = "SRV01", State = VmState.Off },
        };

        var host = new HyperVHostInfo { ComputerName = "HOST", LogicalProcessorCount = 16, TotalMemoryBytes = 64L << 30 };
        return Task.FromResult(new InventorySnapshot(LabInventoryBuilder.Build([lab, .. OtherLabs], vms, [], host)));
    }

    public IReadOnlyList<Lab> OtherLabs { get; init; } = [];

    public IReadOnlyList<OsEdition> GetOsEditions() =>
        [new OsEdition("Windows Server 2022 Datacenter", "10.0.20348", "ServerDatacenter", "x64", "Server", "x.iso")];

    public IReadOnlyList<JobSummary> ListJobs(int limit) =>
        [new JobSummary("job-1", "StartLab", "Completed", true, DateTimeOffset.Now)];

    public JobDetail? GetJob(string jobId, int tailLines) =>
        jobId == "job-1" ? new JobDetail(ListJobs(1)[0], ["line one", "line two"], null) : null;

    public Task<string> StartJobAsync(string command, IReadOnlyDictionary<string, object?> parameters, CancellationToken ct)
    {
        Started.Add((command, parameters));
        return Task.FromResult("job-new");
    }

    public async IAsyncEnumerable<JobEvent> FollowJobAsync(string jobId, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield return new JobEvent("progress", "working", false);
        yield return new JobEvent("result", "done", true);
    }
}

/// <summary>An HttpMessageHandler that returns canned responses in order.</summary>
internal sealed class StubHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
{
    private int _next;
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        return responses[Math.Min(_next++, responses.Length - 1)](request);
    }

    public static Func<HttpRequestMessage, HttpResponseMessage> Sse(string body) =>
        _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
        };

    public static Func<HttpRequestMessage, HttpResponseMessage> Status(HttpStatusCode code, string body = "") =>
        _ => new HttpResponseMessage(code) { Content = new StringContent(body) };

    public static Func<HttpRequestMessage, HttpResponseMessage> Json(string body) =>
        _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>A stream that hands out a few bytes per read, to prove parsing survives fragmentation.</summary>
internal sealed class TrickleStream(byte[] data, int chunk) : Stream
{
    private int _pos;
    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = Math.Min(Math.Min(count, chunk), data.Length - _pos);
        Array.Copy(data, _pos, buffer, offset, n);
        _pos += n;
        return n;
    }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _pos; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
