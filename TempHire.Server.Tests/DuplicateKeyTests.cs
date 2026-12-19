using System.Net;
using System.Text;
using Breeze.Core;
using Breeze.Persistence;
using IdeaBlade.Validation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using TempHire.Model;
using TempHire.Server.Auth;
using TempHire.Server.Controllers;
using TempHire.Server.Validation;
using Xunit;
using static TempHire.Server.Tests.BreezeQueryLimitsTests;

namespace TempHire.Server.Tests;

/// <summary>
/// Adding a record that is already stored, as a client does that sends the same save twice, because
/// it never got the first one's response for example: a conflict (409) on that record, in words that
/// don't come from the database.  It is not a concurrency conflict: no record was changed by both.
/// </summary>
public sealed class DuplicateKeyTests(SqlServerDatabase sqlServer) : IClassFixture<SqlServerDatabase>, IDisposable
{
    private readonly SaveFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task SendingTheSameSaveTwiceIsAConflict()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var skill = SaveFixture.Skill(resource.Id, "SQL");
        await _db.SaveAsync(new SaveBundle().Add(skill).Build());

        var conflict = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(skill).Build()));

        AssertDuplicate(conflict, skill);
        Assert.Equal(1, _db.Load<Skill>(skill.Id).RowVersion);
    }

    /// <summary>The same on SQL Server, where the save's transaction has to survive the refused INSERT.</summary>
    [SqlServerFact]
    public async Task SendingTheSameSaveTwiceIsAConflictOnSqlServer()
    {
        var tenant = sqlServer.NewTenant();
        var resource = SaveFixture.Resource();
        resource.TenantId = tenant;
        var skill = SaveFixture.Skill(resource.Id, "SQL");
        using (var db = sqlServer.NewContext(tenant))
        {
            var (address, phone) = (SaveFixture.Address(resource.Id), SaveFixture.Phone(resource.Id));
            var type = new AddressType { Id = Guid.NewGuid(), Name = $"{tenant:N}", DisplayName = $"{tenant:N}" };
            var phoneType = new PhoneNumberType { Id = Guid.NewGuid(), Name = $"{tenant:N}" };
            var state = new State { Id = Guid.NewGuid(), Name = $"{tenant:N}", ShortName = "ZZ" };
            (address.TenantId, phone.TenantId) = (tenant, tenant);
            (address.AddressTypeId, address.StateId, phone.PhoneNumberTypeId) = (type.Id, state.Id, phoneType.Id);
            db.AddRange(type, phoneType, state, resource, address, phone);
            await db.SaveChangesAsync();
        }
        async Task Save()
        {
            using var db = sqlServer.NewContext(tenant);
            await _db.SaveAsync(db, new SaveBundle().Add(skill).Build());
        }
        await Save();

        AssertDuplicate(await Assert.ThrowsAsync<EntityErrorsException>(Save), skill);
    }

    /// <summary>The response itself: the save endpoint with the filter Program.cs registers.</summary>
    [Fact]
    public async Task TheSecondResponseSaysSoWithoutTheDatabasesText()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var skill = SaveFixture.Skill(resource.Id, "SQL");
        var bundle = new SaveBundle().Add(skill).Build().ToString();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(ResourceMgtController).Assembly)
            .AddNewtonsoftJson(o => JsonSerializationFns.UpdateWithDefaults(o.SerializerSettings))
            .AddMvcOptions(o => o.Filters.Add<ApiExceptionFilter>());
        builder.Services.AddScoped(_ => _db.NewContext());
        var metadata = new ValidationMetadataFile(Path.Combine(AppContext.BaseDirectory, "validation.metadata.json"));
        builder.Services.AddIdeaBladeValidation(v => v.AddMetadataJson(metadata.Json).AddDataAnnotations("breeze").AddTempHireExpressionFunctions());
        builder.Services.AddAuthentication(SignedInEditor.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SignedInEditor>(SignedInEditor.SchemeName, null);
        builder.Services.AddAuthorization(o => o.AddTempHirePolicies());
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = app.GetTestClient();
        Task<HttpResponseMessage> Send() =>
            client.PostAsync("/api/ResourceMgt/SaveChanges", new StringContent(bundle, Encoding.UTF8, "application/json"));

        using var first = await Send();
        using var second = await Send();

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict), (first.StatusCode, second.StatusCode));
        var problem = JObject.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal("https://breeze.github.io/problems/entity-errors", (string)problem["type"]);
        Assert.Equal("This record already exists.", (string)problem["detail"]);
        Assert.DoesNotContain("constraint", problem.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OnlyTheRecordThatIsStoredGetsTheErrorAndNothingIsSaved()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var (stored, added) = (SaveFixture.Skill(resource.Id, "SQL"), SaveFixture.Skill(resource.Id, "C#"));
        _db.Store(stored);

        var conflict = await Assert.ThrowsAsync<EntityErrorsException>(() =>
            _db.SaveAsync(new SaveBundle().Add(added).Add(stored).Build()));

        AssertDuplicate(conflict, stored);
        Assert.Null(_db.Load<Skill>(added.Id));
    }

    /// <summary>Another company's record is found too, though the tenant's queries never return it.</summary>
    [Fact]
    public async Task AnIdAnotherCompanyUsesIsAConflictToo()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var otherTenant = Guid.NewGuid();
        _db.Store(new Tenant { Id = otherTenant, Name = "Other", EmailDomain = "other.test" });
        var theirResource = SaveFixture.Resource();
        theirResource.TenantId = otherTenant;
        var theirs = SaveFixture.Skill(theirResource.Id, "Java");
        theirs.TenantId = otherTenant;
        _db.StoreFor(otherTenant, theirResource, theirs);

        var mine = SaveFixture.Skill(resource.Id, "SQL");
        mine.Id = theirs.Id;
        var conflict = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(mine).Build()));

        AssertDuplicate(conflict, mine);
        Assert.DoesNotContain("Java", conflict.Message);
    }

    private static void AssertDuplicate(EntityErrorsException conflict, Skill skill)
    {
        Assert.IsNotType<ConcurrencyErrorsException>(conflict);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("This record already exists.", conflict.Message);
        var error = Assert.Single(conflict.EntityErrors);
        Assert.Equal(("DuplicateKeyError", typeof(Skill).FullName, conflict.Message), (error.ErrorName, error.EntityTypeName, error.ErrorMessage));
        Assert.Equal([skill.Id], error.KeyValues.Cast<Guid>());
    }
}
