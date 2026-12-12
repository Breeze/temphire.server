using System.Net;
using Breeze.Persistence;
using Newtonsoft.Json.Linq;
using TempHire.Server.Persistence;
using TempHire.Server.PhoneNumbers;
using Microsoft.EntityFrameworkCore;
using TempHire.Model;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// What a save may contain, and the validation rules it is checked against: the database as it
/// will be after the save, not just the entities the client sent.
/// </summary>
public sealed class SaveRulesTests : IDisposable
{
    private readonly SaveFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task ALookupCannotBeChanged()
    {
        using var context = _db.NewContext();
        var state = _db.Load<State>(SaveFixture.StateId);
        state.Name = "Evergreen State";

        var refused = await Assert.ThrowsAsync<EntityErrorsException>(() =>
            _db.SaveAsync(new SaveBundle().Modify(state, new { Name = "Washington" }).Build()));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("NotAuthorized", Assert.Single(refused.EntityErrors).ErrorName);
        Assert.Equal("Washington", _db.Load<State>(SaveFixture.StateId).Name);
    }

    [Fact]
    public async Task ALookupCannotBeAddedEvenWithOtherChanges()
    {
        var resource = SaveFixture.Resource();
        var newType = new AddressType { Id = Guid.NewGuid(), Name = "Holiday", DisplayName = "Holiday Address" };

        var refused = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle()
            .Add(resource).Add(SaveFixture.Address(resource.Id)).Add(SaveFixture.Phone(resource.Id))
            .Add(newType)
            .Build()));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Null(_db.Load<AddressType>(newType.Id));
        Assert.Null(_db.Load<StaffingResource>(resource.Id));
    }

    [Fact]
    public async Task AnotherTenantsRowCannotBeChanged()
    {
        var otherTenant = Guid.NewGuid();
        using (var db = _db.NewContext())
        {
            db.Tenants.Add(new Tenant { Id = otherTenant, Name = "Summit Talent", EmailDomain = "summit.test" });
            db.SaveChanges();
        }
        var theirs = SaveFixture.Resource();
        _db.StoreFor(otherTenant, theirs, SaveFixture.Address(theirs.Id), SaveFixture.Phone(theirs.Id));

        // Through a save: refused.  The validation rules see this tenant's rows only, so the
        // resource has no address there, which stops the save before the tenant check does.
        theirs.LastName = "Leigh";
        theirs.RowVersion = 2;
        await Assert.ThrowsAnyAsync<Exception>(() =>
            _db.SaveAsync(new SaveBundle().Modify(theirs, new { LastName = "Lee", RowVersion = 1 }).Build()));

        // The tenant check itself, in TempHireDbContext: the row exists, but not in this tenant.
        using (var db = _db.NewContext())
        {
            db.Attach(theirs).Property(r => r.LastName).IsModified = true;
            Assert.Throws<TenantAccessException>(() => db.SaveChanges());
        }

        using (var db = _db.NewContext())
        {
            db.UseTenant(otherTenant);
            Assert.Equal("Lee", db.StaffingResources.AsNoTracking().Single(r => r.Id == theirs.Id).LastName);
        }
    }

    [Fact]
    public async Task DeletingTheLastAddressIsCaughtWithoutTheResourceInTheSave()
    {
        var (resource, address, _) = _db.StoreValidResource();

        // The save holds only the address.  The rule is the resource's, so the server loads the
        // resource and its other addresses (none) to check it.
        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Delete(address).Build()));

        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal("ADDRESS_REQUIRED", error.ErrorName);
        Assert.Equal(typeof(StaffingResource).FullName, error.EntityTypeName);
        Assert.Equal([resource.Id], error.KeyValues.Cast<Guid>());
        Assert.NotNull(_db.Load<Address>(address.Id));
    }

    [Fact]
    public async Task APropertyErrorNamesThePropertyAsTheEntityDoes()
    {
        // The rule is the metadata's stateId; the entity's property, and the payload's, is StateId.
        var (resource, _, _) = _db.StoreValidResource();
        var address = SaveFixture.Address(resource.Id, SaveFixture.WorkAddressTypeId);
        address.StateId = Guid.Empty;

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(address).Build()));

        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal(("STATE_REQUIRED", "StateId", "'StateId' is required"), (error.ErrorName, error.PropertyName, error.ErrorMessage));
    }

    [Fact]
    public async Task AnImplausibleDateOfBirthIsRefused()
    {
        // Not in the future, and not further back than the longest documented life.
        foreach (var dateOfBirth in new[] { SaveFixture.Today.AddDays(1), SaveFixture.Today.AddYears(-123).AddDays(-1) })
        {
            var resource = SaveFixture.Resource();
            resource.DateOfBirth = dateOfBirth;

            var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle()
                .Add(resource).Add(SaveFixture.Address(resource.Id)).Add(SaveFixture.Phone(resource.Id))
                .Build()));

            var error = Assert.Single(errors.EntityErrors);
            Assert.Equal(("PLAUSIBLE_DATE_OF_BIRTH", "DateOfBirth"), (error.ErrorName, error.PropertyName));
            Assert.Null(_db.Load<StaffingResource>(resource.Id));
        }

        var plausible = SaveFixture.Resource();
        plausible.DateOfBirth = SaveFixture.Today.AddYears(-123);
        await _db.SaveAsync(new SaveBundle()
            .Add(plausible).Add(SaveFixture.Address(plausible.Id)).Add(SaveFixture.Phone(plausible.Id))
            .Build());
        Assert.NotNull(_db.Load<StaffingResource>(plausible.Id));
    }

    /// <summary>
    /// The phone number format, as the server runs it (.NET's regex): the same cases as the
    /// clients' tests and the editor project's examples, which run it in JavaScript.
    /// </summary>
    [Theory]
    [InlineData("2065551234")]
    [InlineData("206-555-1234")]
    [InlineData("206.555.1234")]
    [InlineData("206 555 1234")]
    [InlineData("(206) 555-1234")]
    [InlineData("(206)555-1234")]
    [InlineData("12065551234")]
    [InlineData("+12065551234")]
    [InlineData("1-206-555-1234")]
    [InlineData("1.206.555.1234")]
    [InlineData("+1 206 555 1234")]
    [InlineData("+1 (206) 555-1234")]
    public async Task ACommonPhoneNumberFormatIsAccepted(string number)
    {
        var (resource, _, _) = _db.StoreValidResource();
        var phone = SaveFixture.Phone(resource.Id, SaveFixture.MobilePhoneNumberTypeId);
        phone.Number = number;

        await _db.SaveAsync(new SaveBundle().Add(phone).Build());

        // Saved the preferred way, whichever way it came (see the tests below).
        Assert.Equal(PhoneNumberFormatter.Format(number), _db.Load<PhoneNumber>(phone.Id).Number);
    }

    /// <summary>
    /// The save writes every phone number as <c>(206) 555-1234</c>, as the clients do when the
    /// user leaves the field, so a save that skipped the clients' formatting stores it all the same;
    /// and the save result says so, for the Breeze client to show.
    /// </summary>
    [Theory]
    [InlineData("2065551234")]
    [InlineData("206.555.1234")]
    [InlineData("+1 206 555 1234")]
    public async Task ANewPhoneNumberIsSavedThePreferredWay(string number)
    {
        var (resource, _, _) = _db.StoreValidResource();
        var phone = SaveFixture.Phone(resource.Id, SaveFixture.MobilePhoneNumberTypeId);
        phone.Number = number;

        var result = await _db.SaveAsync(new SaveBundle().Add(phone).Build());

        Assert.Equal("(206) 555-1234", _db.Load<PhoneNumber>(phone.Id).Number);
        Assert.Equal("(206) 555-1234", Assert.IsType<PhoneNumber>(Assert.Single(result.Entities)).Number);
    }

    [Fact]
    public async Task AChangedPhoneNumberIsSavedThePreferredWay()
    {
        var (_, _, phone) = _db.StoreValidResource();
        var original = phone.Number;
        phone.Number = "253-555-0147";

        await _db.SaveAsync(new SaveBundle().Modify(phone, new { Number = original }).Build());

        Assert.Equal("(253) 555-0147", _db.Load<PhoneNumber>(phone.Id).Number);
    }

    /// <summary>
    /// A number stored before the formatting, saved again for another change (here, its primary
    /// flag): the number isn't among the values the client changed, and is formatted all the same
    /// (Breeze writes all of a modified entity's columns).
    /// </summary>
    [Fact]
    public async Task AStoredNumberIsFormattedWhenItsPhoneNumberIsSavedForAnotherChange()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var phone = SaveFixture.Phone(resource.Id, SaveFixture.MobilePhoneNumberTypeId);
        phone.Number = "253.555.0147";
        _db.Store(phone);
        phone.Primary = true;

        await _db.SaveAsync(new SaveBundle().Modify(phone, new { Primary = false }).Build());

        var saved = _db.Load<PhoneNumber>(phone.Id);
        Assert.Equal(("(253) 555-0147", true), (saved.Number, saved.Primary));
    }

    [Theory]
    [InlineData("555-1234")]
    [InlineData("206-555-123")]
    [InlineData("206-555-12345")]
    [InlineData("22065551234")]
    [InlineData("206-555.1234")]
    [InlineData("(206 555-1234")]
    [InlineData("(206) 555 1234")]
    [InlineData("206-555-1234 x12")]
    [InlineData(" 206-555-1234")]
    public async Task AnyOtherPhoneNumberIsRefused(string number)
    {
        var (resource, _, _) = _db.StoreValidResource();
        var phone = SaveFixture.Phone(resource.Id, SaveFixture.MobilePhoneNumberTypeId);
        phone.Number = number;

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(phone).Build()));

        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal(("PHONE_NUMBER_FORMAT", "Number"), (error.ErrorName, error.PropertyName));
        Assert.Null(_db.Load<PhoneNumber>(phone.Id));
    }

    /// <summary>
    /// Numbers the North American Numbering Plan can have, in any format: toll-free, an area code
    /// that is assigned today (959) although its exchange use is reserved, the 555 exchange
    /// (fictional 0100-0199 and directory assistance 1212 too), an exchange with 0 or 1 in the
    /// middle, and the territories.  The same cases as the clients' tests and the editor project.
    /// </summary>
    [Theory]
    [InlineData("(800) 555-1234")]
    [InlineData("(959) 555-1234")]
    [InlineData("(212) 555-0123")]
    [InlineData("(206) 555-1212")]
    [InlineData("(206) 201-1234")]
    [InlineData("(787) 976-1234")]
    [InlineData("+1 340-555-1234")]
    public async Task APossibleNumberIsAccepted(string number) => await ACommonPhoneNumberFormatIsAccepted(number);

    /// <summary>
    /// Numbers the plan can never have, however they are written: an area code or exchange starting
    /// with 0 or 1, an N11 service code (411, 911) as either, an area code reserved for expanding
    /// the plan (N9X) or in a reserved block (37X, 96X) or 950, and the exchanges 950 (carrier
    /// access) and 958/959 (plant test).
    /// </summary>
    [Theory]
    [InlineData("(106) 555-1234")]
    [InlineData("(006) 555-1234")]
    [InlineData("(911) 555-1234")]
    [InlineData("(411) 555-1234")]
    [InlineData("(292) 555-1234")]
    [InlineData("(999) 555-1234")]
    [InlineData("(375) 555-1234")]
    [InlineData("(965) 555-1234")]
    [InlineData("(950) 555-1234")]
    [InlineData("(206) 155-1234")]
    [InlineData("(206) 055-1234")]
    [InlineData("(206) 411-1234")]
    [InlineData("(206) 911-1234")]
    [InlineData("(206) 950-1234")]
    [InlineData("(206) 958-1234")]
    [InlineData("(206) 959-1234")]
    [InlineData("1-106-555-1234")]
    [InlineData("1206555123")]
    [InlineData("+1 (911) 555-1234")]
    [InlineData("2069111234")]
    public async Task AnImpossibleNumberIsRefused(string number) => await AnyOtherPhoneNumberIsRefused(number);

    [Fact]
    public async Task ARuleBrokenByTwoUsersTogetherIsCaught()
    {
        // A resource with two addresses, which two users open at the same time.
        var (resource, first, _) = _db.StoreValidResource();
        var second = SaveFixture.Address(resource.Id, SaveFixture.WorkAddressTypeId);
        _db.Store(second);

        // Each deletes a different address.  Alone, each delete is fine: one address remains.
        await _db.SaveAsync(new SaveBundle().Delete(first).Build());

        // The second save has no stale row in it - the address it deletes is as it was loaded -
        // so there is no concurrency conflict.  It is the rule, checked against the database as
        // it will be after the save, that stops the resource being left with no address.
        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Delete(second).Build()));

        Assert.IsNotType<ConcurrencyErrorsException>(errors);
        Assert.Equal("ADDRESS_REQUIRED", Assert.Single(errors.EntityErrors).ErrorName);
        Assert.NotNull(_db.Load<Address>(second.Id));
    }

    [Fact]
    public async Task ReplacingTheLastAddressInOneSaveIsFine()
    {
        var (resource, address, _) = _db.StoreValidResource();
        var replacement = SaveFixture.Address(resource.Id);

        await _db.SaveAsync(new SaveBundle().Delete(address).Add(replacement).Build());

        Assert.Null(_db.Load<Address>(address.Id));
        Assert.NotNull(_db.Load<Address>(replacement.Id));
    }

    // ------------------------------------------------------------------------------------------
    // One address, one phone number and one rate per type: rules on the resource
    // (ADDRESS_TYPES_DIFFERENT, PHONE_NUMBER_TYPES_DIFFERENT, RATE_TYPES_DIFFERENT, in the
    // metadata's "addresses", "phoneNumbers" and "rates" groups) that read its addresses, phone
    // numbers and rates, the stored ones too, not just the save's.  A type is unique within a
    // resource, not across resources.
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task ANewAddressOfATypeAStoredOneHasIsRefused()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var address = SaveFixture.Address(resource.Id);

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(address).Build()));

        // Reported on the resource, which the save doesn't contain: it is the resource's rule.
        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal(
            ("ADDRESS_TYPES_DIFFERENT", typeof(StaffingResource).FullName, "A staffing resource must have only one address per type", resource.Id),
            (error.ErrorName, error.EntityTypeName, error.ErrorMessage, Assert.Single(error.KeyValues.Cast<Guid>())));
        Assert.Null(_db.Load<Address>(address.Id));
    }

    [Fact]
    public async Task ANewPhoneNumberOfATypeAStoredOneHasIsRefused()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var phone = SaveFixture.Phone(resource.Id);

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(phone).Build()));

        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal(
            ("PHONE_NUMBER_TYPES_DIFFERENT", "A staffing resource must have only one phone number per type", resource.Id),
            (error.ErrorName, error.ErrorMessage, Assert.Single(error.KeyValues.Cast<Guid>())));
        Assert.Null(_db.Load<PhoneNumber>(phone.Id));
    }

    [Fact]
    public async Task ANewRateOfATypeAStoredOneHasIsRefused()
    {
        var (resource, _, _) = _db.StoreValidResource();
        _db.Store(SaveFixture.Rate(resource.Id, 100m));
        var rate = SaveFixture.Rate(resource.Id, 120m);

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(rate).Build()));

        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal(
            ("RATE_TYPES_DIFFERENT", typeof(StaffingResource).FullName, "A staffing resource must have only one rate per type", resource.Id),
            (error.ErrorName, error.EntityTypeName, error.ErrorMessage, Assert.Single(error.KeyValues.Cast<Guid>())));
        Assert.Null(_db.Load<Rate>(rate.Id));

        // Another type is fine, and so is the same type on another resource.
        var (other, _, _) = _db.StoreValidResource();
        await _db.SaveAsync(new SaveBundle()
            .Add(SaveFixture.Rate(resource.Id, 900m, SaveFixture.DailyRateTypeId))
            .Add(SaveFixture.Rate(other.Id, 110m)).Build());
    }

    // The same kind of rule for skills (SKILLS_DIFFERENT, in the "skills" group), which are free text.
    [Theory]
    [InlineData("SQL")]
    [InlineData("sql")]
    [InlineData(" Sql ")]
    public async Task ASkillAStoredOneAlreadyNamesIsRefused(string description)
    {
        var (resource, _, _) = _db.StoreValidResource();
        _db.Store(SaveFixture.Skill(resource.Id, "SQL"));
        var skill = SaveFixture.Skill(resource.Id, description);

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(skill).Build()));

        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal(
            ("SKILLS_DIFFERENT", typeof(StaffingResource).FullName, "A staffing resource must have each skill only once", resource.Id),
            (error.ErrorName, error.EntityTypeName, error.ErrorMessage, Assert.Single(error.KeyValues.Cast<Guid>())));
        Assert.Null(_db.Load<Skill>(skill.Id));

        // Another skill is fine, and so is the same skill on another resource.
        var (other, _, _) = _db.StoreValidResource();
        await _db.SaveAsync(new SaveBundle()
            .Add(SaveFixture.Skill(resource.Id, "SQL Server"))
            .Add(SaveFixture.Skill(other.Id, description)).Build());
    }

    [Fact]
    public async Task TwoSkillsWithoutADescriptionAreOnlyMissingIt()
    {
        var (resource, _, _) = _db.StoreValidResource();

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle()
            .Add(SaveFixture.Skill(resource.Id, null)).Add(SaveFixture.Skill(resource.Id, null)).Build()));

        Assert.Equal(2, errors.EntityErrors.Count);
        Assert.All(errors.EntityErrors, error => Assert.Equal("Description", error.PropertyName));
    }

    [Fact]
    public async Task TwoNewAddressesOfOneTypeAreOneError()
    {
        var resource = SaveFixture.Resource();

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle()
            .Add(resource).Add(SaveFixture.Address(resource.Id)).Add(SaveFixture.Address(resource.Id))
            .Add(SaveFixture.Phone(resource.Id)).Build()));

        Assert.Equal("ADDRESS_TYPES_DIFFERENT", Assert.Single(errors.EntityErrors).ErrorName);
        Assert.Null(_db.Load<StaffingResource>(resource.Id));
    }

    [Fact]
    public async Task ChangingAnAddressToTheTypeOfAStoredOneIsRefused()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var work = SaveFixture.Address(resource.Id, SaveFixture.WorkAddressTypeId);
        _db.Store(work);
        work.AddressTypeId = SaveFixture.AddressTypeId;

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle()
            .Modify(work, new { AddressTypeId = SaveFixture.WorkAddressTypeId }).Build()));

        Assert.Equal("ADDRESS_TYPES_DIFFERENT", Assert.Single(errors.EntityErrors).ErrorName);
        Assert.Equal(SaveFixture.WorkAddressTypeId, _db.Load<Address>(work.Id).AddressTypeId);
    }

    [Fact]
    public async Task SwappingTheTypesOfTwoAddressesInOneSaveIsFine()
    {
        var (resource, home, _) = _db.StoreValidResource();
        var work = SaveFixture.Address(resource.Id, SaveFixture.WorkAddressTypeId);
        _db.Store(work);
        home.AddressTypeId = SaveFixture.WorkAddressTypeId;
        work.AddressTypeId = SaveFixture.AddressTypeId;

        await _db.SaveAsync(new SaveBundle()
            .Modify(home, new { AddressTypeId = SaveFixture.AddressTypeId })
            .Modify(work, new { AddressTypeId = SaveFixture.WorkAddressTypeId }).Build());

        Assert.Equal(SaveFixture.WorkAddressTypeId, _db.Load<Address>(home.Id).AddressTypeId);
    }

    /// <summary>
    /// The rule reads the resource's own addresses: in a save that concerns two resources, the
    /// other one's Home address is not a second Home address of this one's.
    /// </summary>
    [Fact]
    public async Task AnotherResourcesAddressOfTheSameTypeDoesNotCount()
    {
        var (first, _, _) = _db.StoreValidResource();
        var second = SaveFixture.Resource();

        await _db.SaveAsync(new SaveBundle()
            .Add(second).Add(SaveFixture.Address(second.Id)).Add(SaveFixture.Phone(second.Id))
            .Add(SaveFixture.Address(first.Id, SaveFixture.WorkAddressTypeId)).Build());

        Assert.NotNull(_db.Load<StaffingResource>(second.Id));
    }

    /// <summary>
    /// An address moved to another resource is checked against that resource's stored addresses,
    /// which the save doesn't contain.
    /// </summary>
    [Fact]
    public async Task MovingAnAddressToAResourceThatHasOneOfItsTypeIsRefused()
    {
        var (from, _, _) = _db.StoreValidResource();
        var moved = SaveFixture.Address(from.Id, SaveFixture.WorkAddressTypeId);
        var (to, _, _) = _db.StoreValidResource();
        _db.Store(moved, SaveFixture.Address(to.Id, SaveFixture.WorkAddressTypeId));
        moved.StaffingResourceId = to.Id;

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle()
            .Modify(moved, new { StaffingResourceId = from.Id }).Build()));

        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal(("ADDRESS_TYPES_DIFFERENT", to.Id), (error.ErrorName, Assert.Single(error.KeyValues.Cast<Guid>())));
        Assert.Equal(from.Id, _db.Load<Address>(moved.Id).StaffingResourceId);
    }

    /// <summary>The rule ids and properties of the errors a save fails with, sorted.</summary>
    private async Task<List<(string Id, string Property)>> ErrorsOf(SaveBundle bundle)
    {
        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(bundle.Build()));
        return [.. errors.EntityErrors.Select(e => (e.ErrorName, e.PropertyName)).OrderBy(e => e.ErrorName).ThenBy(e => e.PropertyName)];
    }

    [Fact]
    public async Task AJobEndsAfterItStartsOrNotAtAll()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var start = SaveFixture.Today.AddYears(-3);

        foreach (var end in new[] { start, start.AddDays(-1) })
        {
            Assert.Equal(
                [("WORK_EXPERIENCE_ENDS_AFTER_START", "From"), ("WORK_EXPERIENCE_ENDS_AFTER_START", "To")],
                await ErrorsOf(new SaveBundle().Add(SaveFixture.Job(resource.Id, start, end))));
        }

        // The current job has no end; one that ended the day after it started is fine.
        var current = SaveFixture.Job(resource.Id, start, null);
        var oneDay = SaveFixture.Job(resource.Id, start, start.AddDays(1));
        await _db.SaveAsync(new SaveBundle().Add(current).Add(oneDay).Build());
        Assert.Null(_db.Load<WorkExperienceItem>(current.Id).To);
        Assert.NotNull(_db.Load<WorkExperienceItem>(oneDay.Id));
    }

    [Fact]
    public async Task AJobIsNotInTheFuture()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var tomorrow = SaveFixture.Today.AddDays(1);

        Assert.Equal(
            [("PLAUSIBLE_WORK_START", "From"), ("WORK_END_NOT_IN_FUTURE", "To")],
            await ErrorsOf(new SaveBundle().Add(SaveFixture.Job(resource.Id, tomorrow, tomorrow.AddDays(1)))));
        Assert.Equal(
            [("WORK_END_NOT_IN_FUTURE", "To")],
            await ErrorsOf(new SaveBundle().Add(SaveFixture.Job(resource.Id, SaveFixture.Today.AddYears(-1), tomorrow))));

        // Ending today is not in the future.
        await _db.SaveAsync(new SaveBundle().Add(SaveFixture.Job(resource.Id, SaveFixture.Today.AddDays(-1), SaveFixture.Today)).Build());
    }

    [Fact]
    public async Task WithoutADateOfBirthAJobGoesBackNoMoreThan123Years()
    {
        var (resource, _, _) = _db.StoreValidResource();
        Assert.Null(resource.DateOfBirth);

        Assert.Equal(
            [("PLAUSIBLE_WORK_START", "From")],
            await ErrorsOf(new SaveBundle().Add(SaveFixture.Job(resource.Id, SaveFixture.Today.AddYears(-123).AddDays(-1), null))));

        await _db.SaveAsync(new SaveBundle().Add(SaveFixture.Job(resource.Id, SaveFixture.Today.AddYears(-123), null)).Build());
    }

    [Fact]
    public async Task AJobDoesNotStartBeforeTheDateOfBirth()
    {
        var (resource, _, _) = _db.StoreValidResource();
        using (var db = _db.NewContext())
        {
            db.StaffingResources.Single(r => r.Id == resource.Id).DateOfBirth = new DateOnly(1990, 5, 15);
            db.SaveChanges();
        }

        // The job is in the save; its resource is not, but is checked as the resource of a changed
        // child.  Both rules report it, each on its own side.
        Assert.Equal(
            [("BORN_BEFORE_WORK_EXPERIENCE", "DateOfBirth"), ("WORK_EXPERIENCE_STARTS_AFTER_BIRTH", "From")],
            await ErrorsOf(new SaveBundle().Add(SaveFixture.Job(resource.Id, new DateOnly(1990, 5, 14), null))));

        await _db.SaveAsync(new SaveBundle().Add(SaveFixture.Job(resource.Id, new DateOnly(1990, 5, 15), null)).Build());
    }

    [Fact]
    public async Task ADateOfBirthChangedOnItsOwnIsCheckedAgainstTheStoredJobs()
    {
        var (resource, _, _) = _db.StoreValidResource();
        _db.Store(SaveFixture.Job(resource.Id, new DateOnly(2010, 1, 1), new DateOnly(2012, 1, 1)));

        // Only the resource is in the save; the job is in the database.
        resource.DateOfBirth = new DateOnly(2011, 1, 1);
        Assert.Equal(
            [("BORN_BEFORE_WORK_EXPERIENCE", "DateOfBirth")],
            await ErrorsOf(new SaveBundle().Modify(resource, new { DateOfBirth = (DateOnly?)null })));

        resource.DateOfBirth = new DateOnly(1988, 1, 1);
        await _db.SaveAsync(new SaveBundle().Modify(resource, new { DateOfBirth = (DateOnly?)null }).Build());
        Assert.Equal(new DateOnly(1988, 1, 1), _db.Load<StaffingResource>(resource.Id).DateOfBirth);
    }

    [Fact]
    public async Task ARateHasAtMostTwoDecimalPlaces()
    {
        var (resource, _, _) = _db.StoreValidResource();

        foreach (var amount in new[] { 12.345m, 0.001m, 99.999m })
        {
            Assert.Equal([("RATE_TWO_DECIMALS", "Amount")], await ErrorsOf(new SaveBundle().Add(SaveFixture.Rate(resource.Id, amount))));
        }

        // Including amounts a double can't hold exactly, such as 0.29 (0.28999...).  Each on its own
        // resource, which has only one rate of a type.
        foreach (var amount in new[] { 125m, 125.5m, 125.55m, 0.29m, 1234567.89m })
        {
            var (owner, _, _) = _db.StoreValidResource();
            var rate = SaveFixture.Rate(owner.Id, amount);
            await _db.SaveAsync(new SaveBundle().Add(rate).Build());
            Assert.Equal(amount, _db.Load<Rate>(rate.Id).Amount);
        }
    }

    /// <summary>
    /// What a client that bypasses the UI might send.  Breeze can't read it into the entity, so
    /// no rule ever sees it: the save fails as a bad request (400), not as a server error.
    /// </summary>
    [Theory]
    [InlineData("From", "\"soon\"")]
    [InlineData("From", "\"2020-02-30T00:00:00Z\"")]
    [InlineData("From", "12345")]
    [InlineData("From", "null")]
    [InlineData("Amount", "\"lots\"")]
    [InlineData("Amount", "1e30")]
    public async Task ABundleThatCannotBeReadIsABadRequest(string property, string json)
    {
        var (resource, _, _) = _db.StoreValidResource();
        object entity = property == "Amount"
            ? SaveFixture.Rate(resource.Id, 1m)
            : SaveFixture.Job(resource.Id, new DateOnly(2020, 1, 1), null);
        var bundle = new SaveBundle().Add(entity).Build();
        var payload = (JObject)bundle["entities"]![0]!;
        payload.Remove(property); // Replacing it compares the values, which overflows for 1e30.
        payload[property] = JToken.Parse(json);

        var error = await Assert.ThrowsAsync<UnreadableSaveBundleException>(() => _db.SaveAsync(bundle));

        Assert.StartsWith("The save could not be read: ", error.Message);
        Assert.NotNull(error.InnerException);
    }

    [Fact]
    public async Task AReadableBundleThatBreaksARuleIsNotABadRequest()
    {
        // The rules run once the bundle is read: their errors are entity errors, as before.
        var (resource, _, _) = _db.StoreValidResource();
        await Assert.ThrowsAsync<EntityErrorsException>(() => _db.SaveAsync(new SaveBundle().Add(SaveFixture.Rate(resource.Id, -1m)).Build()));
    }
}
