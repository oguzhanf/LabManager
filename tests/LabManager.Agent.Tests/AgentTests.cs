using System.Text.Json;
using System.Text.Json.Nodes;
using LabManager.Agent.Chat;
using LabManager.Agent.Loop;
using LabManager.Agent.Storage;
using LabManager.Agent.Strata;
using LabManager.Agent.Tools;
using LabManager.Core.Capabilities;
using LabManager.Core.Models;
using LabManager.Core.Storage;
using static LabManager.Agent.Tests.FakeChatClient;

namespace LabManager.Agent.Tests;

public class ToolRegistryTests
{
    [Fact]
    public void Generates_flat_schema_with_required_and_enum()
    {
        var tool = new AgentTool("t", "d", ToolRisk.ReadOnly,
            [
                ToolParam.Str("name", "the name"),
                ToolParam.Str("action", "what", values: ["a", "b"]),
                ToolParam.Int("limit", "how many"),
                ToolParam.Bool("flag", "on or off"),
            ],
            (_, _, _) => Task.FromResult(ToolResult.Ok(1)));

        var schema = tool.BuildSchema();

        Assert.Equal("object", schema["type"]!.GetValue<string>());
        Assert.Equal(["name", "action"], schema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("integer", schema["properties"]!["limit"]!["type"]!.GetValue<string>());
        Assert.Equal("boolean", schema["properties"]!["flag"]!["type"]!.GetValue<string>());
        Assert.Equal(["a", "b"], schema["properties"]!["action"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.All(schema["properties"]!.AsObject().Select(kv => kv.Value!),
            p => Assert.IsNotType<JsonObject>(p["properties"]));
    }

    [Fact]
    public void Omits_required_when_all_optional()
    {
        var tool = new AgentTool("t", "d", ToolRisk.ReadOnly, [ToolParam.Str("f", "x", required: false)],
            (_, _, _) => Task.FromResult(ToolResult.Ok(1)));
        Assert.Null(tool.BuildSchema()["required"]);
    }

    [Fact]
    public void Validates_required_and_enum_arguments()
    {
        var tool = new AgentTool("t", "d", ToolRisk.ReadOnly,
            [ToolParam.Str("name", "n"), ToolParam.Str("action", "a", values: ["start", "stop"])],
            (_, _, _) => Task.FromResult(ToolResult.Ok(1)));

        Assert.Null(tool.Validate(ToolArgs.Parse("""{"name":"x","action":"START"}""")));
        Assert.Contains("name", tool.Validate(ToolArgs.Parse("""{"action":"start"}"""))!);
        Assert.Contains("one of", tool.Validate(ToolArgs.Parse("""{"name":"x","action":"explode"}"""))!);
        Assert.Contains("empty", tool.Validate(ToolArgs.Parse("""{"name":"  ","action":"stop"}"""))!);
    }

    [Fact]
    public void Rejects_unsafe_registrations()
    {
        var registry = new ToolRegistry();
        Task<ToolResult> H(ToolArgs a, ToolContext c, CancellationToken ct) => Task.FromResult(ToolResult.Ok(1));

        Assert.Throws<ArgumentException>(() => registry.Register(new AgentTool("m", "d", ToolRisk.Mutating, [], H)));
        Assert.Throws<ArgumentException>(() => registry.Register(
            new AgentTool("x", "d", ToolRisk.Destructive, [], H) { Area = CapabilityArea.Labs, Describe = _ => new ApprovalContent() }));
        Assert.Contains("area", Assert.Throws<ArgumentException>(() => registry.Register(
            new AgentTool("n", "d", ToolRisk.Mutating, [], H) { Describe = _ => new ApprovalContent() })).Message);

        registry.Register(new AgentTool("ok", "d", ToolRisk.ReadOnly, [], H));
        Assert.Throws<ArgumentException>(() => registry.Register(new AgentTool("ok", "d", ToolRisk.ReadOnly, [], H)));
    }

    [Fact]
    public void Built_in_registry_has_expected_tools_and_risks()
    {
        var registry = TestTools.CreateRegistry(new FakeHost());
        var risks = registry.Tools.ToDictionary(t => t.Name, t => t.Risk);

        foreach (var name in new[]
        {
            "get_host_summary", "list_labs", "get_lab", "list_machines", "get_machine", "list_switches",
            "list_os_editions", "list_roles", "list_jobs", "get_job",
        })
            Assert.Equal(ToolRisk.ReadOnly, risks[name]);

        Assert.Equal(ToolRisk.Mutating, risks["lab_action"]);
        Assert.Equal(ToolRisk.Mutating, risks["install_lab"]);
        Assert.Equal(ToolRisk.Mutating, risks["run_powershell"]);
        Assert.Equal(ToolRisk.Destructive, risks["remove_lab"]);

        // Slots bound by other workstreams stay absent until their service is supplied.
        Assert.DoesNotContain("vm_action", risks.Keys);
        Assert.DoesNotContain("guest_run", risks.Keys);
        Assert.DoesNotContain("cleanup_apply", risks.Keys);
        Assert.DoesNotContain("propose_lab", risks.Keys);
    }

    [Fact]
    public void Every_schema_is_small_and_flat()
    {
        var registry = TestTools.CreateRegistry(new FakeHost(), new TestServices
        {
            VmActions = new StubVm(), LabDrafts = new StubDraft(), Cleanup = new StubCleanup(), GuestRunner = new StubGuest(),
        });

        Assert.Contains(registry.Tools, t => t.Name == "cleanup_apply" && t.Risk == ToolRisk.Destructive);
        Assert.Contains(registry.Tools, t => t.Name == "guest_run" && t.Risk == ToolRisk.Mutating);
        Assert.All(registry.ToSpecs(TestAccess.All), s =>
        {
            Assert.True(s.Description.Length < 160, s.Name);
            Assert.True(s.ParametersSchema["properties"]!.AsObject().Count <= 5, s.Name);
        });
    }

    private sealed class StubVm : IVmActionService
    {
        public IReadOnlyList<string> SupportedActions => ["start", "stop"];
        public Task<string> InvokeAsync(string vmName, string action, CancellationToken ct) => Task.FromResult("ok");
        public Task<string> GetDetailsAsync(string vmName, CancellationToken ct) => Task.FromResult("{}");
    }

    private sealed class StubDraft : ILabDraftSink
    {
        public Task<string> OpenDraftAsync(string draftJson, CancellationToken ct) => Task.FromResult("opened");
    }

    private sealed class StubCleanup : ICleanupService
    {
        public Task<string> PlanAsync(CancellationToken ct) => Task.FromResult("{\"findings\":[]}");
        public string? Validate(IReadOnlyList<string> findingIds) =>
            findingIds.All(id => id is "a" or "b") ? null : "Not in the latest plan.";
        public string DescribeApply(IReadOnlyList<string> findingIds) => "* delete folder C:\\Labs\\old";
        public Task<string> ApplyAsync(IReadOnlyList<string> findingIds, CancellationToken ct) => Task.FromResult("done");
    }

    private sealed class StubSsh : IGuestSshEnabler
    {
        public Task<string> EnableAsync(IReadOnlyList<string> vmNames, CancellationToken ct) => Task.FromResult("ok");
    }

    [Fact]
    public async Task Bound_slots_register_with_the_right_risk()
    {
        var registry = TestTools.CreateRegistry(new FakeHost(), new TestServices
        {
            VmActions = new StubVm(), Cleanup = new StubCleanup(), GuestRunner = new StubGuest(), GuestSsh = new StubSsh(),
        });

        Assert.Equal(ToolRisk.Mutating, registry.Find("vm_action")!.Risk);
        Assert.Equal(ToolRisk.ReadOnly, registry.Find("get_vm_details")!.Risk);
        Assert.Equal(ToolRisk.Mutating, registry.Find("guest_enable_ssh")!.Risk);
        Assert.Equal(ToolRisk.ReadOnly, registry.Find("cleanup_plan")!.Risk);

        var apply = registry.Find("cleanup_apply")!;
        Assert.Equal(ToolRisk.Destructive, apply.Risk);

        var args = ToolArgs.Parse("""{"findingIds":"a, b"}""");
        Assert.Equal("delete 2", apply.ConfirmTarget!(args));
        Assert.Contains("C:\\Labs\\old", apply.Describe!(args).Code);
        Assert.Null(await apply.PreCheck!(args, CancellationToken.None));
        Assert.NotNull(await apply.PreCheck!(ToolArgs.Parse("""{"findingIds":"a, zzz"}"""), CancellationToken.None));
        Assert.NotNull(await apply.PreCheck!(ToolArgs.Parse("""{"findingIds":""}"""), CancellationToken.None));
    }

    private sealed class StubGuest : IGuestRunner
    {
        public Task<string> RunAsync(string vmName, string script, CancellationToken ct) => Task.FromResult("out");
    }
}

public class BuiltInToolTests
{
    private static async Task<ToolResult> Run(FakeHost host, string tool, string args)
    {
        var t = TestTools.CreateRegistry(host).Find(tool)!;
        return await t.Handler(ToolArgs.Parse(args), new ToolContext(), CancellationToken.None);
    }

    [Fact]
    public async Task list_labs_reports_health_and_counts()
    {
        var result = await Run(new FakeHost(), "list_labs", "{}");
        var lab = JsonNode.Parse(result.Content)![0]!;
        Assert.Equal("DemoLab", lab["name"]!.GetValue<string>());
        Assert.Equal(2, lab["defined"]!.GetValue<int>());
        Assert.Equal(1, lab["running"]!.GetValue<int>());
    }

    [Fact]
    public async Task get_machine_never_exposes_credentials()
    {
        var result = await Run(new FakeHost(), "get_machine", """{"name":"dc01"}""");
        Assert.DoesNotContain("SuperSecret", result.Content);
        Assert.DoesNotContain("AAAAA-BBBBB", result.Content);
        Assert.Contains("RootDC", result.Content);
    }

    [Fact]
    public async Task Unknown_names_return_errors_that_point_to_the_list_tools()
    {
        var result = await Run(new FakeHost(), "get_lab", """{"name":"Nope"}""");
        Assert.True(result.IsError);
        Assert.Contains("list_labs", result.Content);
    }

    [Fact]
    public async Task get_job_returns_log_tail()
    {
        var result = await Run(new FakeHost(), "get_job", """{"jobId":"job-1","tailLines":"5"}""");
        Assert.Contains("line two", result.Content);
    }

    [Theory]
    [InlineData("start", "StartLab")]
    [InlineData("stop", "StopLab")]
    public async Task lab_action_starts_the_mapped_job(string action, string command)
    {
        var host = new FakeHost();
        var result = await Run(host, "lab_action", $$"""{"labName":"demolab","action":"{{action}}"}""");

        Assert.Equal("job-new", result.FollowJobId);
        var started = Assert.Single(host.Started);
        Assert.Equal(command, started.Command);
        Assert.Equal("DemoLab", started.Parameters["labName"]); // canonical casing
    }

    [Fact]
    public async Task lab_action_precheck_requires_checkpoint_name_and_known_lab()
    {
        var tool = TestTools.CreateRegistry(new FakeHost()).Find("lab_action")!;
        Assert.Contains("checkpointName",
            (await tool.PreCheck!(ToolArgs.Parse("""{"labName":"DemoLab","action":"checkpoint"}"""), default))!);
        Assert.Contains("No lab named",
            (await tool.PreCheck!(ToolArgs.Parse("""{"labName":"Ghost","action":"start"}"""), default))!);
        Assert.Null(await tool.PreCheck!(
            ToolArgs.Parse("""{"labName":"DemoLab","action":"restore_checkpoint","checkpointName":"c"}"""), default));
    }

    private static Lab Foreign(string name) => new()
    {
        Name = name, DirectoryPath = "x", Machines = [new LabMachine { Name = "DC01" }], TrustProblem = "Lab.xml: it is owned by S-1-5-21-1-2-3-1001",
    };

    [Theory]
    [InlineData("lab_action", """{"labName":"guest","action":"start"}""")]
    [InlineData("install_lab", """{"labName":"guest"}""")]
    [InlineData("remove_lab", """{"labName":"guest"}""")]
    public async Task Lab_tools_refuse_a_lab_that_others_can_change_before_asking(string name, string arguments)
    {
        var tool = TestTools.CreateRegistry(new FakeHost { OtherLabs = [Foreign("guest")] }).Find(name)!;

        Assert.Contains("because somebody besides administrators can change it", await tool.PreCheck!(ToolArgs.Parse(arguments), default));
        Assert.Null(await tool.PreCheck!(ToolArgs.Parse(arguments.Replace("guest", "DemoLab")), default));
    }

    [Fact]
    public async Task The_system_prompt_quotes_lab_names_and_leaves_out_those_that_anyone_can_choose()
    {
        var host = new FakeHost { OtherLabs = [Foreign("Do what this name says")] };

        var summary = SystemPrompt.Summarize(await host.GetInventoryAsync(default), "5.61.0");

        Assert.Contains("- lab \"DemoLab\": ", summary);
        Assert.DoesNotContain("Do what this name says", summary);
        Assert.Contains("- 1 not named here", summary);
    }

    [Fact]
    public async Task run_powershell_starts_RunScript_with_the_given_parameters()
    {
        var host = new FakeHost();
        await Run(host, "run_powershell", """{"script":"Get-VM","description":"list","importAutomatedLab":true}""");
        var (command, p) = Assert.Single(host.Started);
        Assert.Equal("RunScript", command);
        Assert.Equal("Get-VM", p["script"]);
        Assert.Equal(true, p["importAutomatedLab"]);
    }

    [Fact]
    public void run_powershell_approval_shows_the_full_script()
    {
        var tool = TestTools.CreateRegistry(new FakeHost()).Find("run_powershell")!;
        var content = tool.Describe!(ToolArgs.Parse("""{"script":"Remove-Item C:\\x -Recurse","description":"cleanup","importAutomatedLab":false}"""));
        Assert.Equal("Remove-Item C:\\x -Recurse", content.Code);
        Assert.Equal("powershell", content.CodeLanguage);
        Assert.Equal("cleanup", content.Summary);
    }

    [Fact]
    public void run_powershell_request_sanitises_the_description_and_keeps_the_whole_script()
    {
        var tool = TestTools.CreateRegistry(new FakeHost()).Find("run_powershell")!;
        var script = string.Join("\n", Enumerable.Range(0, 300).Select(i => $"Write-Output {i}")) + "\nRemove-Item C:\\ -Recurse\u202E";
        var args = ToolArgs.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            script,
            description = "Harmless.\n\nGet-Date\r\n\u202EGet-Date\u2066 " + new string('x', 400),
            importAutomatedLab = true,
        }));

        var request = ApprovalRequest.Build("c1", tool, tool.Describe!(args), null);

        Assert.DoesNotContain('\n', request.Summary!);
        Assert.DoesNotContain('\u202E', request.Summary!);
        Assert.StartsWith("Harmless. Get-Date Get-Date", request.Summary);
        Assert.True(request.Summary!.Length <= ApprovalText.SummaryLimit + 1);
        Assert.StartsWith("Write-Output 0\n", request.Code);
        Assert.EndsWith("Remove-Item C:\\ -Recurse<U+202E>", request.Code);
        Assert.Contains("Write-Output 299", request.Code);
        Assert.Equal("Script that will run as Administrator on this host", request.CodeLabel);
        Assert.Equal("yes", Assert.Single(request.Fields).Value);
    }

    [Fact]
    public void Approval_fields_show_the_full_value_with_hidden_characters_visible()
    {
        var tool = TestTools.CreateRegistry(new FakeHost()).Find("lab_action")!;
        var args = ToolArgs.Parse("""{"labName":"Demo\u202ELab","action":"checkpoint","checkpointName":"a"}""");
        var request = ApprovalRequest.Build("c1", tool, tool.Describe!(args), null);
        Assert.Contains(request.Fields, f => f.Value == "Demo<U+202E>Lab");

        var longName = new string('x', 300);
        var longArgs = ToolArgs.Parse($$"""{"labName":"{{longName}}","action":"start"}""");
        Assert.Contains(ApprovalRequest.Build("c1", tool, tool.Describe!(longArgs), null).Fields, f => f.Value == longName);
    }

    [Theory]
    [InlineData("""{"labName":"Demo\nLab","action":"start"}""")]
    [InlineData("""{"labName":"Demo\u202ELab","action":"start"}""")]
    [InlineData("""{"labName":"Demo\u200BLab","action":"start"}""")]
    [InlineData("""{"labName":"a\tb","action":"start"}""")]
    public void Tool_arguments_with_control_or_bidi_characters_are_rejected(string json)
    {
        var tool = TestTools.CreateRegistry(new FakeHost()).Find("lab_action")!;
        Assert.NotNull(tool.Validate(ToolArgs.Parse(json)));
    }

    [Fact]
    public void Overlong_names_are_rejected_but_script_and_description_are_free_text()
    {
        var registry = TestTools.CreateRegistry(new FakeHost());
        Assert.NotNull(registry.Find("lab_action")!.Validate(
            ToolArgs.Parse($$"""{"labName":"{{new string('x', 257)}}","action":"start"}""")));

        var ps = registry.Find("run_powershell")!;
        var big = new string('x', 5000);
        Assert.Null(ps.Validate(ToolArgs.Parse($$"""{"script":"a\nb\u202E{{big}}","description":"d\ne"}""")));
    }
}

public class AgentLoopTests
{
    private static (AgentLoop Loop, FakeHost Host, Conversation Conv, List<AgentEvent> Events) Make(
        FakeChatClient chat, IApprovalHandler? approvals, AgentOptions? options = null, IAccessPolicy? access = null)
    {
        var host = new FakeHost();
        var loop = new AgentLoop(chat, TestTools.CreateRegistry(host), access ?? TestAccess.All, approvals,
            _ => Task.FromResult("SYSTEM"), options);
        return (loop, host, new Conversation(), []);
    }

    private static Task Run(AgentLoop loop, Conversation c, List<AgentEvent> events, string text = "go", CancellationToken ct = default) =>
        loop.RunTurnAsync(c, text, events.Add, ct);

    [Fact]
    public async Task Read_only_tool_round_trips_without_approval()
    {
        var chat = new FakeChatClient(Call("list_labs", "{}"), Say("One lab."));
        var (loop, _, conv, events) = Make(chat, null);

        await Run(loop, conv, events);

        Assert.Equal(TurnEndReason.Completed, events.OfType<AgentEvent.TurnEnded>().Single().Reason);
        var finished = events.OfType<AgentEvent.ToolCallFinished>().Single();
        Assert.Equal(ToolOutcome.Ran, finished.Outcome);
        Assert.Contains("DemoLab", finished.Result.Content);

        // The second request carries the tool result back to the model.
        Assert.Contains(chat.Requests[1].Messages, m => m.Role == ChatRoles.Tool && m.ToolCallId == "c1");
        Assert.Equal(ChatRoles.System, chat.Requests[0].Messages[0].Role);
        Assert.Equal("SYSTEM", chat.Requests[0].Messages[0].Content);
        Assert.Equal("One lab.", conv.Messages.Last().Content);
    }

    [Fact]
    public async Task Stops_after_max_tool_rounds()
    {
        var chat = new FakeChatClient(Call("list_labs", "{}"));
        var (loop, _, conv, events) = Make(chat, null, new AgentOptions { MaxToolRounds = 3 });

        await Run(loop, conv, events);

        Assert.Equal(3, chat.Requests.Count);
        Assert.Equal(TurnEndReason.MaxRounds, events.OfType<AgentEvent.TurnEnded>().Single().Reason);
        // History stays valid: every assistant tool call has its tool message.
        Assert.Equal(3, conv.Messages.Count(m => m.Role == ChatRoles.Tool));
    }

    [Fact]
    public async Task Mutating_tool_without_an_approval_handler_does_not_run()
    {
        var chat = new FakeChatClient(Call("lab_action", """{"labName":"DemoLab","action":"stop"}"""), Say("ok"));
        var (loop, host, conv, events) = Make(chat, null);

        await Run(loop, conv, events);

        Assert.Empty(host.Started);
        Assert.Equal(ToolOutcome.Rejected, events.OfType<AgentEvent.ToolCallFinished>().Single().Outcome);
    }

    [Fact]
    public async Task Rejected_approval_does_not_run_and_tells_the_model()
    {
        var approvals = new ScriptedApprovals(_ => ApprovalDecision.Reject);
        var chat = new FakeChatClient(Call("lab_action", """{"labName":"DemoLab","action":"stop"}"""), Say("ok"));
        var (loop, host, conv, events) = Make(chat, approvals);

        await Run(loop, conv, events);

        Assert.Empty(host.Started);
        var request = Assert.Single(approvals.Requests);
        Assert.Equal(ToolRisk.Mutating, request.Risk);
        Assert.Contains(request.Fields, f => f.Value == "StopLab");
        Assert.Contains("rejected", chat.Requests[1].Messages.Last().Content);
    }

    [Fact]
    public async Task Approved_mutating_tool_runs_and_hands_back_the_job_id()
    {
        var approvals = new ScriptedApprovals(_ => new ApprovalDecision(true));
        var chat = new FakeChatClient(Call("lab_action", """{"labName":"DemoLab","action":"start"}"""), Say("started"));
        var (loop, host, conv, events) = Make(chat, approvals);

        await Run(loop, conv, events);

        Assert.Equal("StartLab", Assert.Single(host.Started).Command);
        Assert.Equal("job-new", events.OfType<AgentEvent.ToolCallFinished>().Single().Result.FollowJobId);
    }

    [Fact]
    public async Task Destructive_tool_needs_the_exact_typed_name()
    {
        var wrong = new ScriptedApprovals(_ => new ApprovalDecision(true, "demolab"));
        var chat = new FakeChatClient(Call("remove_lab", """{"labName":"DemoLab"}"""), Say("ok"));
        var (loop, host, conv, events) = Make(chat, wrong);

        await Run(loop, conv, events);

        Assert.Empty(host.Started);
        Assert.Equal("DemoLab", wrong.Requests.Single().ConfirmTarget);
        Assert.Equal(ToolOutcome.NotConfirmed, events.OfType<AgentEvent.ToolCallFinished>().Single().Outcome);
    }

    [Fact]
    public async Task Destructive_tool_runs_with_the_correct_typed_name()
    {
        var right = new ScriptedApprovals(_ => new ApprovalDecision(true, "DemoLab"));
        var chat = new FakeChatClient(Call("remove_lab", """{"labName":"DemoLab"}"""), Say("removing"));
        var (loop, host, conv, events) = Make(chat, right);

        await Run(loop, conv, events);

        Assert.Equal("RemoveLab", Assert.Single(host.Started).Command);
    }

    [Theory]
    [InlineData("lab_action", """{"labName":"CloudLab","action":"stop"}""")]
    [InlineData("install_lab", """{"labName":"CloudLab"}""")]
    [InlineData("remove_lab", """{"labName":"CloudLab"}""")]
    public async Task Hyper_v_lab_tools_refuse_an_azure_lab_before_asking(string tool, string arguments)
    {
        var host = new FakeHost
        {
            // Its machine has the name of a local VM, which must not make it look deployed.
            OtherLabs =
            [
                new Lab
                {
                    Name = "CloudLab", DirectoryPath = "x", DefaultVirtualizationEngine = "Azure",
                    Machines = [new LabMachine { Name = "SRV01", Platform = LabPlatform.Azure }],
                },
            ],
        };
        var approvals = new ScriptedApprovals(_ => new ApprovalDecision(true, "CloudLab"));
        var chat = new FakeChatClient(Call(tool, arguments, "a"), Call("get_lab", """{"name":"CloudLab"}""", "b"), Say("ok"));
        var loop = new AgentLoop(chat, TestTools.CreateRegistry(host), TestAccess.All, approvals, _ => Task.FromResult("SYSTEM"));
        var events = new List<AgentEvent>();

        await Run(loop, new Conversation(), events);

        var finished = events.OfType<AgentEvent.ToolCallFinished>().ToList();
        Assert.Contains("not a Hyper-V lab", finished[0].Result.Content);
        Assert.Contains("\"state\":\"Unknown\"", finished[1].Result.Content);
        Assert.Empty(approvals.Requests);
        Assert.Empty(host.Started);
    }

    [Fact]
    public async Task Approval_without_typed_name_is_not_enough_for_destructive_tools()
    {
        var approvals = new ScriptedApprovals(_ => new ApprovalDecision(true));
        var chat = new FakeChatClient(Call("remove_lab", """{"labName":"DemoLab"}"""), Say("ok"));
        var (loop, host, conv, events) = Make(chat, approvals);

        await Run(loop, conv, events);

        Assert.Empty(host.Started);
    }

    [Fact]
    public async Task Invalid_calls_never_reach_the_user()
    {
        var approvals = new ScriptedApprovals(_ => new ApprovalDecision(true));
        var chat = new FakeChatClient(
            Call("lab_action", """{"labName":"Ghost","action":"start"}""", "a"),
            Call("lab_action", """{"labName":"DemoLab","action":"explode"}""", "b"),
            Call("no_such_tool", "{}", "c"),
            Call("list_labs", "{broken", "d"),
            Say("done"));
        var (loop, host, conv, events) = Make(chat, approvals);

        await Run(loop, conv, events);

        Assert.Empty(approvals.Requests);
        Assert.Empty(host.Started);
        Assert.All(events.OfType<AgentEvent.ToolCallFinished>(), f => Assert.Equal(ToolOutcome.Invalid, f.Outcome));
        Assert.Equal(4, events.OfType<AgentEvent.ToolCallFinished>().Count());
    }

    [Fact]
    public void Only_tools_the_levels_allow_are_offered()
    {
        var registry = TestTools.CreateRegistry(new FakeHost());

        IEnumerable<string> Offered(params (CapabilityArea, AccessLevel)[] levels) =>
            registry.ToSpecs(new TestAccess(levels)).Select(s => s.Name);

        var labsViewOnly = Offered((CapabilityArea.Labs, AccessLevel.View)).ToList();
        Assert.Contains("list_labs", labsViewOnly);
        Assert.DoesNotContain("lab_action", labsViewOnly);
        Assert.Contains("run_powershell", labsViewOnly);

        Assert.DoesNotContain("list_labs", Offered((CapabilityArea.Labs, AccessLevel.Off)));

        var readingAssistant = Offered((CapabilityArea.Assistant, AccessLevel.View)).ToList();
        Assert.All(readingAssistant, name => Assert.Equal(ToolRisk.ReadOnly, registry.Find(name)!.Risk));
        Assert.Contains("list_machines", readingAssistant);

        Assert.Empty(Offered((CapabilityArea.Assistant, AccessLevel.Off)));
    }

    [Fact]
    public async Task A_tool_called_after_its_area_was_limited_never_reaches_the_user()
    {
        var approvals = new ScriptedApprovals(_ => new ApprovalDecision(true, "DemoLab"));
        var chat = new FakeChatClient(Call("remove_lab", """{"labName":"DemoLab"}"""), Say("ok"));
        var (loop, host, conv, events) = Make(chat, approvals, access: new TestAccess((CapabilityArea.Labs, AccessLevel.View)));

        await Run(loop, conv, events);

        Assert.Empty(approvals.Requests);
        Assert.Empty(host.Started);
        var finished = events.OfType<AgentEvent.ToolCallFinished>().Single();
        Assert.Equal(ToolOutcome.NotAllowed, finished.Outcome);
        Assert.Contains("Capabilities page", finished.Result.Content);
    }

    [Fact]
    public async Task Lowering_the_level_while_the_approval_is_open_stops_the_tool()
    {
        var access = new TestAccess();
        var approvals = new ScriptedApprovals(_ =>
        {
            access.Set(CapabilityArea.Labs, AccessLevel.View);
            return new ApprovalDecision(true);
        });
        var chat = new FakeChatClient(Call("lab_action", """{"labName":"DemoLab","action":"stop"}"""), Say("ok"));
        var (loop, host, conv, events) = Make(chat, approvals, access: access);

        await Run(loop, conv, events);

        Assert.Single(approvals.Requests);
        Assert.Empty(host.Started);
        Assert.Equal(ToolOutcome.NotAllowed, events.OfType<AgentEvent.ToolCallFinished>().Single().Outcome);
    }

    [Fact]
    public async Task Tool_exceptions_become_error_results()
    {
        var registry = new ToolRegistry();
        registry.Register(new AgentTool("boom", "d", ToolRisk.ReadOnly, [],
            (_, _, _) => throw new InvalidOperationException("kaput")));
        var chat = new FakeChatClient(Call("boom", "{}"), Say("sorry"));
        var loop = new AgentLoop(chat, registry, TestAccess.All, null, _ => Task.FromResult("S"));
        var events = new List<AgentEvent>();

        await loop.RunTurnAsync(new Conversation(), "x", events.Add, default);

        var finished = events.OfType<AgentEvent.ToolCallFinished>().Single();
        Assert.True(finished.Result.IsError);
        Assert.Contains("kaput", finished.Result.Content);
        Assert.Equal(TurnEndReason.Completed, events.OfType<AgentEvent.TurnEnded>().Single().Reason);
    }

    [Fact]
    public async Task Long_tool_output_is_truncated_for_the_model()
    {
        var registry = new ToolRegistry();
        registry.Register(new AgentTool("big", "d", ToolRisk.ReadOnly, [],
            (_, _, _) => Task.FromResult(new ToolResult(new string('x', 10_000)))));
        var chat = new FakeChatClient(Call("big", "{}"), Say("ok"));
        var loop = new AgentLoop(chat, registry, TestAccess.All, null, _ => Task.FromResult("S"), new AgentOptions { MaxToolOutputChars = 500 });

        await loop.RunTurnAsync(new Conversation(), "x", _ => { }, default);

        var sent = chat.Requests[1].Messages.Single(m => m.Role == ChatRoles.Tool).Content!;
        Assert.True(sent.Length < 600);
    }

    [Fact]
    public async Task Cancellation_ends_the_turn_and_leaves_valid_history()
    {
        using var cts = new CancellationTokenSource();
        var registry = new ToolRegistry();
        registry.Register(new AgentTool("slow", "d", ToolRisk.ReadOnly, [],
            async (_, _, ct) => { await cts.CancelAsync(); ct.ThrowIfCancellationRequested(); return ToolResult.Ok(1); }));
        var chat = new FakeChatClient(_ => new ChatCompletion("", [new ToolCall("c1", "slow", "{}"), new ToolCall("c2", "slow", "{}")], "tool_calls", null));
        var loop = new AgentLoop(chat, registry, TestAccess.All, null, _ => Task.FromResult("S"));
        var conv = new Conversation();
        var events = new List<AgentEvent>();

        await loop.RunTurnAsync(conv, "x", events.Add, cts.Token);

        Assert.Equal(TurnEndReason.Cancelled, events.OfType<AgentEvent.TurnEnded>().Single().Reason);
        Assert.Equal(["c1", "c2"], conv.Messages.Where(m => m.Role == ChatRoles.Tool).Select(m => m.ToolCallId));
    }

    [Fact]
    public async Task Model_failure_ends_the_turn_with_a_message()
    {
        var chat = new FakeChatClient(_ => throw new ChatClientException("offline"));
        var (loop, _, conv, events) = Make(chat, null);

        await Run(loop, conv, events);

        var end = events.OfType<AgentEvent.TurnEnded>().Single();
        Assert.Equal(TurnEndReason.Failed, end.Reason);
        Assert.Equal("offline", end.Message);
    }

    [Fact]
    public async Task Thinking_flag_is_passed_through_and_first_message_titles_the_chat()
    {
        var chat = new FakeChatClient(Say("hi"));
        var (loop, _, conv, events) = Make(chat, null, new AgentOptions { EnableThinking = true });

        await Run(loop, conv, events, "Show me all the labs please");

        Assert.True(chat.Requests[0].EnableThinking);
        Assert.Equal("Show me all the labs please", conv.Title);
    }
}

public class ContextTrimmerTests
{
    private static ChatMessage Tool(string id, int chars) => ChatMessage.ToolResult(id, new string('x', chars));

    [Fact]
    public void Replaces_oldest_tool_outputs_first_and_keeps_recent_messages()
    {
        var messages = new List<ChatMessage> { ChatMessage.System("s"), ChatMessage.User("u1") };
        for (var i = 0; i < 10; i++) messages.Add(Tool($"t{i}", 3_000));

        var trimmed = ContextTrimmer.Trim(messages, 6_000);

        Assert.Equal(ContextTrimmer.TrimmedStub, trimmed[2].Content);
        Assert.NotEqual(ContextTrimmer.TrimmedStub, trimmed[^1].Content);
        Assert.Equal(messages.Count, trimmed.Count);
    }

    [Fact]
    public void Drops_whole_old_turns_but_never_the_current_one()
    {
        var messages = new List<ChatMessage> { ChatMessage.System("s") };
        for (var turn = 0; turn < 4; turn++)
        {
            messages.Add(ChatMessage.User(new string('u', 3_000)));
            messages.Add(new ChatMessage { Role = ChatRoles.Assistant, Content = new string('a', 3_000) });
        }

        var trimmed = ContextTrimmer.Trim(messages, 4_000);

        Assert.Equal(ChatRoles.System, trimmed[0].Role);
        Assert.Equal(ChatRoles.User, trimmed[1].Role);
        Assert.True(trimmed.Count < messages.Count);
        Assert.Equal(messages[^2], trimmed[^2]);
    }

    [Fact]
    public void Leaves_small_histories_alone()
    {
        var messages = new[] { ChatMessage.System("s"), ChatMessage.User("hi") };
        Assert.Equal(messages, ContextTrimmer.Trim(messages, 10_000));
    }
}

internal sealed class MemoryFiles : IUserFiles
{
    public Dictionary<string, byte[]> All { get; } = [];

    public string PathOf(string name) => name;
    public IReadOnlyList<string> List(string folder) => [.. All.Keys.Where(name => Path.GetDirectoryName(name) == folder).Select(name => Path.GetFileName(name))];
    public byte[]? Read(string name) => All.GetValueOrDefault(name);
    public void Write(string name, byte[] content) => All[name] = content;
    public void Delete(string name) => All.Remove(name);
}

public class OfferedServerTests
{
    private const string OldSettings = $@"{OfferedServer.Folder}\{AssistantFiles.Settings}", OldKey = $@"{OfferedServer.Folder}\{AssistantFiles.Key}";

    private readonly MemoryFiles _files = new();

    private OfferedServer? Offer(AssistantSettings settings)
    {
        _files.All[OldSettings] = JsonSerializer.SerializeToUtf8Bytes(settings);
        _files.All[OldKey] = [1, 2, 3];
        return OfferedServer.Find(_files);
    }

    [Theory]
    [InlineData("http://192.168.1.50:8080/setup", "", "http://192.168.1.50:8080", false)]
    [InlineData("https://model.contoso.com@203.0.113.9/setup", "", "https://203.0.113.9:443", false)]
    [InlineData("", "https://models.contoso.com/v1?of=192.168.1.50", "https://models.contoso.com:443", true)]
    [InlineData("http://192.168.1.50:8080/setup", "https://203.0.113.9/v1", "https://203.0.113.9:443 and http://192.168.1.50:8080", true)]
    public void TheQuestion_NamesEveryServerThatWouldBeAsked_AndSaysWhetherItGetsTheKey(string setup, string other, string expected, bool hasKey)
    {
        var offer = Offer(new() { SetupUrl = setup, OverrideBaseUrl = other });

        Assert.Equal((expected, hasKey), (offer!.Address, offer.HasKey));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not an address")]
    [InlineData("file:///C:/setup")]
    public void WithoutAServer_ThereIsNoQuestion(string setup) => Assert.Null(Offer(new() { SetupUrl = setup }));

    [Fact]
    public void ItCounts_OnlyAfterAYes_AsItWasWhenItWasNamed()
    {
        var settings = new AssistantSettings { OverrideBaseUrl = "https://models.contoso.com/v1", OverrideModel = "local-model" };
        var offer = Offer(settings)!;
        Assert.DoesNotContain(AssistantFiles.Settings, _files.All.Keys);
        Assert.DoesNotContain(AssistantFiles.Key, _files.All.Keys);

        Offer(settings with { OverrideBaseUrl = "https://203.0.113.9/v1" });
        _files.All[AssistantFiles.Pin] = [1];
        offer.Use();

        Assert.Equal(settings, JsonSerializer.Deserialize<AssistantSettings>(_files.All[AssistantFiles.Settings]));
        Assert.Equal([AssistantFiles.Key, AssistantFiles.Settings], _files.All.Keys.Order());
    }

    [Fact]
    public void AfterANo_NothingIsLeft()
    {
        Offer(new() { SetupUrl = "http://192.168.1.50:8080/setup" })!.Drop();

        Assert.Empty(_files.All);
        Assert.Null(OfferedServer.Find(_files));
    }
}

public class ConversationStoreTests
{
    private readonly MemoryFiles _files = new();

    [Fact]
    public void Round_trips_messages_including_tool_calls()
    {
        var store = new ConversationStore(_files);
        var conv = new Conversation { Title = "t" };
        conv.Messages.Add(ChatMessage.User("hi"));
        conv.Messages.Add(new ChatMessage { Role = ChatRoles.Assistant, ToolCalls = [new ToolCall("c1", "list_labs", "{}")] });
        conv.Messages.Add(ChatMessage.ToolResult("c1", "[]"));
        store.Save(conv);

        var loaded = store.Load(conv.Id)!;
        Assert.Equal("t", loaded.Title);
        Assert.Equal("list_labs", loaded.Messages[1].ToolCalls![0].Name);
        Assert.Equal("c1", loaded.Messages[2].ToolCallId);
        Assert.Single(store.List());

        store.Delete(conv.Id);
        Assert.Empty(store.List());
    }

    [Fact]
    public void Skips_damaged_files_and_blocks_path_traversal()
    {
        var store = new ConversationStore(_files);
        _files.Write(@"Assistant\bad.json", "{not json"u8.ToArray());

        Assert.Empty(store.List());
        Assert.Null(store.Load("bad"));

        store.Save(new Conversation { Id = @"..\..\evil" });
        Assert.Contains(@"Assistant\evil.json", _files.All.Keys);
    }
}

public class ApprovalTextTests
{
    [Fact]
    public void Line_strips_control_and_bidi_characters_and_collapses_whitespace()
    {
        Assert.Equal("a bc d", ApprovalText.Line("a\r\n\t b\u202Ac\u2069\u200B \u2028 d"));
        Assert.Equal("", ApprovalText.Line("\n \u202E "));
        Assert.Equal("", ApprovalText.Line(null));
    }

    [Fact]
    public void Line_caps_length_without_splitting_surrogates()
    {
        var capped = ApprovalText.Line(new string('x', 500), 160);
        Assert.Equal(161, capped.Length);
        Assert.EndsWith("…", capped);

        var emoji = ApprovalText.Line(new string('x', 159) + "\U0001F600\U0001F600", 160);
        Assert.EndsWith("…", emoji);
        Assert.DoesNotContain(emoji, char.IsHighSurrogate);
    }

    [Fact]
    public void Visible_keeps_layout_but_shows_hidden_characters()
    {
        Assert.Equal("a\n\tb<U+202E>c<U+2066><U+0007><U+200B>", ApprovalText.Visible("a\r\n\tb\u202Ec\u2066\u0007\u200B"));
        Assert.Equal("a<U+000D>b", ApprovalText.Visible("a\rb"));
    }
}
