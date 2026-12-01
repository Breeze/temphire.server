using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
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
/// Only the model is a stand-in, which answers what the test scripts.
/// </summary>
public sealed class QuinnAgentTests : EditingToolsTestHost
{
    private static readonly Guid Anna = Guid.NewGuid();

    private readonly SqliteConnection _usage = new("DataSource=:memory:");
    private readonly ScriptedModel _model = new();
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

        // Quinn as Program.cs sets it up, with the scripted model, and the MCP server under its HTTP client.
        builder.Services.AddSingleton<ChatClientFactory>(s => new ScriptedClients(s.GetRequiredService<IOptions<AgentOptions>>(), _model));
        builder.Services.AddScoped<QuinnAgent>();
        builder.Services.AddSingleton<QuinnQuestions>();
        _mcpTokens.InnerHandler = _app.GetTestServer().CreateHandler();
        builder.Services.AddHttpClient(nameof(QuinnAgent)).ConfigurePrimaryHttpMessageHandler(() => _mcpTokens);

        _agentApp = builder.Build();
        using (var scope = _agentApp.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<QuinnUsageDbContext>().Database.EnsureCreated();
        }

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
        var second = SaveFixture.Phone(resource.Id);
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

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.Authorization?.Parameter;
            Used.Add(token);
            if (token is null || Expired.Contains(token))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = request });
            }

            request.Headers.Add(SignedInAs.RoleHeader, TempHireRoles.Editor);
            return base.SendAsync(request, cancellationToken);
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

    private sealed class ScriptedClients(IOptions<AgentOptions> options, IChatClient model) : ChatClientFactory(options)
    {
        protected override IChatClient BuildModel() => model;
    }

    /// <summary>A model whose responses are scripted, one per model call.</summary>
    private sealed class ScriptedModel : IChatClient
    {
        private readonly Queue<(AIContent[] Contents, Exception Failure)> _responses = new();

        public ScriptedModel Calls(params FunctionCallContent[] calls) => Responds(calls, null);

        public ScriptedModel Says(string text) => Responds([new TextContent(text)], null);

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
            var (contents, failure) = _responses.Dequeue();
            if (contents.Length > 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [.. contents]);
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
}
