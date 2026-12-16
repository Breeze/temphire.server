using System.Text.Json;
using Microsoft.Extensions.Options;
using TempHire.Model;
using TempHire.Server.Mcp;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// Quinn's <c>search_free_text</c> (<see cref="StaffingTools.SearchFreeText"/>) with
/// <c>FreeTextSearch:UseFullTextSearch</c> on: words in the people's summaries and in the
/// descriptions of their past jobs, where languages, degrees and certifications are written down
/// rather than listed as skills.  SQL Server Full-Text Search, so on SQL Server
/// (<see cref="SqlServerDatabase"/>), not SQLite; each test has a company of its own.  The keyword
/// search, used with the setting off, is in <see cref="KeywordSearchTests"/>.
/// </summary>
public sealed class FreeTextSearchTests(SqlServerDatabase db) : IClassFixture<SqlServerDatabase>
{
    private readonly Guid _tenant = db.NewTenant();

    [SqlServerFact]
    public async Task Says_it_searched_with_Full_Text_Search()
    {
        await PersonAsync("Laura", "Callahan", "She reads and writes French.");

        var result = await SearchAsync("French");

        Assert.Equal("fullText", result.GetProperty("searchStrategy").GetString());
        Assert.Contains("Full-Text Search", result.GetProperty("note").GetString());
    }

    [SqlServerFact]
    public async Task Finds_a_word_in_the_summary_whatever_its_case()
    {
        var laura = await PersonAsync("Laura", "Callahan", "She reads and writes French.");
        await PersonAsync("Ann", "Lee", "Data analyst");

        var result = await SearchAsync("french");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(laura.Id, person.GetProperty("id").GetGuid());
        Assert.Equal("Laura Callahan", person.GetProperty("name").GetString());
        Assert.Equal("She reads and writes French.", person.GetProperty("summary").GetString());
        Assert.Equal(JsonValueKind.Null, person.GetProperty("jobs").ValueKind);
    }

    [SqlServerFact]
    public async Task Takes_a_question_in_plain_words()
    {
        var laura = await PersonAsync("Laura", "Callahan", "She reads and writes French.");
        await PersonAsync("Ann", "Lee", "Data analyst");

        var result = await SearchAsync("Who on our staff can speak French?");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(laura.Id, person.GetProperty("id").GetGuid());
    }

    [SqlServerFact]
    public async Task Finds_other_forms_of_a_word()
    {
        var laura = await PersonAsync("Laura", "Callahan", "She speaks French.");

        var result = await SearchAsync("speak");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(laura.Id, person.GetProperty("id").GetGuid());
    }

    [SqlServerFact]
    public async Task Finds_a_word_only_in_a_job_description_and_names_that_job()
    {
        var pearl = SaveFixture.Resource();
        pearl.FirstName = "Pearl";
        pearl.LastName = "Pindlegrass";
        pearl.Summary = "Holds the MA degree in Education";
        var teaching = SaveFixture.Job(pearl.Id, new DateOnly(1989, 6, 22), new DateOnly(1995, 8, 4));
        teaching.Company = "Reynolds School District";
        teaching.Description = "Pennsylvania Foreign Language (German) Teacher Certification";
        var other = SaveFixture.Job(pearl.Id, new DateOnly(1996, 9, 1), new DateOnly(1997, 6, 16));
        await db.StoreAsync(_tenant, pearl, teaching, other);

        var result = await SearchAsync("German");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(pearl.Id, person.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, person.GetProperty("summary").ValueKind);
        var job = Assert.Single(person.GetProperty("jobs").EnumerateArray());
        Assert.Equal("Reynolds School District", job.GetProperty("Company").GetString());
    }

    [SqlServerFact]
    public async Task People_who_match_better_come_first()
    {
        await PersonAsync("Ann", "Adams", "Fluent in French.");
        var both = await PersonAsync("Zoe", "Young", "Fluent in French and German.");

        var result = await SearchAsync("fluent in French and German");

        Assert.Equal(2, result.GetProperty("matched").GetInt32());
        var first = result.GetProperty("people").EnumerateArray().First();
        Assert.Equal(both.Id, first.GetProperty("id").GetGuid());
    }

    [SqlServerFact]
    public async Task Without_a_word_to_search_for_it_says_so()
    {
        await PersonAsync("Ann", "Lee", "Data analyst");

        var result = await SearchAsync(" % _ ? ");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
        Assert.True(result.TryGetProperty("message", out _));
    }

    [SqlServerFact]
    public async Task Another_tenants_people_are_not_found()
    {
        var theirs = SaveFixture.Resource();
        theirs.Summary = "Speaks French.";
        var theirJob = SaveFixture.Job(theirs.Id, new DateOnly(2001, 1, 1), new DateOnly(2002, 1, 1));
        theirJob.Description = "Taught French";
        await db.StoreAsync(db.NewTenant(), theirs, theirJob);

        var result = await SearchAsync("French");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
    }

    private async Task<StaffingResource> PersonAsync(string first, string last, string summary)
    {
        var resource = SaveFixture.Resource();
        resource.FirstName = first;
        resource.LastName = last;
        resource.Summary = summary;
        await db.StoreAsync(_tenant, resource);
        return resource;
    }

    private async Task<JsonElement> SearchAsync(string text)
    {
        using var context = db.NewContext(_tenant);
        return JsonSerializer.SerializeToElement(await new StaffingTools(context, Options.Create(new FreeTextSearchOptions { UseFullTextSearch = true })).SearchFreeText(text));
    }
}
