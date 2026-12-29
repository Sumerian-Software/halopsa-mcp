using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class StatelessConfirmationTests : IAsyncLifetime {
    private readonly ApiConfirmationTokens _tokens = new(
        DataProtectionProvider.Create("HaloPsaMcp.Tests.Stateless"), new MemoryApiConfirmationReplayStore(TimeProvider.System), TimeProvider.System);
    private readonly List<string> _prompts = [];
    private readonly List<CallToolRequestParams> _calls = [];
    private WebApplication _app = null!;
    private McpClient _client = null!;
    private readonly List<ElicitRequestParams.RequestSchema?> _forms = [];
    private string _answer = "accept";

    public async Task InitializeAsync() {
        var tool = McpServerTool.Create(
            async (McpServer server, RequestContext<CallToolRequestParams> call, string note, CancellationToken cancellationToken) => {
                _calls.Add(call.Params!);
                return (await McpInteractions.ConfirmAsync(server, call.Params, _tokens, Binding(note), $"Send {note}?", cancellationToken)).ToString();
            },
            new McpServerToolCreateOptions { Name = "send" });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMcpServer(o => o.ToolCollection = [tool])
            .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless);
        _app = builder.Build();
        _app.MapMcp("/mcp");
        await _app.StartAsync();
        _client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp") }, _app.GetTestClient()),
            new McpClientOptions {
                Capabilities = new ClientCapabilities { Elicitation = new ElicitationCapability { Form = new FormElicitationCapability() } },
                Handlers = new McpClientHandlers {
                    ElicitationHandler = (request, _) => {
                        _prompts.Add(request!.Message);
                        _forms.Add(request.RequestedSchema);
                        return ValueTask.FromResult(Reply(_answer));
                    }
                }
            });
    }

    public async Task DisposeAsync() {
        await _client.DisposeAsync();
        await _app.DisposeAsync();
    }

    private static ApiConfirmationBinding Binding(string note) => ApiConfirmationBinding.For("POST", "/api/Actions", note, "session");

    private static ElicitResult Reply(string action) => new() { Action = action };

    private async Task<string> SendAsync(string note, string? state = null) {
        var result = await _client.CallToolAsync(new CallToolRequestParams {
            Name = "send",
            Arguments = new Dictionary<string, JsonElement> { ["note"] = JsonSerializer.SerializeToElement(note) },
            RequestState = state,
            InputResponses = state is null ? null : new Dictionary<string, InputResponse> { ["confirm"] = InputResponse.FromElicitResult(Reply("accept")) }
        });
        return Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
    }

    [Theory]
    [InlineData("accept", "Confirmed")]
    [InlineData("decline", "Declined")]
    [InlineData("cancel", "Declined")]
    public async Task The_user_is_asked_without_a_session(string answer, string outcome) {
        _answer = answer;

        Assert.Equal(outcome, await SendAsync("hello"));
        Assert.Equal(["Send hello?"], _prompts);
        Assert.Equal("""{"type":"object","properties":{}}""", JsonSerializer.Serialize(Assert.Single(_forms), McpJsonUtilities.DefaultOptions));
    }

    [Fact]
    public async Task An_answer_works_once_and_only_for_the_request_it_was_given_for() {
        await SendAsync("hello");
        var used = _calls[^1].RequestState!;
        _answer = "decline";

        Assert.Equal("Declined", await SendAsync("hello", used));
        Assert.Equal("Declined", await SendAsync("other", _tokens.Issue(Binding("hello") with { Session = "prompt:session" }).Token));
        Assert.Equal("Declined", await SendAsync("hello", _tokens.Issue(Binding("hello")).Token));
        Assert.Equal(["Send hello?", "Send hello?", "Send other?", "Send hello?"], _prompts);
    }
}
