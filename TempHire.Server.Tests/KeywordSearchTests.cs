using System.Text.Json;
using Microsoft.Extensions.Options;
using TempHire.Model;
using TempHire.Server.Mcp;
using TempHire.Server.Mcp.FreeTextSearch;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// Quinn's <c>search_free_text</c> (<see cref="StaffingTools.SearchFreeText"/>) with
/// <c>FreeTextSearch:UseFullTextSearch</c> off, the default: the keyword search
/// (<see cref="KeywordSearch"/>), which needs no Full-Text Search and so runs on SQLite.  The same
/// questions as <see cref="FreeTextSearchTests"/>, with Full-Text Search on.
/// </summary>
public sealed class KeywordSearchTests : IDisposable
{
    private readonly SaveFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Says_it_searched_by_keyword_and_that_matches_may_be_missing()
    {
        Person("Laura", "Callahan", "She reads and writes French.");

        var result = await SearchAsync("French");

        Assert.Equal("keyword", result.GetProperty("searchStrategy").GetString());
        Assert.Contains("no SQL Server Full-Text Search", result.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Finds_a_word_in_the_summary_whatever_its_case()
    {
        var laura = Person("Laura", "Callahan", "She reads and writes French.");
        Person("Ann", "Lee", "Data analyst");

        var result = await SearchAsync("french");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(laura.Id, person.GetProperty("id").GetGuid());
        Assert.Equal("Laura Callahan", person.GetProperty("name").GetString());
        Assert.Equal("She reads and writes French.", person.GetProperty("summary").GetString());
        Assert.Equal(JsonValueKind.Null, person.GetProperty("jobs").ValueKind);
    }

    [Fact]
    public async Task Takes_a_question_in_plain_words()
    {
        var laura = Person("Laura", "Callahan", "She reads and writes French.");
        Person("Ann", "Lee", "Data analyst");

        var result = await SearchAsync("Who on our staff can speak French?");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(laura.Id, person.GetProperty("id").GetGuid());
    }

    [Theory]
    [InlineData("speak")]
    [InlineData("speaking")]
    public async Task Finds_other_forms_of_a_word_with_the_same_stem(string text)
    {
        var laura = Person("Laura", "Callahan", "She speaks French.");

        var result = await SearchAsync(text);

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(laura.Id, person.GetProperty("id").GetGuid());
    }

    [Fact]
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
        _db.Store(pearl, teaching, other);

        var result = await SearchAsync("German");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(pearl.Id, person.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, person.GetProperty("summary").ValueKind);
        var job = Assert.Single(person.GetProperty("jobs").EnumerateArray());
        Assert.Equal("Reynolds School District", job.GetProperty("Company").GetString());
    }

    [Fact]
    public async Task People_who_match_more_words_come_first()
    {
        Person("Ann", "Adams", "Fluent in French.");
        var both = Person("Zoe", "Young", "Fluent in French and German.");

        var result = await SearchAsync("fluent in French and German");

        Assert.Equal(2, result.GetProperty("matched").GetInt32());
        var first = result.GetProperty("people").EnumerateArray().First();
        Assert.Equal(both.Id, first.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task A_summary_and_a_job_both_count()
    {
        Person("Ann", "Adams", "Speaks French.");
        var zoe = SaveFixture.Resource();
        zoe.FirstName = "Zoe";
        zoe.LastName = "Young";
        zoe.Summary = "Speaks French.";
        var job = SaveFixture.Job(zoe.Id, new DateOnly(2001, 1, 1), new DateOnly(2002, 1, 1));
        job.Description = "Translated contracts from French";
        _db.Store(zoe, job);

        var result = await SearchAsync("French");

        Assert.Equal(zoe.Id, result.GetProperty("people").EnumerateArray().First().GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Without_a_word_to_search_for_it_says_so()
    {
        Person("Ann", "Lee", "Data analyst");

        var result = await SearchAsync(" % _ ? ");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
        Assert.True(result.TryGetProperty("message", out _));
    }

    [Fact]
    public async Task Like_wildcards_in_the_text_match_nothing_extra()
    {
        Person("Ann", "Lee", "Data analyst");

        var result = await SearchAsync("x%y");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
    }

    [Fact]
    public async Task Another_tenants_people_are_not_found()
    {
        var other = Guid.NewGuid();
        _db.Store(new Tenant { Id = other, Name = "Other", EmailDomain = "other.test" });
        var theirs = SaveFixture.Resource();
        theirs.TenantId = other;
        theirs.Summary = "Speaks French.";
        var theirJob = SaveFixture.Job(theirs.Id, new DateOnly(2001, 1, 1), new DateOnly(2002, 1, 1));
        theirJob.TenantId = other;
        theirJob.Description = "Taught French";
        _db.StoreFor(other, theirs, theirJob);

        var result = await SearchAsync("French");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
    }

    [Theory]
    [InlineData("Who on our staff can speak French?", new[] { "speak", "french" })]
    [InlineData("certified nurses", new[] { "certifi", "nurs" })]
    [InlineData("business class", new[] { "business", "class" })]
    [InlineData("C programming", new[] { "programm" })]
    [InlineData("who can", new string[0])]
    public void Words_leave_out_common_words_and_endings(string text, string[] expected)
    {
        Assert.Equal(expected, KeywordSearch.Words(text));
    }

    [Fact]
    public async Task Only_common_words_find_nobody()
    {
        Person("Ann", "Lee", "Data analyst who can code");

        var result = await SearchAsync("who can");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
    }

    [Fact]
    public void Words_are_at_most_eight()
    {
        Assert.Equal(KeywordSearch.MaxWords, KeywordSearch.Words("one two three four five six seven eight nine ten").Count);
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

    private async Task<JsonElement> SearchAsync(string text)
    {
        using var context = _db.NewContext();
        return JsonSerializer.SerializeToElement(
            await new StaffingTools(context, Options.Create(new FreeTextSearchOptions())).SearchFreeText(text));
    }
}
