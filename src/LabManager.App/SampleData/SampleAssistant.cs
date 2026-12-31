using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LabManager.Agent.Chat;
using LabManager.Agent.Storage;
using LabManager.Agent.Strata;

namespace LabManager.App.Services;

/// <summary>
/// A model with fixed answers. Every request is answered here and none leaves the app. It uses the real tools of
/// the app, so the approval cards can be seen: ask it to remove something, for a script, or for something in Azure.
/// </summary>
internal sealed class SampleAssistant : HttpMessageHandler
{
    private const string Endpoint = "http://192.168.1.50:8080";

    private const string AboutLabs =
        """
        Two labs need a look:

        - **lab2** is partly deployed. Three of its four machines are on this host. `lab2-CL1` is missing, because the ISO for Windows 11 Enterprise was not found when the lab was installed.
        - **lab3** is not deployed. None of its two machines are on this host.

        ### What to do
        1. Copy the ISO to the lab sources folder.
        2. Use **Install remaining** on lab2.

        **lab1-backup** is a copy of lab1. You can delete its definition if you no longer need it.
        """;

    private const string AfterAChange = "I asked for that. The answer of the app is in the box above.";

    public static void WriteFiles()
    {
        Backend.UserFiles.Write("assistant-settings.json", JsonSerializer.SerializeToUtf8Bytes(new AssistantSettings { SetupUrl = Endpoint + "/setup" }));

        new ConversationStore(Backend.UserFiles).Save(new Conversation
        {
            Title = "Which lab needs attention?",
            Messages =
            [
                ChatMessage.User("Which lab needs attention?"),
                new ChatMessage { Role = ChatRoles.Assistant, Content = AboutLabs },
            ],
        });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Get)
            return Respond("application/json", JsonSerializer.Serialize(new
            {
                base_url = Endpoint + "/v1",
                model = "local-model",
                context_window = 32768,
                model_status = new { reachable = true, loaded = true },
                capabilities = new { streaming = true, tools = true },
            }));

        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
        var messages = body["messages"]!.AsArray();
        string Role(JsonNode? message) => (string?)message!["role"] ?? "";
        var question = (string?)messages.Last(m => Role(m) == ChatRoles.User)!["content"] ?? "";

        var (tool, arguments, answer) =
            question.Contains("azure", StringComparison.OrdinalIgnoreCase) ? ("azure_delete", (object)new { kind = "leftovers", name = "azlab-old" }, AfterAChange)
            : question.Contains("remove", StringComparison.OrdinalIgnoreCase) ? ("remove_lab", new { labName = "lab3" }, AfterAChange)
            : question.Contains("script", StringComparison.OrdinalIgnoreCase) ? ("run_powershell", new
            {
                script = string.Join("\n", Enumerable.Range(1, 24).Select(i => $"Get-VHD -Path 'D:\\Hyper-V\\disk{i:00}.vhdx' | Select-Object Path, FileSize")),
                description = "Lists how much space each disk of the labs takes.",
                importAutomatedLab = false,
            }, AfterAChange)
            : ("list_labs", new { }, AboutLabs);

        // First the tool, then, once its result is there, the answer. The connection test offers no tools.
        var pieces = body["tools"] is null ? [new { content = "OK" }]
            : Role(messages[^1]) == ChatRoles.Tool ? answer.Split(' ').Select(word => (object)new { content = word + " " })
            : [new { tool_calls = new[] { new { index = 0, id = $"call-{messages.Count}", function = new { name = tool, arguments = JsonSerializer.Serialize(arguments) } } } }];

        return Respond("text/event-stream", string.Concat(pieces.Select(delta =>
            "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta } } }) + "\n\n")) + "data: [DONE]\n\n");
    }

    private static HttpResponseMessage Respond(string type, string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };
}
