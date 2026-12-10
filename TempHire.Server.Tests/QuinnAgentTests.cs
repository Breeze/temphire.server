using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Anthropic;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TempHire.Model;
using TempHire.Model.Identity;
using TempHire.Server.Agent;
using TempHire.Server.Agent.Usage;
using TempHire.Server.Auth;
using TempHire.Server.Controllers;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TempHire.Server.Tests;

/// <summary>
/// Quinn's answer stream (<see cref="AgentController"/>, <see cref="QuinnAgent"/>), over HTTP: the
/// real tool loop and MCP client, against the MCP server of <see cref="EditingToolsTestHost"/>.
/// Only the model is a stand-in, which answers what the test scripts; for the usage of stopped
/// answers, it is the real Claude client, with scripted HTTP responses.
/// </summary>
public sealed class QuinnAgentTests : EditingToolsTestHost
{
    private static readonly Guid Anna = Guid.NewGuid();

    private readonly SqliteConnection _usage = new("DataSource=:memory:");
    private readonly ScriptedModel _model = new();
    private readonly ClaudeResponses _claude = new();
    private readonly TaskCompletionSource _chatEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TestClock _clock = new();
    private bool _useClaude;
    private readonly McpTokens _mcpTokens = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private WebApplication _agentApp;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        _usage.Open();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddControllers().AddNewtonsoftJson().AddApplicationPart(typeof(AgentController).Assembly);
        builder.Services.AddAuthentication(AnnasTokens.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, AnnasTokens>(AnnasTokens.SchemeName, null);
        builder.Services.AddAuthorization(o => o.AddTempHirePolicies());
        builder.Services.AddScoped(_ => _db.NewContext());
        builder.Services.AddDbContext<QuinnUsageDbContext>(o => o.UseSqlite(_usage));
        builder.Services.AddScoped<QuinnUsageStore>();
        builder.Services.AddSingleton<TimeProvider>(_clock);

        // Quinn as Program.cs sets it up, with the scripted model, and the MCP server under its HTTP client.
        builder.Services.Configure<AgentOptions>(o =>
        {
            o.Provider = _useClaude ? "Claude" : "Ollama";
            o.Quotas = [new() { Provider = "Claude", Prices = SonnetPrices }];
        });
        builder.Services.AddSingleton<ChatClientFactory>(s => new ScriptedClients(
            s.GetRequiredService<IOptions<AgentOptions>>(), _useClaude ? _claude.Client() : _model));
        builder.Services.AddScoped<QuinnAgent>();
        builder.Services.AddSingleton<QuinnQuestions>();
        _mcpTokens.InnerHandler = _app.GetTestServer().CreateHandler();
        builder.Services.AddHttpClient(nameof(QuinnAgent)).ConfigurePrimaryHttpMessageHandler(() => _mcpTokens);

        _agentApp = builder.Build();
        using (var scope = _agentApp.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<QuinnUsageDbContext>().Database.EnsureCreated();
        }

        _agentApp.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            finally
            {
                if (context.Request.Path == "/api/agent/chat")
                {
                    _chatEnded.TrySetResult();
                }
            }
        });
        _agentApp.UseAuthentication();
        _agentApp.UseAuthorization();
        _agentApp.MapControllers();
        await _agentApp.StartAsync();
    }

    public override async Task DisposeAsync()
    {
        await _agentApp.DisposeAsync();
        _usage.Dispose();
        _timeout.Dispose();
        await base.DisposeAsync();
    }

    // ------------------------------------------------------------------------------------------
    // The user's token
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// The token the question was asked with expires while the confirmation is open.  The client
    /// renews it before it posts the answer, and the change is saved with the renewed one.
    /// </summary>
    [Fact]
    public async Task A_change_confirmed_after_the_token_expired_is_saved_with_the_answers_token()
    {
        var (resource, _, phone) = _db.StoreValidResource();
        _model.Calls(Update(resource.Id, phone.Id, "(253) 555-0147")).Says("Done.");

        using var answer = await AskAsync("first-token");
        var question = (await answer.ReadToAsync("input")).Last();

        _mcpTokens.Expired.Add("first-token");
        Assert.Equal(HttpStatusCode.OK, await ConfirmAsync(question, "renewed-token"));

        Assert.Contains(await answer.ReadToAsync("done"), u => Type(u) == "saved");
        Assert.Equal("(253) 555-0147", _db.Load<PhoneNumber>(phone.Id).Number);
        Assert.Equal("renewed-token", _mcpTokens.Used.Last());
    }

    // ------------------------------------------------------------------------------------------
    // What was saved
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Two changes in one model response: the first is reported once it is saved, not after the
    /// user has answered for the second, when they may have closed the pane.  And only once.
    /// </summary>
    [Fact]
    public async Task A_saved_change_is_reported_before_the_next_question()
    {
        var (resource, _, first) = _db.StoreValidResource();
        var second = SaveFixture.Phone(resource.Id, SaveFixture.MobilePhoneNumberTypeId);
        _db.Store(second);
        _model
            .Calls(Update(resource.Id, first.Id, "(253) 555-0147"), Update(resource.Id, second.Id, "(253) 555-0148"))
            .Says("Done.");

        using var answer = await AskAsync("token");
        await ConfirmAsync((await answer.ReadToAsync("input")).Last(), "token");
        var untilSecond = await answer.ReadToAsync("input");

        var saved = Assert.Single(untilSecond, u => Type(u) == "saved");
        Assert.Equal(first.Id, Assert.Single(saved.GetProperty("changes").EnumerateArray()).GetProperty("id").GetGuid());

        await ConfirmAsync(untilSecond.Last(), "token");
        saved = Assert.Single(await answer.ReadToAsync("done"), u => Type(u) == "saved");
        Assert.Equal(second.Id, Assert.Single(saved.GetProperty("changes").EnumerateArray()).GetProperty("id").GetGuid());
    }

    // ------------------------------------------------------------------------------------------
    // Today
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Quinn is told the user's date, wherever the server is: the same moment is a different day in
    /// different time zones.  A question without a time zone gets the UTC date.
    /// </summary>
    [Theory]
    [InlineData("America/Los_Angeles", "2027-03-01T01:30:00Z", "2027-02-28")]
    [InlineData("Pacific/Auckland", "2027-02-28T12:00:00Z", "2027-03-01")]
    [InlineData(null, "2027-03-01T01:30:00Z", "2027-03-01")]
    public async Task Quinn_is_told_the_date_in_the_users_time_zone(string timeZone, string now, string today)
    {
        _clock.Now = DateTimeOffset.Parse(now, CultureInfo.InvariantCulture);
        _model.Says("Hello.");

        using var response = await PostAsync(
            "chat", new { messages = new[] { new { role = "user", content = "What's the date?" } }, timeZone }, "token");
        Assert.Contains("Hello.", await response.Content.ReadAsStringAsync(_timeout.Token));

        Assert.Contains($"Today is {DateOnly.Parse(today, CultureInfo.InvariantCulture):MMMM d, yyyy}.", _model.SystemPrompt);
    }

    // ------------------------------------------------------------------------------------------
    // Scope
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Quinn is told to help only with TempHire, whatever the user's roles, or the model writes
    /// code, essays and the like when asked.  Whether the model keeps to it can't be tested here.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Quinn_is_told_to_help_only_with_TempHire(bool canRead, bool canEdit)
    {
        var prompt = QuinnPersona.SystemPrompt("Harbor Staffing", "Anna", new DateOnly(2027, 3, 1), canRead, canEdit);

        Assert.Contains(QuinnPersona.Scope("Harbor Staffing"), prompt);
    }

    [Fact]
    public async Task The_scope_reaches_the_model()
    {
        _model.Says("Hello.");

        using var response = await PostAsync("chat", Question, "token");
        Assert.Contains("Hello.", await response.Content.ReadAsStringAsync(_timeout.Token));

        Assert.Contains("What you help with: only", _model.SystemPrompt);
    }

    // ------------------------------------------------------------------------------------------
    // The text around tool calls
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// The client appends the pieces as they are.  Without a paragraph break, the heading would end
    /// up in the middle of a line, as plain text.  One break, however many tool calls come between
    /// and however many pieces follow.
    /// </summary>
    [Fact]
    public async Task Text_after_a_tool_call_starts_a_new_paragraph()
    {
        _model
            .Responds(new TextContent("Let me look"), new TextContent(" that up."), FormatPhoneNumber())
            .Calls(FormatPhoneNumber())
            .Responds(new TextContent("## Results"), new TextContent("\nIt is valid."));

        Assert.Equal("Let me look that up.\n\n## Results\nIt is valid.", await AnswerTextAsync());
    }

    [Fact]
    public async Task Text_that_comes_only_after_a_tool_call_starts_without_a_break()
    {
        _model.Calls(FormatPhoneNumber()).Says("It is valid.");

        Assert.Equal("It is valid.", await AnswerTextAsync());
    }

    private static FunctionCallContent FormatPhoneNumber() =>
        new(Guid.NewGuid().ToString("N"), "format_phone_number", ToArguments(new { number = "253.555.0147" }));

    /// <summary>The answer's text, as the client puts it together.</summary>
    private async Task<string> AnswerTextAsync()
    {
        using var answer = await AskAsync("token");
        var updates = await answer.ReadToAsync("done");
        return string.Concat(updates.Where(u => Type(u) == "text").Select(u => u.GetProperty("content").GetString()));
    }

    // ------------------------------------------------------------------------------------------
    // Timeouts
    // ------------------------------------------------------------------------------------------

    /// <summary>What HttpClient throws when its own timeout passes: a cancellation nobody asked for.</summary>
    private static TaskCanceledException HttpTimeout() => new("The request timed out.", new TimeoutException());

    [Fact]
    public async Task A_model_that_times_out_before_the_first_update_answers_503()
    {
        _model.Fails(HttpTimeout());

        using var response = await PostAsync("chat", Question, "token");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("took too long", await response.Content.ReadAsStringAsync(_timeout.Token));
    }

    [Fact]
    public async Task A_model_that_times_out_part_way_ends_the_stream_with_an_error()
    {
        _model.Fails(HttpTimeout(), after: "Let me");

        using var answer = await AskAsync("token");
        var updates = await answer.ReadToAsync("error");

        Assert.Equal("Let me", updates[0].GetProperty("content").GetString());
        Assert.Contains("took too long", updates.Last().GetProperty("content").GetString());
    }

    // ------------------------------------------------------------------------------------------
    // What can't be reached: the MCP endpoint, or the model
    // ------------------------------------------------------------------------------------------

    public enum McpFailure { Refused, TimedOut, BadGateway, LostWhileListingTools }

    /// <summary>
    /// Quinn connects to the MCP endpoint and lists its tools before it calls the model.  A failure
    /// there isn't the model's, whatever it is and whichever model Quinn uses: with Ollama, the user
    /// isn't sent to look at Ollama.  No model was called, so there is no usage.
    /// </summary>
    [Theory]
    [InlineData(McpFailure.Refused, false)]
    [InlineData(McpFailure.TimedOut, false)]
    [InlineData(McpFailure.BadGateway, false)]
    [InlineData(McpFailure.LostWhileListingTools, false)]
    [InlineData(McpFailure.Refused, true)]
    [InlineData(McpFailure.TimedOut, true)]
    [InlineData(McpFailure.BadGateway, true)]
    [InlineData(McpFailure.LostWhileListingTools, true)]
    public async Task An_mcp_endpoint_that_cant_be_reached_is_not_blamed_on_the_model(McpFailure failure, bool useClaude)
    {
        _useClaude = useClaude;
        _mcpTokens.Failure = (request, body) => failure switch
        {
            McpFailure.Refused => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused."),
            McpFailure.TimedOut => throw HttpTimeout(),
            McpFailure.BadGateway => new HttpResponseMessage(HttpStatusCode.BadGateway) { RequestMessage = request },
            McpFailure.LostWhileListingTools when body.Contains("tools/list") =>
                throw new HttpRequestException(HttpRequestError.ConnectionError, "The connection was lost."),
            _ => null
        };
        _model.Says("The model was called.");

        using var response = await PostAsync("chat", Question, "token");
        var answer = await response.Content.ReadAsStringAsync(_timeout.Token);

        Assert.True(response.StatusCode == HttpStatusCode.ServiceUnavailable, $"{response.StatusCode}: {answer}");
        Assert.Contains("can't connect to TempHire's data", answer);
        Assert.DoesNotContain("Ollama", answer);

        await _chatEnded.Task.WaitAsync(_timeout.Token);
        using var scope = _agentApp.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<QuinnUsageDbContext>().QuinnUsage.ToListAsync(_timeout.Token));
    }

    [Fact]
    public async Task Ollama_that_cant_be_reached_is_named()
    {
        _model.Fails(new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused."));

        using var response = await PostAsync("chat", Question, "token");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("can't reach Ollama", await response.Content.ReadAsStringAsync(_timeout.Token));
    }

    // ------------------------------------------------------------------------------------------
    // The usage of an answer that was stopped or failed (Claude)
    // ------------------------------------------------------------------------------------------

    private static readonly ModelPrices SonnetPrices = new()
    {
        InputPerMillion = 2m, OutputPerMillion = 10m, CacheReadPerMillion = 0.10m, CacheWritePerMillion = 2.50m
    };

    /// <summary>
    /// The user closes the pane during the first model call, before Claude's client reports its
    /// usage: the input is what Claude reported at the start, the output an estimate.
    /// </summary>
    [Fact]
    public async Task An_answer_stopped_in_its_first_model_call_is_charged_an_estimate()
    {
        _useClaude = true;
        _claude.Stalls(ClaudeResponses.Start(input: 100, cacheWrite: 2000, cacheRead: 3000) + ClaudeResponses.Text(new string('a', 300)));

        await StopAsync();

        var usage = await RecordedAsync();
        Assert.Equal((5100, 3000, 2000, 100), (usage.InputTokens, usage.CacheReadTokens, usage.CacheWriteTokens, usage.OutputTokens));
        // 100 x 2 + 3,000 x 0.10 + 2,000 x 2.50 + 100 x 10 micro-dollars.
        Assert.Equal(6500, usage.CostMicrodollars);
        Assert.Equal(1, usage.Questions);
    }

    /// <summary>The call that finished counts as Claude reported it, the one that was stopped as estimated.</summary>
    [Fact]
    public async Task An_answer_stopped_after_a_tool_call_is_charged_both_model_calls()
    {
        _useClaude = true;
        _claude
            .Completes(ClaudeResponses.Start(input: 1000) + ClaudeResponses.ToolCall("format_phone_number", @"{""number"":""253.555.0147""}")
                       + ClaudeResponses.End("tool_use", output: 40))
            .Stalls(ClaudeResponses.Start(input: 1200) + ClaudeResponses.Text(new string('a', 30)));

        await StopAsync();

        var usage = await RecordedAsync();
        Assert.Equal((2200, 50), (usage.InputTokens, usage.OutputTokens));
        Assert.Equal(1, usage.Questions);
    }

    /// <summary>
    /// The input of a tool call is output too.  Claude's client turns it into content only once it
    /// is complete, so a call stopped before that shows only its text there.
    /// </summary>
    [Fact]
    public async Task An_answer_stopped_while_the_model_writes_a_tool_call_is_charged_for_it()
    {
        _useClaude = true;
        _claude.Stalls(ClaudeResponses.Start(input: 100) + ClaudeResponses.Text(new string('a', 30))
                       + ClaudeResponses.ToolCallDelta("{\"number\":\"" + new string('1', 49)));

        await StopAsync();

        // 30 characters of text and 60 of tool input.
        Assert.Equal((100, 30), await InputAndOutputAsync());
    }

    /// <summary>Claude's own count of the output, once it has sent it, goes before the estimate.</summary>
    [Fact]
    public async Task An_answer_stopped_after_claude_reported_its_output_is_charged_that()
    {
        _useClaude = true;
        _claude.Stalls(ClaudeResponses.Start(input: 100) + ClaudeResponses.Text(new string('a', 300))
                       + ClaudeResponses.Delta("end_turn", output: 77));

        await StopAsync();

        Assert.Equal((100, 77), await InputAndOutputAsync());
    }

    [Fact]
    public async Task An_answer_that_fails_part_way_is_charged_an_estimate()
    {
        _useClaude = true;
        _claude.Breaks(ClaudeResponses.Start(input: 100) + ClaudeResponses.Text(new string('a', 300)));

        using (var answer = await AskAsync("token"))
        {
            await answer.ReadToAsync("error");
        }

        Assert.Equal((100, 100), await InputAndOutputAsync());
    }

    /// <summary>A finished answer is charged what Claude reported, with nothing estimated on top.</summary>
    [Fact]
    public async Task A_finished_answer_is_charged_exactly_what_claude_reported()
    {
        _useClaude = true;
        _claude
            .Completes(ClaudeResponses.Start(input: 1000) + ClaudeResponses.ToolCall("format_phone_number", @"{""number"":""253.555.0147""}")
                       + ClaudeResponses.End("tool_use", output: 40))
            .Completes(ClaudeResponses.Start(input: 1200) + ClaudeResponses.Text(new string('a', 300)) + ClaudeResponses.End("end_turn", output: 9));

        using (var answer = await AskAsync("token"))
        {
            await answer.ReadToAsync("done");
        }

        Assert.Equal((2200, 49), await InputAndOutputAsync());
    }

    /// <summary>Asks, waits until Quinn has read all that Claude sent, and closes the stream, as closing the pane does.</summary>
    private async Task StopAsync()
    {
        using var answer = await AskAsync("token");
        await answer.ReadToAsync("text");
        await _claude.Stalled.WaitAsync(_timeout.Token);
    }

    private async Task<QuinnUsage> RecordedAsync()
    {
        // The usage is recorded before the request ends, also when the client is gone.
        await _chatEnded.Task.WaitAsync(_timeout.Token);
        using var scope = _agentApp.Services.CreateScope();
        return Assert.Single(await scope.ServiceProvider.GetRequiredService<QuinnUsageDbContext>().QuinnUsage.ToListAsync(_timeout.Token));
    }

    private async Task<(long Input, long Output)> InputAndOutputAsync()
    {
        var usage = await RecordedAsync();
        return (usage.InputTokens, usage.OutputTokens);
    }

    // ------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------

    private static readonly object Question = new { messages = new[] { new { role = "user", content = "Please help." } } };

    private static string Type(JsonElement update) => update.GetProperty("type").GetString();

    private static FunctionCallContent Update(Guid resourceId, Guid phoneNumberId, string number) =>
        new(Guid.NewGuid().ToString("N"), "update_staffing_resource_phone_number",
            ToArguments(new { staffingResourceId = resourceId, phoneNumberId, number }));

    private async Task<AnswerStream> AskAsync(string token)
    {
        var response = await PostAsync("chat", Question, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new AnswerStream(response, await response.Content.ReadAsStreamAsync(_timeout.Token), _timeout.Token);
    }

    private async Task<HttpStatusCode> ConfirmAsync(JsonElement question, string token)
    {
        using var response = await PostAsync("answer", new { id = question.GetProperty("id").GetString(), accept = true }, token);
        return response.StatusCode;
    }

    private Task<HttpResponseMessage> PostAsync(string action, object body, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"api/agent/{action}") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _agentApp.GetTestClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _timeout.Token);
    }

    /// <summary>The answer's updates, read as they arrive.</summary>
    private sealed class AnswerStream(HttpResponseMessage response, Stream body, CancellationToken cancellationToken) : IDisposable
    {
        private readonly StreamReader _reader = new(body);

        /// <summary>The next updates, up to and including the first of <paramref name="type"/>.</summary>
        public async Task<List<JsonElement>> ReadToAsync(string type)
        {
            var updates = new List<JsonElement>();
            while (await _reader.ReadLineAsync(cancellationToken) is { } line)
            {
                updates.Add(JsonDocument.Parse(line).RootElement);
                if (Type(updates[^1]) == type)
                {
                    return updates;
                }
            }

            throw new InvalidOperationException($"The stream ended without '{type}': {string.Join(" ", updates)}");
        }

        public void Dispose()
        {
            _reader.Dispose();
            response.Dispose();
        }
    }

    /// <summary>Stands in for the MCP endpoint's token check: an expired token gets a 401, any other is an editor's.</summary>
    private sealed class McpTokens : DelegatingHandler
    {
        public HashSet<string> Expired { get; } = [];

        /// <summary>The tokens of the requests, in order.</summary>
        public List<string> Used { get; } = [];

        /// <summary>Given a request and its body, throws or answers in the endpoint's place; null lets it through.</summary>
        public Func<HttpRequestMessage, string, HttpResponseMessage> Failure { get; set; } = (_, _) => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (Failure(request, body) is { } failed)
            {
                return failed;
            }

            var token = request.Headers.Authorization?.Parameter;
            Used.Add(token);
            if (token is null || Expired.Contains(token))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = request };
            }

            request.Headers.Add(SignedInAs.RoleHeader, TempHireRoles.Editor);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Signs every request to the agent in as Anna, an editor, whatever its token.</summary>
    private sealed class AnnasTokens(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Anna";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [
                    new Claim(Claims.Subject, Anna.ToString()),
                    new Claim(Claims.Name, "anna@harbor.test"),
                    new Claim(Claims.Role, TempHireRoles.Editor),
                    new Claim(HttpCurrentTenant.TenantIdClaim, SaveFixture.Tenant.ToString())
                ],
                SchemeName, Claims.Name, Claims.Role);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }

    /// <summary>The time now, unless the test sets another.</summary>
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset? Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now ?? base.GetUtcNow();
    }

    private sealed class ScriptedClients(IOptions<AgentOptions> options, IChatClient model) : ChatClientFactory(options)
    {
        protected override IChatClient BuildModel() => model;
    }

    /// <summary>A model whose responses are scripted, one per model call.</summary>
    private sealed class ScriptedModel : IChatClient
    {
        private readonly Queue<(AIContent[] Contents, Exception Failure)> _responses = new();

        /// <summary>The system prompt of the last model call.</summary>
        public string SystemPrompt { get; private set; }

        public ScriptedModel Calls(params FunctionCallContent[] calls) => Responds(calls, null);

        public ScriptedModel Says(string text) => Responds([new TextContent(text)], null);

        /// <summary>One response with several contents, such as text and then a tool call, each streamed by itself.</summary>
        public ScriptedModel Responds(params AIContent[] contents) => Responds(contents, null);

        public ScriptedModel Fails(Exception failure, string after = null) =>
            Responds(after is null ? [] : [new TextContent(after)], failure);

        private ScriptedModel Responds(AIContent[] contents, Exception failure)
        {
            _responses.Enqueue((contents, failure));
            return this;
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            SystemPrompt = messages.First(m => m.Role == ChatRole.System).Text;
            var (contents, failure) = _responses.Dequeue();
            foreach (var content in contents)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
            }

            if (failure is not null)
            {
                throw failure;
            }
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Quinn streams.");

        public object GetService(Type serviceType, object serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Claude's streamed HTTP responses, scripted, one per model call, under the real Claude client.
    /// After what it sends, a response ends, stalls until the request is cancelled, or breaks.
    /// </summary>
    private sealed class ClaudeResponses : HttpMessageHandler
    {
        private enum Ending { Complete, Stall, Break }

        private readonly Queue<(string Body, Ending Ending)> _responses = new();
        private readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when everything a stalling response sent has been read, and more is asked for.</summary>
        public Task Stalled => _stalled.Task;

        public IChatClient Client() =>
            new AnthropicClient { ApiKey = "not-a-key", HttpClient = new HttpClient(this) }.AsIChatClient("claude-sonnet-5-5", 4096);

        public ClaudeResponses Completes(string body) => Responds(body, Ending.Complete);

        public ClaudeResponses Stalls(string body) => Responds(body, Ending.Stall);

        public ClaudeResponses Breaks(string body) => Responds(body, Ending.Break);

        private ClaudeResponses Responds(string body, Ending ending)
        {
            _responses.Enqueue((body, ending));
            return this;
        }

        public static string Start(long input, long cacheWrite = 0, long cacheRead = 0) => Event("message_start", new
        {
            type = "message_start",
            message = new
            {
                id = "msg_1", type = "message", role = "assistant", model = "claude-sonnet-5-5", content = Array.Empty<object>(),
                stop_reason = (string)null, stop_sequence = (string)null,
                usage = new { input_tokens = input, cache_creation_input_tokens = cacheWrite, cache_read_input_tokens = cacheRead, output_tokens = 1 }
            }
        });

        public static string Text(string text) =>
            BlockStart(0, new { type = "text", text = "" }) + BlockDelta(0, new { type = "text_delta", text }) + BlockStop(0);

        /// <summary>A complete tool call.</summary>
        public static string ToolCall(string name, string input) =>
            BlockStart(1, new { type = "tool_use", id = "toolu_1", name, input = new { } })
            + BlockDelta(1, new { type = "input_json_delta", partial_json = input }) + BlockStop(1);

        /// <summary>A tool call that is still being written.</summary>
        public static string ToolCallDelta(string input) =>
            BlockStart(1, new { type = "tool_use", id = "toolu_1", name = "format_phone_number", input = new { } })
            + BlockDelta(1, new { type = "input_json_delta", partial_json = input });

        public static string Delta(string stopReason, long output) => Event("message_delta", new
        {
            type = "message_delta", delta = new { stop_reason = stopReason, stop_sequence = (string)null }, usage = new { output_tokens = output }
        });

        public static string End(string stopReason, long output) =>
            Delta(stopReason, output) + Event("message_stop", new { type = "message_stop" });

        private static string BlockStart(int index, object block) =>
            Event("content_block_start", new { type = "content_block_start", index, content_block = block });

        private static string BlockDelta(int index, object delta) =>
            Event("content_block_delta", new { type = "content_block_delta", index, delta });

        private static string BlockStop(int index) => Event("content_block_stop", new { type = "content_block_stop", index });

        private static string Event(string type, object data) => $"event: {type}\ndata: {JsonSerializer.Serialize(data)}\n\n";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (body, ending) = _responses.Dequeue();
            var content = new StreamContent(new ResponseStream(Encoding.UTF8.GetBytes(body), ending, _stalled));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
        }

        private sealed class ResponseStream(byte[] body, Ending ending, TaskCompletionSource stalled) : Stream
        {
            private int _position;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var count = Math.Min(buffer.Length, body.Length - _position);
                if (count > 0)
                {
                    body.AsMemory(_position, count).CopyTo(buffer);
                    _position += count;
                    return count;
                }

                if (ending == Ending.Break)
                {
                    throw new IOException("The connection was lost.");
                }

                if (ending == Ending.Stall)
                {
                    stalled.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return 0;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read it asynchronously.");

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
