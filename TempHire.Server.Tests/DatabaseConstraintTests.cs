using Breeze.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Newtonsoft.Json.Linq;
using TempHire.Model;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// The database's constraints that mirror validation rules: the last resort when something else
/// writes between a save's validation and its writing.  Other saves wait their turn
/// (<see cref="ResourceLockTests"/>); a script or another program doesn't.
/// </summary>
public sealed class DatabaseConstraintTests : IDisposable
{
    private readonly SaveFixture _db = new();

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// Writes something else, without taking the lock on the resource, after this save is validated
    /// and before it is written.  The tests have only one connection, so it is part of this save's
    /// transaction, and is rolled back with it.
    /// </summary>
    private sealed class JustBeforeWriting(Action otherSave) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            otherSave();
            return ValueTask.FromResult(result);
        }
    }

    public static TheoryData<string> OnePerResource => ["ADDRESS_TYPES_DIFFERENT", "PHONE_NUMBER_TYPES_DIFFERENT", "RATE_TYPES_DIFFERENT", "SKILLS_DIFFERENT"];

    private static AuditEntityBase NewEntity(string rule, Guid resourceId, bool first) => rule switch
    {
        "ADDRESS_TYPES_DIFFERENT" => SaveFixture.Address(resourceId, SaveFixture.WorkAddressTypeId),
        "PHONE_NUMBER_TYPES_DIFFERENT" => SaveFixture.Phone(resourceId, SaveFixture.MobilePhoneNumberTypeId),
        "RATE_TYPES_DIFFERENT" => SaveFixture.Rate(resourceId, 100m),
        "SKILLS_DIFFERENT" => SaveFixture.Skill(resourceId, first ? "SQL" : " sql "),
        _ => throw new ArgumentOutOfRangeException(nameof(rule)),
    };

    [Theory]
    [MemberData(nameof(OnePerResource))]
    public async Task ASaveTheDatabaseRefusesGetsTheRulesMessage(string rule)
    {
        var (resource, _, _) = _db.StoreValidResource();
        var theirs = NewEntity(rule, resource.Id, first: true);
        var mine = NewEntity(rule, resource.Id, first: false);

        var errors = await Assert.ThrowsAsync<EntityErrorsException>(() =>
            _db.SaveAsync(new SaveBundle().Add(mine).Build(), new JustBeforeWriting(() => _db.Store(theirs))));

        var error = Assert.Single(errors.EntityErrors);
        Assert.Equal((rule, resource.Id), (error.ErrorName, Assert.Single(error.KeyValues.Cast<Guid>())));
        using var db = _db.NewContext();
        Assert.Null(await db.FindAsync(mine.GetType(), IdOf(mine)));
    }

    private static object IdOf(object entity) => entity.GetType().GetProperty("Id")!.GetValue(entity);

    [Fact]
    public void TheDatabaseRefusesValuesThatBreakARuleWithinARow()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var today = SaveFixture.Today;
        var noBirth = SaveFixture.Resource();
        noBirth.HireDate = today;
        var minor = SaveFixture.Resource();
        (minor.DateOfBirth, minor.HireDate) = (today.AddYears(-18).AddDays(1), today);

        foreach (var entity in new object[]
                 {
                     noBirth, minor, SaveFixture.Rate(resource.Id, -1m),
                     SaveFixture.Job(resource.Id, today, today),
                 })
        {
            Assert.Throws<DbUpdateException>(() => _db.Store(entity));
        }

        var adult = SaveFixture.Resource();
        (adult.DateOfBirth, adult.HireDate) = (today.AddYears(-19), today);
        _db.Store(adult, SaveFixture.Rate(resource.Id, 0m), SaveFixture.Job(resource.Id, today, null));
    }

    [Fact]
    public void NoTwoLookupsHaveTheSameName()
    {
        foreach (var lookup in new object[]
                 {
                     new AddressType { Id = Guid.NewGuid(), Name = "Work", DisplayName = "Office" },
                     new AddressType { Id = Guid.NewGuid(), Name = "Office", DisplayName = "Work Address" },
                     new PhoneNumberType { Id = Guid.NewGuid(), Name = "Mobile" },
                     new RateType { Id = Guid.NewGuid(), Name = "Daily", DisplayName = "Per Day" },
                     new RateType { Id = Guid.NewGuid(), Name = "Per Day", DisplayName = "Daily" },
                     new State { Id = Guid.NewGuid(), Name = "Washington", ShortName = "WN" },
                     new State { Id = Guid.NewGuid(), Name = "Washington State", ShortName = "WA" },
                 })
        {
            Assert.Throws<DbUpdateException>(() => _db.Store(lookup));
        }
    }

    // The indexes are checked after each UPDATE, not at the end of the save.

    [Fact]
    public async Task SkillsCanTradeDescriptionsInOneSave()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var (first, second) = (SaveFixture.Skill(resource.Id, "SQL"), SaveFixture.Skill(resource.Id, "C#"));
        _db.Store(first, second);
        (first.Description, second.Description) = ("C#", "sql");

        await _db.SaveAsync(new SaveBundle()
            .Modify(first, new { Description = "SQL" }).Modify(second, new { Description = "C#" }).Build());

        Assert.Equal(("C#", 2), (_db.Load<Skill>(first.Id).Description, _db.Load<Skill>(first.Id).RowVersion));
        Assert.Equal(("sql", 2), (_db.Load<Skill>(second.Id).Description, _db.Load<Skill>(second.Id).RowVersion));
    }

    [Fact]
    public async Task ASkillCanTakeTheDescriptionOfOneDeletedInTheSameSave()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var (deleted, renamed) = (SaveFixture.Skill(resource.Id, "SQL"), SaveFixture.Skill(resource.Id, "C#"));
        _db.Store(deleted, renamed);
        renamed.Description = "sql";
        var added = SaveFixture.Skill(resource.Id, "c#");

        await _db.SaveAsync(new SaveBundle()
            .Add(added).Modify(renamed, new { Description = "C#" }).Delete(deleted).Build());

        Assert.Null(_db.Load<Skill>(deleted.Id));
        Assert.Equal(("sql", "c#"), (_db.Load<Skill>(renamed.Id).Description, _db.Load<Skill>(added.Id).Description));
    }

    [Fact]
    public async Task TradingValuesStillChecksForAConcurrencyConflict()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var (first, second) = (SaveFixture.Skill(resource.Id, "SQL"), SaveFixture.Skill(resource.Id, "C#"));
        _db.Store(first, second);
        var theirs = _db.Load<Skill>(second.Id);
        theirs.Description = "Java";
        await _db.SaveAsync(new SaveBundle().Modify(theirs, new { Description = "C#" }).Build());

        (first.Description, second.Description) = ("C#", "SQL");
        await Assert.ThrowsAsync<ConcurrencyErrorsException>(() => _db.SaveAsync(new SaveBundle()
            .Modify(first, new { Description = "SQL" }).Modify(second, new { Description = "C#" }).Build()));

        // Nothing is written: the row that was set aside is back as it was.
        Assert.Equal(("SQL", 1), (_db.Load<Skill>(first.Id).Description, _db.Load<Skill>(first.Id).RowVersion));
        Assert.Equal("Java", _db.Load<Skill>(second.Id).Description);
    }

    [Fact]
    public async Task TradingValuesNeedsATransaction()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var (first, second) = (SaveFixture.Skill(resource.Id, "SQL"), SaveFixture.Skill(resource.Id, "C#"));
        _db.Store(first, second);

        // Saved through the context itself, not through Breeze, which starts a transaction.
        using var db = _db.NewContext();
        var skills = await db.Skills.Where(s => s.StaffingResourceId == resource.Id).ToListAsync();
        (skills[0].Description, skills[1].Description) = (skills[1].Description, skills[0].Description);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        // Neither row was set aside.
        Assert.Equal(("SQL", 1), (_db.Load<Skill>(first.Id).Description, _db.Load<Skill>(first.Id).RowVersion));
        Assert.Equal(("C#", 1), (_db.Load<Skill>(second.Id).Description, _db.Load<Skill>(second.Id).RowVersion));
    }

    [Fact]
    public void TheClientDoesNotSeeTheIndexsColumn()
    {
        var skill = _db.Metadata()["structuralTypes"]!.Single(t => (string)t["shortName"] == nameof(Skill));
        var names = skill["dataProperties"]!.Select(p => (string)p["nameOnServer"]).ToList();

        Assert.Contains(nameof(Skill.Description), names);
        Assert.DoesNotContain("DescriptionKey", names);
    }
}
