using System.Text.Json;
using ModelContextProtocol.Protocol;
using TempHire.Model;
using TempHire.Model.Identity;
using TempHire.Server.Auth;
using TempHire.Server.Mcp;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// Changing a phone number through the MCP tools (<see cref="PhoneNumberUpdateTools"/>), as Quinn
/// does, through the MCP server of <see cref="EditingToolsTestHost"/>.
/// </summary>
public sealed class PhoneNumberUpdateToolsTests : EditingToolsTestHost
{
    private static readonly Guid MobileTypeId = Guid.NewGuid();

    public PhoneNumberUpdateToolsTests() =>
        _db.Store(new PhoneNumberType { Id = MobileTypeId, Name = "Mobile" });

    // ------------------------------------------------------------------------------------------
    // Step 2: which phone number
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_resource_with_one_phone_number_needs_no_choice()
    {
        var (resource, _, phone) = _db.StoreValidResource();

        var result = await CallAsync("choose_phone_number_to_update", new { staffingResourceId = resource.Id, number = "253.555.0147" });

        Assert.True(result.GetProperty("chosen").GetBoolean());
        Assert.Equal(phone.Id, result.GetProperty("phoneNumberId").GetGuid());
        Assert.Equal("(206) 555-1234", result.GetProperty("currentNumber").GetString());
        Assert.Equal("(253) 555-0147", result.GetProperty("newNumber").GetString());
        Assert.Empty(_asked);
    }

    /// <summary>
    /// "Change Isaac's phone number to 1234567", for a person with two phone numbers: the number
    /// can't be saved, so the user isn't asked which phone number to change for it, even if the
    /// model skips format_phone_number.
    /// </summary>
    [Theory]
    [InlineData("1234567")]
    [InlineData("253-555.0147")]
    [InlineData("")]
    public async Task An_invalid_new_number_is_refused_before_the_user_is_asked_which_phone_number(string number)
    {
        var (resource, _, _) = _db.StoreValidResource();
        _db.Store(Mobile(resource.Id));

        var result = await CallAsync("choose_phone_number_to_update", new { staffingResourceId = resource.Id, number });

        Assert.False(result.GetProperty("chosen").GetBoolean());
        Assert.NotEmpty(result.GetProperty("errors").EnumerateArray());
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task With_several_phone_numbers_and_none_named_the_user_picks_one()
    {
        var (resource, _, home) = _db.StoreValidResource();
        var mobile = Mobile(resource.Id);
        _db.Store(mobile);
        _user = question => Choose(question, mobile.Id.ToString());

        var result = await CallAsync("choose_phone_number_to_update", new { staffingResourceId = resource.Id, number = "253.555.0147" });

        Assert.Equal(mobile.Id, result.GetProperty("phoneNumberId").GetGuid());
        var choices = Choices(Assert.Single(_asked));
        Assert.Equal([home.Id.ToString(), mobile.Id.ToString()], choices.Select(c => c.Const));
        Assert.Equal("Mobile: (253) 555-0147", choices[1].Title);
    }

    [Theory]
    [InlineData("mobile")]
    [InlineData("Mobile phone")]
    [InlineData("mobile number")]
    public async Task A_named_phone_number_type_needs_no_choice(string type)
    {
        var (resource, _, _) = _db.StoreValidResource();
        var mobile = Mobile(resource.Id);
        _db.Store(mobile);

        var result = await CallAsync("choose_phone_number_to_update", new { staffingResourceId = resource.Id, number = "253.555.0147", phoneNumberType = type });

        Assert.Equal(mobile.Id, result.GetProperty("phoneNumberId").GetGuid());
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task A_type_the_person_does_not_have_is_asked_about()
    {
        var (resource, _, _) = _db.StoreValidResource();
        _user = _ => new ElicitResult { Action = "cancel" };

        var result = await CallAsync("choose_phone_number_to_update", new { staffingResourceId = resource.Id, number = "253.555.0147", phoneNumberType = "work" });

        Assert.False(result.GetProperty("chosen").GetBoolean());
        Assert.Contains("has no work phone number", Assert.Single(_asked).Message);
    }

    // ------------------------------------------------------------------------------------------
    // Step 1: check and format the new number
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("253.555.0147")]
    [InlineData("+1 253 555 0147")]
    [InlineData("2535550147")]
    public async Task A_valid_number_is_written_the_preferred_way(string number)
    {
        var result = await CallAsync("format_phone_number", new { number });

        Assert.True(result.GetProperty("valid").GetBoolean());
        Assert.Equal("(253) 555-0147", result.GetProperty("number").GetString());
        Assert.Empty(_asked);
    }

    /// <summary>
    /// A number the rules refuse isn't formatted into one they accept: 253-555.0147 mixes its
    /// separators, 911 is no area code, and 555-0147 has no area code.
    /// </summary>
    [Theory]
    [InlineData("253-555.0147")]
    [InlineData("(911) 555-0147")]
    [InlineData("555-0147")]
    [InlineData("206.555-0123")]
    public async Task An_invalid_number_gets_the_rules_message(string number)
    {
        var result = await CallAsync("format_phone_number", new { number });

        Assert.False(result.GetProperty("valid").GetBoolean());
        Assert.False(result.TryGetProperty("number", out _));
        // The server's message names the property as the entity does (see TempHirePersistenceManager.ToEntityErrors).
        Assert.Equal(
            ["'Number' must be a U.S. phone number, like (206) 555-1234"],
            result.GetProperty("errors").EnumerateArray().Select(e => e.GetString()));
    }

    // ------------------------------------------------------------------------------------------
    // Step 3: check, confirm and save
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_confirmed_change_is_saved_through_the_save_interceptor_the_preferred_way()
    {
        var (resource, _, phone) = _db.StoreValidResource();
        _user = _ => new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement>() };

        // Unformatted, as a model might pass it: the user confirms, and the save stores, the preferred format.
        var result = await CallAsync("update_staffing_resource_phone_number", Change(resource.Id, phone.Id, "253.555.0147"));

        Assert.True(result.GetProperty("updated").GetBoolean());
        var changed = Assert.Single(result.GetProperty("changed").EnumerateArray());
        Assert.Equal("PhoneNumber", changed.GetProperty("entityType").GetString());
        Assert.Equal(phone.Id, changed.GetProperty("id").GetGuid());
        Assert.Equal(resource.Id, changed.GetProperty("staffingResourceId").GetGuid());
        Assert.Equal(
            "Updated Ann Lee's Home phone number from (206) 555-1234 to (253) 555-0147.",
            changed.GetProperty("summary").GetString());
        var question = Assert.Single(_asked);
        Assert.Contains("**Ann Lee**'s Home phone number", question.Message);
        Assert.Contains("**Current:** (206) 555-1234", question.Message);
        Assert.Contains("**New:** (253) 555-0147", question.Message);
        Assert.Empty(question.RequestedSchema.Properties);

        var saved = _db.Load<PhoneNumber>(phone.Id);
        Assert.Equal("(253) 555-0147", saved.Number);
        // The save interceptor's audit columns and row version; the rest of the phone number unchanged.
        Assert.Equal("anna@harbor.test", saved.ModifyUser);
        Assert.Equal(phone.RowVersion + 1, saved.RowVersion);
        Assert.Equal((phone.PhoneNumberTypeId, phone.Primary, resource.Id), (saved.PhoneNumberTypeId, saved.Primary, saved.StaffingResourceId));
    }

    [Fact]
    public async Task A_cancelled_change_is_not_saved()
    {
        var (resource, _, phone) = _db.StoreValidResource();
        _user = _ => new ElicitResult { Action = "cancel" };

        var result = await CallAsync("update_staffing_resource_phone_number", Change(resource.Id, phone.Id));

        Assert.False(result.GetProperty("updated").GetBoolean());
        Assert.False(result.TryGetProperty("changed", out _));
        Assert.Single(_asked);
        Assert.Equal("(206) 555-1234", _db.Load<PhoneNumber>(phone.Id).Number);
    }

    [Fact]
    public async Task The_same_number_written_another_way_is_no_change()
    {
        var (resource, _, phone) = _db.StoreValidResource();

        var result = await CallAsync("update_staffing_resource_phone_number", Change(resource.Id, phone.Id, "206-555-1234"));

        Assert.False(result.GetProperty("updated").GetBoolean());
        Assert.Contains("already is (206) 555-1234", result.GetProperty("message").GetString());
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task A_phone_number_of_another_resource_is_refused_without_asking()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var (_, _, othersPhone) = _db.StoreValidResource();

        var result = await CallAsync("update_staffing_resource_phone_number", Change(resource.Id, othersPhone.Id));

        Assert.False(result.GetProperty("updated").GetBoolean());
        Assert.Contains("isn't one of Ann Lee's", result.GetProperty("message").GetString());
        Assert.Empty(_asked);
        Assert.Equal("(206) 555-1234", _db.Load<PhoneNumber>(othersPhone.Id).Number);
    }

    [Fact]
    public async Task A_phone_number_of_another_tenant_is_not_found()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var other = Guid.NewGuid();
        _db.Store(new Tenant { Id = other, Name = "Other", EmailDomain = "other.test" });
        var theirs = SaveFixture.Resource();
        theirs.TenantId = other;
        var theirPhone = SaveFixture.Phone(theirs.Id);
        theirPhone.TenantId = other;
        _db.StoreFor(other, theirs, theirPhone);

        var result = await CallAsync("update_staffing_resource_phone_number", Change(resource.Id, theirPhone.Id));

        Assert.Contains("No phone number with that id", result.GetProperty("message").GetString());
        Assert.Empty(_asked);
    }

    /// <summary>A number the rules refuse is refused, not formatted into one they accept.</summary>
    [Theory]
    [InlineData("253-555.0147")]
    [InlineData("(911) 555-0147")]
    public async Task A_change_that_breaks_the_rules_is_refused_before_the_user_is_asked(string number)
    {
        var (resource, _, phone) = _db.StoreValidResource();

        var result = await CallAsync("update_staffing_resource_phone_number", Change(resource.Id, phone.Id, number));

        Assert.False(result.GetProperty("updated").GetBoolean());
        Assert.NotEmpty(result.GetProperty("errors").EnumerateArray());
        Assert.Empty(_asked);
        Assert.Equal("(206) 555-1234", _db.Load<PhoneNumber>(phone.Id).Number);
    }

    // ------------------------------------------------------------------------------------------
    // Readers
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_reader_is_neither_offered_the_tools_nor_allowed_to_call_them()
    {
        var (resource, _, phone) = _db.StoreValidResource();
        await using var client = await ConnectAsync(TempHireRoles.Reader);

        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "get_staffing_resource");
        Assert.DoesNotContain(tools, t => PhoneNumberUpdateTools.Names.Contains(t.Name));

        foreach (var (tool, arguments) in new (string, object)[]
                 {
                     ("format_phone_number", new { number = "253-555-0147" }),
                     ("update_staffing_resource_phone_number", Change(resource.Id, phone.Id))
                 })
        {
            var result = await client.CallToolAsync(tool, ToArguments(arguments));
            Assert.True(result.IsError);
            Assert.Contains("only editors", ((TextContentBlock)result.Content[0]).Text);
        }

        Assert.Empty(_asked);
        Assert.Equal("(206) 555-1234", _db.Load<PhoneNumber>(phone.Id).Number);
    }

    [Fact]
    public async Task An_editor_is_offered_both_sets_of_tools()
    {
        await using var client = await ConnectAsync(TempHireRoles.Editor);

        var names = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet();

        Assert.Superset(StaffingResourceChoiceTools.Names.Concat(AddressUpdateTools.Names).Concat(PhoneNumberUpdateTools.Names).ToHashSet(), names);
    }

    // ------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------

    private static PhoneNumber Mobile(Guid resourceId) => new()
    {
        Id = Guid.NewGuid(), StaffingResourceId = resourceId, PhoneNumberTypeId = MobileTypeId,
        Number = "(253) 555-0147", TenantId = SaveFixture.Tenant,
    };

    private static object Change(Guid resourceId, Guid phoneNumberId, string number = "(253) 555-0147") =>
        new { staffingResourceId = resourceId, phoneNumberId, number };
}
