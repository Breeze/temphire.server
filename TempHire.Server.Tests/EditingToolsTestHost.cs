using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IdeaBlade.Validation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TempHire.Model;
using TempHire.Model.Identity;
using TempHire.Server.Addresses;
using TempHire.Server.Auth;
using TempHire.Server.FreeTextSearch;
using TempHire.Server.Mcp;
using TempHire.Server.Validation;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TempHire.Server.Tests;

/// <summary>
/// The MCP server the editing tools' tests call (<see cref="AddressUpdateToolsTests"/>,
/// <see cref="PhoneNumberUpdateToolsTests"/>): an MCP client over HTTP, against the stateless MCP
/// server with TempHire's tools and access rules, and a stand-in for the user, who answers the
/// tools' questions (elicitation).  Photon is a stand-in too.
///
/// <para>
/// Through a real client and server because the questions travel as multi round-trip requests:
/// the tool answers its first call with the question, and the client calls again with the user's
/// answer.  Only the whole round trip shows that a change waits for the user, and that their
/// answer reaches the tool.
/// </para>
/// </summary>
public abstract class EditingToolsTestHost : IAsyncLifetime
{
    protected readonly SaveFixture _db = new();
    protected readonly FakePhoton _photon = new();
    protected WebApplication _app;

    /// <summary>The questions the user was asked, in order.</summary>
    protected readonly List<ElicitRequestParams> _asked = [];

    /// <summary>How the user answers each question.</summary>
    protected Func<ElicitRequestParams, ElicitResult> _user = _ => throw new InvalidOperationException("The user was asked nothing in this test.");

    public virtual async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddScoped(_ => _db.NewContext());
        var metadata = new ValidationMetadataFile(Path.Combine(AppContext.BaseDirectory, "validation.metadata.json"));
        builder.Services.AddIdeaBladeValidation(v => v.AddMetadataJson(metadata.Json).AddDataAnnotations("breeze").AddTempHireExpressionFunctions());
        // The address suggestions as the app sets them up, with Photon's stand-in underneath.
        builder.Services.AddPhotonAddressSuggestions(builder.Configuration).ConfigurePrimaryHttpMessageHandler(() => _photon);
        builder.Services.AddDataProtection();
        builder.Services.AddAuthentication(SignedInAs.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SignedInAs>(SignedInAs.SchemeName, null);
        builder.Services.AddAuthorization(o => o.AddTempHirePolicies());

        // The MCP server as Program.cs sets it up.
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<ChosenPeople>();
        // The editing tools never search the free text; a stand-in for the search Program.cs picks.
        builder.Services.AddScoped<IStaffingResourceFreeTextSearch, FakeStaffingResourceFreeTextSearch>();
        builder.Services.AddMcpServer()
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<StaffingResourceTools>()
            .WithTools<StaffingResourceChoiceTools>()
            .WithTools<AddressUpdateTools>()
            .WithTools<PhoneNumberUpdateTools>()
            .WithTempHireAccessRules();

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapMcp("/mcp").RequireAuthorization();
        await _app.StartAsync();
    }

    public virtual async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        _db.Dispose();
    }

    protected ElicitResult Choose(ElicitRequestParams question, string value) => new()
    {
        Action = "accept",
        Content = new Dictionary<string, JsonElement> { [question.RequestedSchema.Properties.Keys.Single()] = JsonSerializer.SerializeToElement(value) }
    };

    protected static IList<ElicitRequestParams.EnumSchemaOption> Choices(ElicitRequestParams question) =>
        ((ElicitRequestParams.TitledSingleSelectEnumSchema)question.RequestedSchema.Properties.Values.Single()).OneOf;

    /// <summary>Calls a tool as an editor and returns its JSON result.</summary>
    protected async Task<JsonElement> CallAsync(string tool, object arguments)
    {
        await using var client = await ConnectAsync(TempHireRoles.Editor);
        var result = await client.CallToolAsync(tool, ToArguments(arguments));
        Assert.True(result.IsError != true, (result.Content.FirstOrDefault() as TextContentBlock)?.Text);
        return JsonDocument.Parse(((TextContentBlock)result.Content[0]).Text).RootElement;
    }

    protected static Dictionary<string, object> ToArguments(object arguments) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(arguments))!
            .ToDictionary(p => p.Key, p => (object)p.Value);

    protected async Task<McpClient> ConnectAsync(string role)
    {
        var http = _app.GetTestClient();
        http.DefaultRequestHeaders.Add(SignedInAs.RoleHeader, role);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "mcp") }, http, NullLoggerFactory.Instance);

        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (question, _) =>
                {
                    _asked.Add(question!);
                    return ValueTask.FromResult(_user(question!));
                }
            }
        });
    }

    protected static string Photon(params (string Number, string Street, string City, string State, string Zip)[] addresses) =>
        JsonSerializer.Serialize(new
        {
            type = "FeatureCollection",
            features = addresses.Select(a => new
            {
                properties = new Dictionary<string, string>
                {
                    ["type"] = string.IsNullOrEmpty(a.Number) ? "street" : "house",
                    ["housenumber"] = string.IsNullOrEmpty(a.Number) ? null : a.Number,
                    ["street"] = string.IsNullOrEmpty(a.Number) ? null : a.Street,
                    ["name"] = string.IsNullOrEmpty(a.Number) ? a.Street : null,
                    ["city"] = a.City,
                    ["state"] = a.State,
                    ["postcode"] = a.Zip,
                    ["countrycode"] = "US"
                }.Where(p => p.Value is not null).ToDictionary()
            })
        });

    protected sealed class FakePhoton : HttpMessageHandler
    {
        public string Answer { get; set; } = """{"type":"FeatureCollection","features":[]}""";

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Answer) });
    }

    /// <summary>Signs every request in as anna@harbor.test, in the role its header names.</summary>
    protected sealed class SignedInAs(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";
        public const string RoleHeader = "X-Test-Role";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(SchemeName, Claims.Name, Claims.Role);
            identity.AddClaim(new Claim(Claims.Subject, "anna"));
            identity.AddClaim(new Claim(Claims.Name, "anna@harbor.test"));
            identity.AddClaim(new Claim(Claims.Role, Request.Headers[RoleHeader].ToString()));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
