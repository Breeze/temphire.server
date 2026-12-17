using TempHire.Model;
using TempHire.Server.FreeTextSearch;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// The staffing resources' free text searched with SQL Server Full-Text Search
/// (<see cref="StaffingResourceFullTextSearch"/>), which Program.cs registers with
/// <c>FreeTextSearch:UseFullTextSearch</c> on: words in the people's summaries and in the
/// descriptions of their past jobs.  Full-Text Search, so on SQL Server
/// (<see cref="SqlServerDatabase"/>), not SQLite; each test has a company of its own.  The keyword
/// search, registered with the setting off, is in <see cref="StaffingResourceKeywordSearchTests"/>;
/// what the tool does with the matches is in <see cref="StaffingResourceFreeTextSearchToolTests"/>.
/// </summary>
public sealed class StaffingResourceFullTextSearchTests(SqlServerDatabase db) : IClassFixture<SqlServerDatabase>
{
    private readonly Guid _tenant = db.NewTenant();

    [Fact]
    public void Says_it_searches_with_Full_Text_Search()
    {
        var search = new StaffingResourceFullTextSearch(null!);

        Assert.Equal("fullText", search.Strategy);
        Assert.Contains("Full-Text Search", search.Note);
    }

    [SqlServerFact]
    public async Task Finds_a_word_in_the_summary_whatever_its_case()
    {
        var laura = await PersonAsync("She reads and writes French.");
        await PersonAsync("Data analyst");

        var matches = await FindAsync("french");

        Assert.Equal(laura.Id, Assert.Single(matches.SummaryScores).Key);
        Assert.Empty(matches.Jobs);
    }

    [SqlServerFact]
    public async Task Takes_a_question_in_plain_words()
    {
        var laura = await PersonAsync("She reads and writes French.");
        await PersonAsync("Data analyst");

        var matches = await FindAsync("Who on our staff can speak French?");

        Assert.Equal(laura.Id, Assert.Single(matches.SummaryScores).Key);
    }

    [SqlServerFact]
    public async Task Finds_other_forms_of_a_word()
    {
        var laura = await PersonAsync("She speaks French.");

        var matches = await FindAsync("speak");

        Assert.Equal(laura.Id, Assert.Single(matches.SummaryScores).Key);
    }

    [SqlServerFact]
    public async Task Finds_a_word_only_in_a_job_description_and_whose_job_it_is()
    {
        var pearl = SaveFixture.Resource();
        pearl.Summary = "Holds the MA degree in Education";
        var teaching = SaveFixture.Job(pearl.Id, new DateOnly(1989, 6, 22), new DateOnly(1995, 8, 4));
        teaching.Description = "Pennsylvania Foreign Language (German) Teacher Certification";
        var other = SaveFixture.Job(pearl.Id, new DateOnly(1996, 9, 1), new DateOnly(1997, 6, 16));
        await db.StoreAsync(_tenant, pearl, teaching, other);

        var matches = await FindAsync("German");

        Assert.Empty(matches.SummaryScores);
        var job = Assert.Single(matches.Jobs);
        Assert.Equal(teaching.Id, job.Id);
        Assert.Equal(pearl.Id, job.StaffingResourceId);
    }

    [SqlServerFact]
    public async Task A_better_match_scores_higher()
    {
        var one = await PersonAsync("Fluent in French.");
        var both = await PersonAsync("Fluent in French and German.");

        var matches = await FindAsync("fluent in French and German");

        Assert.True(matches.SummaryScores[both.Id] > matches.SummaryScores[one.Id]);
    }

    [SqlServerFact]
    public async Task Another_tenants_summaries_and_jobs_are_not_found()
    {
        var theirs = SaveFixture.Resource();
        theirs.Summary = "Speaks French.";
        var theirJob = SaveFixture.Job(theirs.Id, new DateOnly(2001, 1, 1), new DateOnly(2002, 1, 1));
        theirJob.Description = "Taught French";
        await db.StoreAsync(db.NewTenant(), theirs, theirJob);

        var matches = await FindAsync("French");

        Assert.Empty(matches.SummaryScores);
        Assert.Empty(matches.Jobs);
    }

    private async Task<StaffingResource> PersonAsync(string summary)
    {
        var resource = SaveFixture.Resource();
        resource.Summary = summary;
        await db.StoreAsync(_tenant, resource);
        return resource;
    }

    private async Task<StaffingResourceTextMatches> FindAsync(string text)
    {
        using var context = db.NewContext(_tenant);
        return await new StaffingResourceFullTextSearch(context).FindAsync(text, CancellationToken.None);
    }
}
