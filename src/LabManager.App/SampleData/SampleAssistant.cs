using System.Net;
using System.Text;
using System.Text.Json;
using LabManager.Agent.Chat;
using LabManager.Agent.Storage;
using LabManager.Agent.Strata;

namespace LabManager.App.Services;

/// <summary>A model that always gives the same answer. Every request is answered here and none leaves the app.</summary>
internal sealed class SampleAssistant : HttpMessageHandler
{
    private const string Endpoint = "http://192.168.1.50:8080";

    private const string Answer =
        "lab2 needs attention. Three of its four machines are on this host, and lab2-CL1 is missing because the " +
        "ISO for Windows 11 Enterprise was not found when the lab was installed.\n\n" +
        "Add the ISO to the lab sources folder, then use \"Install remaining\" on lab2.";

    public static void WriteFiles()
    {
        File.WriteAllText(Path.Combine(Backend.UserDirectory, "assistant-settings.json"),
            JsonSerializer.Serialize(new AssistantSettings { SetupUrl = Endpoint + "/setup" }));

        new ConversationStore(Path.Combine(Backend.UserDirectory, "Assistant")).Save(new Conversation
        {
            Title = "Which lab needs attention?",
            Messages =
            [
                ChatMessage.User("Which lab needs attention?"),
                new ChatMessage { Role = ChatRoles.Assistant, Content = Answer },
            ],
        });
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var (type, body) = request.Method == HttpMethod.Get
            ? ("application/json", JsonSerializer.Serialize(new
            {
                base_url = Endpoint + "/v1",
                model = "local-model",
                context_window = 32768,
                model_status = new { reachable = true, loaded = true },
                capabilities = new { streaming = true, tools = true },
            }))
            : ("text/event-stream", string.Concat(Answer.Split(' ').Select(word =>
                "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = word + " " } } } }) + "\n\n"))
                + "data: [DONE]\n\n");

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, type),
        });
    }
}
