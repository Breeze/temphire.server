using System.Text.Json;
using TempHire.Model;
using TempHire.Server.Mcp;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// Quinn's <c>search_free_text</c> (<see cref="StaffingTools.SearchFreeText"/>): words in the
/// people's summaries and in the descriptions of their past jobs, where languages, degrees and
/// certifications are written down rather than listed as skills.
/// </summary>
public sealed class FreeTextSearchTests : IDisposable
{
    private readonly SaveFixture _db = new();

    public void Dispose() => _db.Dispose();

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
        Assert.Equal(["french"], person.GetProperty("matchedTerms").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public async Task Finds_a_word_only_in_a_job_description_and_names_that_job()
    {
        var pearl = Person("Pearl", "Pindlegrass", "Holds the MA degree in Education");
        var teaching = SaveFixture.Job(pearl.Id, new DateOnly(1989, 6, 22), new DateOnly(1995, 8, 4));
        teaching.Company = "Reynolds School District";
        teaching.Description = "Pennsylvania Foreign Language (German) Teacher Certification";
        var other = SaveFixture.Job(pearl.Id, new DateOnly(1996, 9, 1), new DateOnly(1997, 6, 16));
        _db.Store(teaching, other);

        var result = await SearchAsync("German");

        var person = Assert.Single(result.GetProperty("people").EnumerateArray());
        Assert.Equal(pearl.Id, person.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, person.GetProperty("summary").ValueKind);
        var job = Assert.Single(person.GetProperty("jobs").EnumerateArray());
        Assert.Equal("Reynolds School District", job.GetProperty("Company").GetString());
    }

    [Fact]
    public async Task People_with_more_of_the_words_come_first()
    {
        Person("Ann", "Adams", "Fluent in French.");
        var both = Person("Zoe", "Young", "Fluent in French and German.");

        var result = await SearchAsync("French, German");

        Assert.Equal(2, result.GetProperty("matched").GetInt32());
        var first = result.GetProperty("people").EnumerateArray().First();
        Assert.Equal(both.Id, first.GetProperty("id").GetGuid());
        Assert.Equal(2, first.GetProperty("matchedTerms").GetArrayLength());
    }

    [Fact]
    public async Task Without_a_word_to_search_for_it_says_so()
    {
        Person("Ann", "Lee", "Data analyst");

        var result = await SearchAsync(" the % _ ");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
        Assert.True(result.TryGetProperty("message", out _));
    }

    [Fact]
    public async Task Another_tenants_people_are_not_found()
    {
        var other = Guid.NewGuid();
        _db.Store(new Tenant { Id = other, Name = "Other", EmailDomain = "other.test" });
        var theirs = SaveFixture.Resource();
        theirs.Summary = "Speaks French.";
        theirs.TenantId = other;
        _db.StoreFor(other, theirs);

        var result = await SearchAsync("French");

        Assert.Equal(0, result.GetProperty("matched").GetInt32());
    }

    [Fact]
    public void The_terms_are_the_words_without_punctuation_and_common_words()
    {
        Assert.Equal(["MBA", "Berkeley"], StaffingTools.FreeTextTerms("an MBA, the (Berkeley) mba"));
        Assert.Empty(StaffingTools.FreeTextTerms(null));
    }

    [Fact]
    public void Like_wildcards_in_a_term_are_taken_literally()
    {
        Assert.Equal(@"%50\%\_off\[x]%", StaffingTools.LikePattern("50%_off[x]"));
        Assert.Equal(@"%a\\b%", StaffingTools.LikePattern(@"a\b"));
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
        return JsonSerializer.SerializeToElement(await new StaffingTools(context).SearchFreeText(text));
    }
}
