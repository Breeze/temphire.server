using TempHire.Model;
using TempHire.Server.FreeTextSearch;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// The keyword search of the staffing resources' free text (<see cref="StaffingResourceKeywordSearch"/>),
/// which Program.cs registers with <c>FreeTextSearch:UseFullTextSearch</c> off, the default.  It
/// needs no Full-Text Search, so it runs on SQLite.  The same questions as
/// <see cref="StaffingResourceFullTextSearchTests"/>; what the tool does with the matches is in
/// <see cref="StaffingResourceFreeTextSearchToolTests"/>, how a text becomes words in
/// <see cref="SearchWordsTests"/>.
/// </summary>
public sealed class StaffingResourceKeywordSearchTests : IDisposable
{
    private readonly SaveFixture _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Says_it_searches_by_keyword_and_that_matches_may_be_missing()
    {
        var search = new StaffingResourceKeywordSearch(null!);

        Assert.Equal("keyword", search.Strategy);
        Assert.Contains("no SQL Server Full-Text Search", search.Note);
    }

    [Fact]
    public async Task Finds_a_word_in_the_summary_whatever_its_case()
    {
        var laura = Person("Laura", "Callahan", "She reads and writes French.");
        Person("Ann", "Lee", "Data analyst");

        var matches = await FindAsync("french");

        Assert.Equal(laura.Id, Assert.Single(matches.SummaryScores).Key);
        Assert.Empty(matches.Jobs);
    }

    [Fact]
    public async Task Takes_a_question_in_plain_words()
    {
        var laura = Person("Laura", "Callahan", "She reads and writes French.");
        Person("Ann", "Lee", "Data analyst");

        var matches = await FindAsync("Who on our staff can speak French?");

        Assert.Equal(laura.Id, Assert.Single(matches.SummaryScores).Key);
    }

    [Theory]
    [InlineData("speak")]
    [InlineData("speaking")]
    public async Task Finds_other_forms_of_a_word_with_the_same_stem(string text)
    {
        var laura = Person("Laura", "Callahan", "She speaks French.");

        var matches = await FindAsync(text);

        Assert.Equal(laura.Id, Assert.Single(matches.SummaryScores).Key);
    }

    [Fact]
    public async Task Finds_a_word_only_in_a_job_description_and_whose_job_it_is()
    {
        var pearl = SaveFixture.Resource();
        pearl.Summary = "Holds the MA degree in Education";
        var teaching = SaveFixture.Job(pearl.Id, new DateOnly(1989, 6, 22), new DateOnly(1995, 8, 4));
        teaching.Description = "Pennsylvania Foreign Language (German) Teacher Certification";
        var other = SaveFixture.Job(pearl.Id, new DateOnly(1996, 9, 1), new DateOnly(1997, 6, 16));
        _db.Store(pearl, teaching, other);

        var matches = await FindAsync("German");

        Assert.Empty(matches.SummaryScores);
        var job = Assert.Single(matches.Jobs);
        Assert.Equal(teaching.Id, job.Id);
        Assert.Equal(pearl.Id, job.StaffingResourceId);
    }

    [Fact]
    public async Task Scores_one_point_per_word_found()
    {
        var ann = Person("Ann", "Adams", "Fluent in French.");
        var zoe = Person("Zoe", "Young", "Fluent in French and German.");
        var job = SaveFixture.Job(zoe.Id, new DateOnly(2001, 1, 1), new DateOnly(2002, 1, 1));
        job.Description = "Translated contracts from German";
        _db.Store(job);

        var matches = await FindAsync("fluent in French and German");

        Assert.Equal(2, matches.SummaryScores[ann.Id]);
        Assert.Equal(3, matches.SummaryScores[zoe.Id]);
        Assert.Equal(1, Assert.Single(matches.Jobs).Score);
    }

    [Fact]
    public async Task Like_wildcards_in_the_text_match_nothing_extra()
    {
        Person("Ann", "Lee", "Data analyst");

        var matches = await FindAsync("x%y");

        Assert.Empty(matches.SummaryScores);
    }

    [Fact]
    public async Task Only_common_words_find_nothing()
    {
        Person("Ann", "Lee", "Data analyst who can code");

        var matches = await FindAsync("who can");

        Assert.Empty(matches.SummaryScores);
        Assert.Empty(matches.Jobs);
    }

    [Fact]
    public async Task Another_tenants_summaries_and_jobs_are_not_found()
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

        var matches = await FindAsync("French");

        Assert.Empty(matches.SummaryScores);
        Assert.Empty(matches.Jobs);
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

    private async Task<StaffingResourceTextMatches> FindAsync(string text)
    {
        using var context = _db.NewContext();
        return await new StaffingResourceKeywordSearch(context).FindAsync(text, CancellationToken.None);
    }
}
