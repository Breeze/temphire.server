using Breeze.AspNetCore;
using Breeze.Core;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation.AspNetCore;
using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using TempHire.Server.Controllers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using TempHire.Model;
using TempHire.Model.Identity;
using Microsoft.Extensions.Options;
using TempHire.Server.Addresses;
using TempHire.Server.Agent;
using TempHire.Server.Agent.Usage;
using TempHire.Server.Auth;
using TempHire.Server.FreeTextSearch;
using TempHire.Server.Mcp;
using TempHire.Server.Persistence;
using TempHire.Server.Swagger;
using TempHire.Server.Validation;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------------------------
// The client's settings
//
// Each TempHire client has this repository as a submodule in its server/ folder, and sets what
// differs for it - the server's URL, its databases, its dev server's origin - in
// server.appsettings.json in its own root, next to server/.  They override appsettings.json and
// the launch profile's URL; the command line still has the last word.
// ---------------------------------------------------------------------------------------------
builder.Configuration
    .AddJsonFile(
        Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", "server.appsettings.json")),
        optional: true)
    .AddCommandLine(args);

// ---------------------------------------------------------------------------------------------
// MVC + Breeze serialization
//
// Breeze speaks Json.NET, not System.Text.Json: it relies on $id / $ref reference handling and on
// $type to identify entities inside a payload.  JsonSerializationFns.UpdateWithDefaults applies the
// settings Breeze needs.  Property names are left in PascalCase on the wire and converted by the
// client's NamingConvention.camelCase - this is exactly how the Breeze samples are wired.
// ---------------------------------------------------------------------------------------------
// With views: the authorization server's sign-in and consent pages (Views/) are MVC views.
builder.Services.AddControllersWithViews()
    .AddNewtonsoftJson(opt =>
    {
        var ss = JsonSerializationFns.UpdateWithDefaults(opt.SerializerSettings);
        if (ss.ContractResolver is DefaultContractResolver resolver)
        {
            resolver.NamingStrategy = null;
        }
    })
    // Turns server-side exceptions - including the EntityErrorsException our persistence manager
    // throws for validation failures - into the error shape the Breeze client understands.  A save
    // the user may not make answers 403: one by a user who is not an editor, or one that touches
    // another tenant's row (TenantAccessException).  Both are UnauthorizedAccessExceptions.  Null
    // leaves the status to Breeze: 400 for a save bundle that can't be read (a date that isn't a date,
    // Breeze's UnreadableSaveBundleException), 500 for anything else.
    .AddMvcOptions(o => o.Filters.Add(new GlobalExceptionFilter
    {
        StatusCodeForException = e => e.GetBaseException() is UnauthorizedAccessException ? HttpStatusCode.Forbidden : null
    }))
    // What a client-composed query may cost, for every Breeze query: at most 1000 rows, and expands
    // two levels deep.  Controllers and actions that need less say so themselves; see BreezeQueryLimits.
    .AddMvcOptions(o => BreezeQueryLimits.AddTo(o));

// ---------------------------------------------------------------------------------------------
// Data stores
//
// Two databases, as the original had two SQL Compact files (TempHire.sdf and
// TempHire.Security.sdf): the staffing data, and the users, now kept by ASP.NET Core Identity.
// ---------------------------------------------------------------------------------------------
builder.Services.AddDbContext<TempHireDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("TempHire")));

// The identity database also holds OpenIddict's tables: the registered clients, the users' consents
// and the tokens it has issued.
builder.Services.AddDbContext<TempHireIdentityDbContext>(options => options
    .UseSqlServer(builder.Configuration.GetConnectionString("TempHireIdentity"))
    .UseOpenIddict<Guid>());

// Quinn's token usage: a context of its own, apart from the business model Breeze publishes, with
// its tables in the business database and its own migrations history.  See QuinnUsageDbContext.
builder.Services.AddDbContext<QuinnUsageDbContext>(options => options
    .UseSqlServer(
        builder.Configuration.GetConnectionString("TempHire"),
        sql => sql.MigrationsHistoryTable(QuinnUsageDbContext.MigrationsHistoryTable)));

// Multi-tenancy: TempHireDbContext asks this for the current tenant, which comes from the
// tenant_id claim in the access token.  See HttpCurrentTenant and TempHireDbContext.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentTenant, HttpCurrentTenant>();

// ---------------------------------------------------------------------------------------------
// Users - ASP.NET Core Identity
//
// Identity keeps the users and checks their passwords (SignInController); only Identity's core
// services are added, because the sign-in cookie and the tokens are set up below.  A sign-in, by
// password or later through an external provider such as Microsoft Entra ID, ends the same way:
// TokenClaims picks the company and roles that go into the token.
// ---------------------------------------------------------------------------------------------
builder.Services
    .AddIdentityCore<TempHireUser>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
    })
    .AddRoles<IdentityRole<Guid>>()
    .AddEntityFrameworkStores<TempHireIdentityDbContext>()
    .AddSignInManager();

builder.Services.AddScoped<TenantResolver>();
builder.Services.AddScoped<TokenClaims>();

// ---------------------------------------------------------------------------------------------
// Validation - IdeaBlade.Validation
//
// The rules beyond the entities' data annotations: a staffing resource keeps an address and a phone
// number, an address has a state, a rate is not negative.  They are written once, as validation
// metadata (Validation/validation.metadata.json).  The server checks them on every save
// (TempHirePersistenceManager) and serves them to the client (ValidationController), which checks
// them as the user edits and before it saves.
// ---------------------------------------------------------------------------------------------
var validationMetadata = new ValidationMetadataFile(builder.Environment);
builder.Services.AddSingleton(validationMetadata);
// The metadata's global `breeze` validator is, on the client, Breeze's own rules; those are built
// from the entities' data annotations, so on the server `breeze` runs the data annotations.
builder.Services.AddIdeaBladeValidation(v => v
    .AddMetadataJson(validationMetadata.Json)
    .AddDataAnnotations("breeze")
    .AddTempHireExpressionFunctions());

// ---------------------------------------------------------------------------------------------
// OAuth 2.1 - the replacement for the DevForce login session
//
// The server is its own authorization server, built with OpenIddict.  Every client signs the user
// in the same way, with the Authorization Code flow and PKCE: the client app, Claude Code, any
// MCP client.  The user enters the password on the server's sign-in page (SignInController), never
// in a client; the client gets an access token and a refresh token.
//
//   connect/authorize   sign in, consent, code     AuthorizationController.Authorize
//   connect/token       code or refresh -> tokens  AuthorizationController.Exchange
//   connect/logout      sign out                   AuthorizationController.Logout
//   connect/register    MCP clients register       ClientRegistrationController
//   .well-known/...     metadata, keys             OpenIddict itself
//
// See OAuthSettings for the two resources (the API, the MCP endpoint) a token can be for.
// ---------------------------------------------------------------------------------------------
var oauth = new OAuthSettings(builder.Configuration);
builder.Services.AddSingleton(oauth);

builder.Services.AddOpenIddict()
    .AddCore(options => options
        .UseEntityFrameworkCore()
        .UseDbContext<TempHireIdentityDbContext>()
        .ReplaceDefaultEntities<Guid>())
    .AddServer(options =>
    {
        options
            .SetAuthorizationEndpointUris("connect/authorize")
            .SetTokenEndpointUris("connect/token")
            .SetEndSessionEndpointUris("connect/logout");

        options
            .AllowAuthorizationCodeFlow()
            .AllowRefreshTokenFlow()
            .RequireProofKeyForCodeExchange();

        // OAuth 2.1 allows only S256; OpenIddict would also accept the "plain" method.
        options.Configure(server => server.CodeChallengeMethods.Remove(OpenIddictConstants.CodeChallengeMethods.Plain));

        options.RegisterScopes(OAuthSettings.StaffingScope, OpenIddictConstants.Scopes.OfflineAccess);

        // RFC 8707: the resources a client may name, and so the audiences a token can have.
        options.RegisterResources([.. oauth.AllResources]);

        // Short-lived access tokens, as the MCP specification asks; the clients renew them with the
        // refresh token, which OpenIddict rotates at each use.
        options.SetAccessTokenLifetime(TimeSpan.FromMinutes(30));

        if (builder.Environment.IsDevelopment())
        {
            // Signing and encryption keys: development certificates, created in the current user's
            // certificate store on first run.
            options
                .AddDevelopmentEncryptionCertificate()
                .AddDevelopmentSigningCertificate();
        }
        else
        {
            // Anywhere else, PFX files named in configuration (OAuth:SigningCertificate and
            // OAuth:EncryptionCertificate): the same keys on every instance and after every restart.
            options
                .AddEncryptionCertificate(OAuthCertificates.Load(builder.Configuration, OAuthCertificates.Encryption))
                .AddSigningCertificate(OAuthCertificates.Load(builder.Configuration, OAuthCertificates.Signing));
        }

        // Plain signed JWTs rather than encrypted ones, so a token can be read at jwt.io while
        // learning how this works.  They carry nothing secret: the user's name, company and roles.
        options.DisableAccessTokenEncryption();

        var aspNetCore = options.UseAspNetCore()
            .EnableAuthorizationEndpointPassthrough()
            .EnableTokenEndpointPassthrough()
            .EnableEndSessionEndpointPassthrough();

        if (builder.Environment.IsDevelopment())
        {
            // OAuth requires HTTPS; the development profile also serves plain HTTP on localhost.
            aspNetCore.DisableTransportSecurityRequirement();
        }

        // RFC 7591: tell clients where to register.  OpenIddict 7 has no registration endpoint of
        // its own, so it doesn't advertise one; ClientRegistrationController is TempHire's.
        options.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(handler =>
            handler.UseInlineHandler(context =>
            {
                context.Metadata["registration_endpoint"] = new Uri(context.BaseUri!, ClientRegistrationController.Path).AbsoluteUri;
                return default;
            }));
    })
    .AddValidation(options =>
    {
        // The API and the MCP endpoint check the tokens this same server issues.
        options.UseLocalServer();
        options.UseAspNetCore();
    });

// Three ways in: an access token (every API and MCP request), the sign-in cookie (the authorization
// server's own pages only), and the MCP scheme, which only answers a request without a valid token
// at /mcp, pointing the client at the resource metadata (RFC 9728) so it can find the authorization
// server.  A policy scheme picks between them.
const string DefaultScheme = "TempHire";
builder.Services
    .AddAuthentication(DefaultScheme)
    .AddPolicyScheme(DefaultScheme, "Access token, or MCP discovery", options =>
    {
        options.ForwardAuthenticate = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
        options.ForwardForbid = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
        options.ForwardDefaultSelector = context => context.Request.Path.StartsWithSegments(OAuthSettings.McpPath)
            ? McpAuthenticationDefaults.AuthenticationScheme
            : OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
    })
    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
    {
        options.LoginPath = "/account/login";
        options.Cookie.Name = "TempHire.SignIn";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
    })
    .AddMcp(options =>
    {
        // RFC 9728, served at /.well-known/oauth-protected-resource.  Built per request, because
        // the resource is named by the origin the client used.
        options.Events.OnResourceMetadataRequest = context =>
        {
            var origin = OAuthSettings.OriginOf(context.Request);
            context.ResourceMetadata = new ProtectedResourceMetadata
            {
                Resource = OAuthSettings.McpResource(origin),
                ResourceName = "TempHire",
                // Exactly the issuer OpenIddict announces (with the trailing slash), which clients
                // may compare with the one in the authorization server's metadata.
                AuthorizationServers = [origin + "/"],
                ScopesSupported = [OAuthSettings.StaffingScope, OpenIddictConstants.Scopes.OfflineAccess]
            };
            return Task.CompletedTask;
        };
    });

// Who may call what: see TempHirePolicies.  Deny by default - an endpoint without [Authorize] or
// [AllowAnonymous] still needs a signed-in user.
builder.Services.AddAuthorization(options => options.AddTempHirePolicies());

// Dynamic client registration is open to anyone, so it is rate limited per IP address.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(ClientRegistrationController.RateLimitPolicy, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

// ---------------------------------------------------------------------------------------------
// MCP server - the staffing data as tools for an AI agent (Quinn, or any MCP client)
//
// Served at /mcp over the streamable HTTP transport, as an OAuth-protected resource: it accepts
// access tokens issued for it (AudienceCheck), and answers a request without one with a 401 that
// points the client at the resource metadata, from where an MCP client such as Claude Code finds
// the authorization server, registers, and signs the user in.  Stateless: each request carries
// everything, including the caller's token, and gets fresh tool instances with that request's
// tenant-filtered TempHireDbContext.  That holds for the address update too: when a tool asks the
// user something (elicitation), it answers the call with the question, and the client calls again
// with the answer (multi round-trip requests, the 2026-07-28 protocol revision).
// ---------------------------------------------------------------------------------------------
// Tool results reach the model as JSON text.  Relaxed escaping keeps them readable ("C++",
// "Müller") instead of the default +, ü and " escapes, which cost tokens and
// confuse small local models.
var mcpToolJson = new System.Text.Json.JsonSerializerOptions(ModelContextProtocol.McpJsonUtilities.DefaultOptions)
{
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};

// How the free text is searched: by keyword (the default, for LocalDB) or with SQL Server Full-Text
// Search.  See FreeTextSearchOptions.  The choice is made here, not in the tools: each entity's search
// is registered by its interface, and its tool is given whichever the configuration asks for.  So far
// one, IStaffingResourceFreeTextSearch, for staffing_resource_free_text_search (the summaries and job
// descriptions).  Decided per scope from the options, so a configuration a test host sets is honoured.
builder.Services.Configure<FreeTextSearchOptions>(builder.Configuration.GetSection(FreeTextSearchOptions.SectionName));
builder.Services.AddScoped<IStaffingResourceFreeTextSearch>(services =>
    services.GetRequiredService<IOptions<FreeTextSearchOptions>>().Value.UseFullTextSearch
        ? ActivatorUtilities.CreateInstance<StaffingResourceFullTextSearch>(services)
        : ActivatorUtilities.CreateInstance<StaffingResourceKeywordSearch>(services));

// Whom the user picked for a name, so a change that takes two messages doesn't ask twice: see ChosenPeople.
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ChosenPeople>();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new() { Name = "TempHire", Version = "1.0.0" };
        options.ServerInstructions =
            "Staffing data of the signed-in user's company: staffing resources with their " +
            "addresses, phone numbers, rates (US dollars), skills and work history.  Read-only, except " +
            "that an editor can change an existing address or phone number of a staffing resource: first " +
            "staffing_resource_choose, then three steps: complete_address, staffing_resource_choose_address, " +
            "staffing_resource_update_address; format_phone_number, staffing_resource_choose_phone_number, " +
            "staffing_resource_update_phone_number.  The " +
            "user picks and confirms in the client (elicitation); nothing changes without their confirmation.";
    })
    .WithHttpTransport(options => options.Stateless = true)
    // One tool class per entity, each tool's name starting with the entity (staffing_resource_...):
    // MCP has no groups of tools, so the prefix is what scopes them.
    .WithTools<StaffingResourceTools>(mcpToolJson)
    // The address and phone number updates, for editors: the person first (StaffingResourceChoiceTools),
    // then AddressUpdateTools or PhoneNumberUpdateTools.
    .WithTools<StaffingResourceChoiceTools>(mcpToolJson)
    .WithTools<AddressUpdateTools>(mcpToolJson)
    .WithTools<PhoneNumberUpdateTools>(mcpToolJson)
    // Who may use which tool: readers and editors read, only editors change an address or phone number.
    .WithTempHireAccessRules();

// ---------------------------------------------------------------------------------------------
// Quinn, the agent - see AgentController.  Ollama or Claude, per the Agent section of appsettings.
// ---------------------------------------------------------------------------------------------
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.SectionName));
builder.Services.AddSingleton<ChatClientFactory>();
builder.Services.AddScoped<QuinnAgent>();
// The clock for a question's time (budgets, and the user's date); the tests set their own.
builder.Services.AddSingleton(TimeProvider.System);
// The questions tools ask the user through Quinn, waiting for an answer: see QuinnQuestions.
builder.Services.AddSingleton<QuinnQuestions>();
builder.Services.AddHttpClient(nameof(QuinnAgent));

// Quinn's token quotas, per user and per company (Agent:Quotas), and the usage they are checked against.
builder.Services.AddScoped<QuinnUsageStore>();

// ---------------------------------------------------------------------------------------------
// Address completion - see AddressController.  Photon, per the AddressSuggestions section.
// ---------------------------------------------------------------------------------------------
// The options, the answers' cache, and the HTTP client with its timeout and circuit breaker.
builder.Services.AddPhotonAddressSuggestions(builder.Configuration);

// ---------------------------------------------------------------------------------------------
// CORS - the client's dev server runs on a different origin (localhost:4200 for Angular)
// ---------------------------------------------------------------------------------------------
const string DevCorsPolicy = "ClientDevServer";
builder.Services.AddCors(options =>
    options.AddPolicy(DevCorsPolicy, policy => policy
        .WithOrigins(
            builder.Configuration.GetSection("AllowedClientOrigins").Get<string[]>()
            ?? ["http://localhost:4200", "https://localhost:4200"])
        .AllowAnyHeader()
        .AllowAnyMethod()));

// ---------------------------------------------------------------------------------------------
// Swagger - the API's OpenAPI description and Swagger UI, in development only (see SwaggerSetup)
// ---------------------------------------------------------------------------------------------
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddTempHireSwagger();
}

var app = builder.Build();

// Breeze 8 no longer puts the server stack trace in error responses by default; keep it in
// development, where it helps, and leave it out everywhere else.
Breeze.Persistence.BreezeConfig.Instance.IncludeStackTraceInErrors = app.Environment.IsDevelopment();

// ---------------------------------------------------------------------------------------------
// Metadata export:  dotnet run -- --export-metadata <file>
//
// Writes the same Breeze metadata the `Metadata` endpoint serves, then exits without starting the
// web server.  The client checks this file in and generates its entity classes from it (see
// `npm run model` in the client), so the generator needs neither a running server nor a login.
// The metadata comes from the EF Core model alone; no database connection is opened.
// ---------------------------------------------------------------------------------------------
var exportIndex = Array.IndexOf(args, "--export-metadata");
if (exportIndex >= 0)
{
    if (exportIndex + 1 >= args.Length)
    {
        throw new ArgumentException("--export-metadata needs a file path.");
    }

    var path = Path.GetFullPath(args[exportIndex + 1]);
    using var scope = app.Services.CreateScope();
    var context = scope.ServiceProvider.GetRequiredService<TempHireDbContext>();
    var validation = scope.ServiceProvider.GetRequiredService<IdeaBlade.Validation.ValidationService>();
    var metadata = new TempHirePersistenceManager(context, new ClaimsPrincipal(), validation).Metadata();

    // Indented, so that a schema change shows up as a readable diff in review.
    File.WriteAllText(path, JToken.Parse(metadata).ToString(Formatting.Indented) + Environment.NewLine);
    Console.WriteLine($"Breeze metadata written to {path}");
    return;
}

// ---------------------------------------------------------------------------------------------
// Schema migration and seeding, on startup.
//
// Applies any pending EF Core migrations, creates the full-text indexes if Quinn's free-text search
// uses Full-Text Search (FreeTextSearch:UseFullTextSearch), then seeds empty databases: the replacement for Punch's
// ISampleDataProvider / "fake store", which populated an in-memory DevForce EntityManager.  Migrating
// on startup is a convenience for this sample, not how a production app should do it; see
// DatabaseSetup and the README.
// ---------------------------------------------------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<TempHireDbContext>();
    var identityContext = scope.ServiceProvider.GetRequiredService<TempHireIdentityDbContext>();
    var fullTextSearch = scope.ServiceProvider.GetRequiredService<IOptions<FreeTextSearchOptions>>().Value.UseFullTextSearch;
    DatabaseSetup.Prepare(context, identityContext, fullTextSearch, app.Logger);

    // Quinn's usage tables, in the business database, after DatabaseSetup has created it.
    scope.ServiceProvider.GetRequiredService<QuinnUsageDbContext>().Database.Migrate();

    // The client app's registration, kept in step with the configuration.
    await OAuthClients.RegisterSpaAsync(scope.ServiceProvider);

    // Swagger UI's registration, likewise; in development only, like Swagger UI itself.
    if (app.Environment.IsDevelopment())
    {
        await OAuthClients.RegisterSwaggerUiAsync(scope.ServiceProvider);
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

// Serve the production client build when it has been copied into wwwroot (see `npm run build` in
// the client project).  Harmless when wwwroot is empty.  Before routing and authorization: the
// app's own files are public - it signs the user in once it is running - and the fallback policy
// (TempHirePolicies) would otherwise ask for a signed-in user for every script and stylesheet.
app.UseDefaultFiles();
app.UseStaticFiles();

// Swagger UI at /swagger, also before routing and authorization: see SwaggerSetup.
if (app.Environment.IsDevelopment())
{
    app.UseTempHireSwagger();
}

app.UseRouting();
app.UseCors(DevCorsPolicy);
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<AudienceCheck>();
app.UseAuthorization();

app.MapControllers();

// The MCP endpoint.  RequireAuthorization: no valid access token for the MCP endpoint, no tools
// (401).  Any signed-in user may connect; McpAccessRules checks the role for each call.
app.MapMcp("/mcp").RequireAuthorization();

// Anything else is the client app - except the server's own paths, which answer 404 when nothing
// is there.  OAuth clients probe several metadata addresses in turn (RFC 8414, OpenID Connect,
// RFC 9728) and move on at a 404; handed index.html instead, they would give up.  Both are open
// to anonymous callers: a 404 says nothing, and the app has to load before it can sign in.
foreach (var serverPath in new[] { "/.well-known", "/connect", "/api", "/mcp" })
{
    app.Map(serverPath + "/{**rest}", () => Results.NotFound()).AllowAnonymous();
}

// In development the server's own root goes straight to Swagger UI: the client apps run on their
// dev servers there.  A client build copied into wwwroot still wins - UseDefaultFiles above serves
// its index.html at / before routing gets here.
if (app.Environment.IsDevelopment())
{
    app.MapGet("/", () => Results.Redirect("/" + SwaggerSetup.RoutePrefix)).AllowAnonymous().ExcludeFromDescription();
}

app.MapFallbackToFile("index.html").AllowAnonymous();

app.Run();

