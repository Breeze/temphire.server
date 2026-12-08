using System.Text.Json;
using ModelContextProtocol.Protocol;
using TempHire.Model;
using TempHire.Model.Identity;
using TempHire.Server.Mcp;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// The first step of a change through the MCP tools (<see cref="StaffingResourceChoiceTools"/>):
/// whose data, picked or confirmed by the user before anything else, through the MCP server of
/// <see cref="EditingToolsTestHost"/>.
/// </summary>
public sealed class StaffingResourceChoiceToolsTests : EditingToolsTestHost
{
    [Fact]
    public async Task One_person_matching_part_of_the_name_is_confirmed_by_the_user()
    {
        var nancy = Person("Nancy", "Davolio");
        _db.Store(nancy, PrimaryAddress(nancy.Id));
        _user = _ => new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement>() };

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.True(result.GetProperty("chosen").GetBoolean());
        Assert.Equal(nancy.Id, result.GetProperty("staffingResourceId").GetGuid());
        Assert.Equal("Nancy Davolio", result.GetProperty("person").GetProperty("name").GetString());
        var question = Assert.Single(_asked);
        Assert.Empty(question.RequestedSchema.Properties);
        Assert.Equal("Do you mean **Nancy Davolio (Seattle, WA)**?", question.Message);
    }

    [Fact]
    public async Task A_person_the_user_does_not_confirm_is_not_chosen()
    {
        _db.Store(Person("Nancy", "Davolio"));
        _user = _ => new ElicitResult { Action = "cancel" };

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.False(result.GetProperty("chosen").GetBoolean());
        Assert.False(result.TryGetProperty("staffingResourceId", out _));
        Assert.Contains("not the person they meant", result.GetProperty("message").GetString());
    }

    [Fact]
    public async Task With_several_matches_the_user_picks_one()
    {
        var davolio = Person("Nancy", "Davolio");
        var smith = Person("Nancy", "Smith");
        _db.Store(davolio, smith, Person("Andrew", "Fuller"));
        _user = question => Choose(question, smith.Id.ToString());

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.Equal(smith.Id, result.GetProperty("staffingResourceId").GetGuid());
        var question = Assert.Single(_asked);
        Assert.StartsWith("2 people match **Nancy**", question.Message);
        Assert.Equal(["Nancy Davolio", "Nancy Smith"], Choices(question).Select(c => c.Title));
    }

    [Fact]
    public async Task Cancelling_the_choice_chooses_no_one()
    {
        _db.Store(Person("Nancy", "Davolio"), Person("Nancy", "Smith"));
        _user = _ => new ElicitResult { Action = "cancel" };

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.False(result.GetProperty("chosen").GetBoolean());
        Assert.Single(_asked);
    }

    /// <summary>A full name - the user's, or an earlier answer's after the user confirmed - asks nothing.</summary>
    [Theory]
    [InlineData("Nancy Davolio")]
    [InlineData("Nancy Lynn Davolio")]
    [InlineData("  Nancy   Davolio ")]
    public async Task A_full_name_needs_no_question(string name)
    {
        var nancy = Person("Nancy", "Davolio", "Lynn");
        _db.Store(nancy, Person("Nancy", "Davolion"));

        var result = await CallAsync("choose_staffing_resource", new { name });

        Assert.Equal(nancy.Id, result.GetProperty("staffingResourceId").GetGuid());
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task Two_people_of_the_same_full_name_are_told_apart_by_the_user()
    {
        var first = Person("Nancy", "Davolio");
        var second = Person("Nancy", "Davolio");
        _db.Store(first, second, PrimaryAddress(second.Id));
        _user = question => Choose(question, second.Id.ToString());

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy Davolio" });

        Assert.Equal(second.Id, result.GetProperty("staffingResourceId").GetGuid());
        Assert.Contains("Nancy Davolio (Seattle, WA)", Choices(Assert.Single(_asked)).Select(c => c.Title));
    }

    /// <summary>
    /// The change's second message: the model calls the tool again, with the same partial name
    /// rather than the full name it wrote, and the user isn't asked again.
    /// </summary>
    [Fact]
    public async Task The_users_choice_for_a_name_is_not_asked_again()
    {
        var davolio = Person("Nancy", "Davolio");
        var smith = Person("Nancy", "Smith");
        _db.Store(davolio, smith);
        _user = question => Choose(question, smith.Id.ToString());
        await CallAsync("choose_staffing_resource", new { name = "Nancy" });
        _user = _ => throw new InvalidOperationException("Asked again.");

        var result = await CallAsync("choose_staffing_resource", new { name = " Nancy " });

        Assert.Equal(smith.Id, result.GetProperty("staffingResourceId").GetGuid());
        Assert.Single(_asked);
    }

    [Fact]
    public async Task A_confirmed_person_is_not_asked_again()
    {
        var nancy = Person("Nancy", "Davolio");
        _db.Store(nancy);
        _user = _ => new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement>() };
        await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.Equal(nancy.Id, result.GetProperty("staffingResourceId").GetGuid());
        Assert.Single(_asked);
    }

    [Fact]
    public async Task A_cancelled_question_is_asked_again()
    {
        _db.Store(Person("Nancy", "Davolio"), Person("Nancy", "Smith"));
        _user = _ => new ElicitResult { Action = "cancel" };
        await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.Equal(2, _asked.Count);
    }

    /// <summary>Once a change is saved, "Update Nancy's phone number" may mean another Nancy: asked again.</summary>
    [Fact]
    public async Task A_saved_change_forgets_the_choice()
    {
        var (_, address, _) = _db.StoreValidResource();
        var smith = Person("Nancy", "Smith");
        var resource = _db.Load<StaffingResource>(address.StaffingResourceId);
        _db.Store(smith);
        // "Nancy" matches Nancy Smith only; Ann Lee is the one whose address changes.
        _user = _ => new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement>() };
        await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        var updated = await CallAsync("update_staffing_resource_address", new
        {
            staffingResourceId = resource.Id, addressId = address.Id,
            address1 = "500 Pine St", city = "Seattle", state = "WA", zipcode = "98101"
        });
        Assert.True(updated.GetProperty("updated").GetBoolean());
        await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.Equal(3, _asked.Count);
    }

    [Fact]
    public async Task No_match_asks_nothing_and_says_so()
    {
        _db.Store(Person("Andrew", "Fuller"));

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.False(result.GetProperty("chosen").GetBoolean());
        Assert.Contains("No staffing resource matches 'Nancy'", result.GetProperty("message").GetString());
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task Too_many_matches_ask_for_the_full_name()
    {
        _db.Store([.. Enumerable.Range(0, StaffingResourceChoiceTools.MaxChoices + 1).Select(i => Person("Nancy", $"Smith{i:00}"))]);

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy" });

        Assert.False(result.GetProperty("chosen").GetBoolean());
        Assert.Contains("full name", result.GetProperty("message").GetString());
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task Another_tenants_people_are_not_found()
    {
        var other = Guid.NewGuid();
        var nancy = Person("Nancy", "Davolio");
        nancy.TenantId = other;
        _db.Store(new Tenant { Id = other, Name = "Other", EmailDomain = "other.test" });
        _db.StoreFor(other, nancy);

        var result = await CallAsync("choose_staffing_resource", new { name = "Nancy Davolio" });

        Assert.False(result.GetProperty("chosen").GetBoolean());
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task A_reader_can_not_call_it()
    {
        _db.Store(Person("Nancy", "Davolio"));
        await using var client = await ConnectAsync(TempHireRoles.Reader);

        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name == "choose_staffing_resource");
        var result = await client.CallToolAsync("choose_staffing_resource", ToArguments(new { name = "Nancy" }));
        Assert.True(result.IsError);
        Assert.Empty(_asked);
    }

    private static StaffingResource Person(string first, string last, string middle = null)
    {
        var person = SaveFixture.Resource();
        person.FirstName = first;
        person.MiddleName = middle;
        person.LastName = last;
        return person;
    }

    private static Address PrimaryAddress(Guid resourceId)
    {
        var address = SaveFixture.Address(resourceId);
        address.Primary = true;
        return address;
    }
}
