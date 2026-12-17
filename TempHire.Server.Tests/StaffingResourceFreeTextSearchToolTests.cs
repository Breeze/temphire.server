using System.Text.Json;
using TempHire.Model;
using TempHire.Server.FreeTextSearch;
using TempHire.Server.Mcp;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// The MCP tool <c>staffing_resource_free_text_search</c> (<see cref="StaffingResourceTools.SearchFreeText"/>)
/// with a stand-in search (<see cref="FakeStaffingResourceFreeTextSearch"/>): what the tool itself
/// does with the matches it is given, whichever search Program.cs registered.  It passes on the
/// text, adds up each person's score, ranks the people, shows the summary and jobs that matched,
/// keeps to the caller's company and says how it searched.  How the matches are found is tested
/// with each search: <see cref="StaffingResourceKeywordSearchTests"/> (SQLite) and
/// <see cref="StaffingResourceFullTextSearchTests"/> (SQL Server).
/// </summary>
public sealed class StaffingResourceFreeTextSearchToolTests : IDisposable
{
    private readonly SaveFixture _db = new();
    private readonly FakeStaffingResourceFreeTextSearch _search = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Says_how_the_search_it_was_given_searched()
    {
        var result = await SearchAsync("French");

        Assert.Equal("fake", result.GetProperty("searchStrategy").GetString());
        Assert.Equal("A stand-in search.", result.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Passes_on_the_text_trimmed()
    {
        await SearchAsync("  speaks French \n");

        Assert.Equal(["speaks French"], _search.Texts);
    }

    [Fact]
    public async Task Cuts_a_long_text_to_200_characters()
    {
        await SearchAsync(new string('a', 300));

        Assert.Equal(200, Assert.Single(_search.Texts).Length);
    }

    [Fact]
    public async Task Without_a_word_to_search_for_it_says_so_and_does_not_search()
    {
        var result = await SearchAsync(" % _ ? ");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
        Assert.True(result.TryGetProperty("message", out _));
        Assert.Empty(_search.Texts);
    }

    [Fact]
    public async Task A_matching_summary_comes_with_the_person_and_no_jobs()
    {
        var laura = Person("Laura", "Callahan", "She reads and writes French.");
        _search.Summaries[laura.Id] = 1;

        var result = await SearchAsync("French");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(laura.Id, person.GetProperty("id").GetGuid());
        Assert.Equal("Laura Callahan", person.GetProperty("name").GetString());
        Assert.Equal("She reads and writes French.", person.GetProperty("summary").GetString());
        Assert.Equal(JsonValueKind.Null, person.GetProperty("jobs").ValueKind);
    }

    [Fact]
    public async Task Only_the_jobs_that_match_are_named_and_a_summary_that_does_not_is_left_out()
    {
        var pearl = SaveFixture.Resource();
        pearl.FirstName = "Pearl";
        pearl.LastName = "Pindlegrass";
        pearl.Summary = "Holds the MA degree in Education";
        var teaching = SaveFixture.Job(pearl.Id, new DateOnly(1989, 6, 22), new DateOnly(1995, 8, 4));
        teaching.Company = "Reynolds School District";
        var other = SaveFixture.Job(pearl.Id, new DateOnly(1996, 9, 1), new DateOnly(1997, 6, 16));
        other.Company = "Somewhere Else";
        _db.Store(pearl, teaching, other);
        _search.Jobs.Add(new JobMatch(teaching.Id, pearl.Id, 1));

        var result = await SearchAsync("German");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(pearl.Id, person.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, person.GetProperty("summary").ValueKind);
        var job = Assert.Single(person.GetProperty("jobs").EnumerateArray());
        Assert.Equal("Reynolds School District", job.GetProperty("Company").GetString());
    }

    /// <summary>
    /// A person's score is their summary's plus their best job's, not all their jobs': Zoe's two
    /// jobs of 2 would put her (1 + 2 + 2 = 5) ahead of Ann (4) if they all counted.
    /// </summary>
    [Fact]
    public async Task A_persons_score_is_the_summary_plus_the_best_job()
    {
        var ann = Person("Ann", "Adams", "x");
        var zoe = Person("Zoe", "Young", "x");
        var cy = Person("Cy", "Brown", "x");
        var zoesJobs = Jobs(zoe, 2);
        _search.Summaries[ann.Id] = 4;
        _search.Summaries[zoe.Id] = 1;
        _search.Jobs.Add(new JobMatch(zoesJobs[0].Id, zoe.Id, 2));
        _search.Jobs.Add(new JobMatch(zoesJobs[1].Id, zoe.Id, 2));
        _search.Summaries[cy.Id] = 2;

        var result = await SearchAsync("French");

        Assert.Equal([ann.Id, zoe.Id, cy.Id], Ids(result));
    }

    [Fact]
    public async Task Equal_scores_are_in_order_of_last_and_first_name()
    {
        var zoe = Person("Zoe", "Adams", "x");
        var ann = Person("Ann", "Adams", "x");
        var bob = Person("Bob", "Brown", "x");
        foreach (var person in new[] { zoe, ann, bob })
        {
            _search.Summaries[person.Id] = 1;
        }

        var result = await SearchAsync("French");

        Assert.Equal([ann.Id, zoe.Id, bob.Id], Ids(result));
    }

    [Fact]
    public async Task Returns_at_most_the_limit_and_says_how_many_matched()
    {
        foreach (var name in new[] { "Ann", "Bob", "Cy" })
        {
            _search.Summaries[Person(name, "Lee", "x").Id] = 1;
        }

        var result = await SearchAsync("French", limit: 2);

        Assert.Equal(3, result.GetProperty("matched").GetInt32());
        Assert.Equal(2, result.GetProperty("returned").GetInt32());
        Assert.Equal(2, result.GetProperty("people").GetArrayLength());
    }

    /// <summary>
    /// The people come from the tenant-filtered entity set, so even a search that returned another
    /// company's people (the real ones can't) shows none of them.
    /// </summary>
    [Fact]
    public async Task Another_tenants_people_are_left_out_even_if_the_search_returns_them()
    {
        var other = Guid.NewGuid();
        _db.Store(new Tenant { Id = other, Name = "Other", EmailDomain = "other.test" });
        var theirs = SaveFixture.Resource();
        theirs.TenantId = other;
        _db.StoreFor(other, theirs);
        _search.Summaries[theirs.Id] = 1;

        var result = await SearchAsync("French");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
    }

    private StaffingResource Person(string first, string last, string summary)
    {
        var resource = SaveFixture.Resource();
        resource.FirstName = first;
        resource.LastName = last;
        resource.Summary = summary;
        _db.Store(resource);
        return resource;
    }

    private List<WorkExperienceItem> Jobs(StaffingResource person, int count)
    {
        var jobs = Enumerable.Range(0, count)
            .Select(i => SaveFixture.Job(person.Id, new DateOnly(2000 + i, 1, 1), new DateOnly(2000 + i, 12, 31)))
            .ToList();
        _db.Store([.. jobs]);
        return jobs;
    }

    private static Guid[] Ids(JsonElement result) =>
        [.. result.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("id").GetGuid())];

    private async Task<JsonElement> SearchAsync(string text, int limit = 30)
    {
        using var context = _db.NewContext();
        return JsonSerializer.SerializeToElement(await new StaffingResourceTools(context, _search).SearchFreeText(text, limit));
    }
}
