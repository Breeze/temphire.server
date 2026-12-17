using TempHire.Server.FreeTextSearch;

namespace TempHire.Server.Tests;

/// <summary>
/// A stand-in for the staffing resources' free-text search, for tests of the tool that uses it
/// (<see cref="StaffingResourceFreeTextSearchToolTests"/>) and of hosts that need one registered.
/// It returns the matches a test gives it, whatever the text, and remembers the texts it was asked
/// for.  The real searches are tested on their own: <see cref="StaffingResourceKeywordSearchTests"/>
/// and <see cref="StaffingResourceFullTextSearchTests"/>.
/// </summary>
public sealed class FakeStaffingResourceFreeTextSearch : IStaffingResourceFreeTextSearch
{
    /// <summary>The texts the tool searched for, in order.</summary>
    public List<string> Texts { get; } = [];

    /// <summary>The summaries that match, by person, with their scores.</summary>
    public Dictionary<Guid, int> Summaries { get; } = [];

    /// <summary>The jobs that match.</summary>
    public List<JobMatch> Jobs { get; } = [];

    public string Strategy => "fake";

    public string Note => "A stand-in search.";

    public Task<StaffingResourceTextMatches> FindAsync(string text, CancellationToken cancellationToken)
    {
        Texts.Add(text);
        return Task.FromResult(new StaffingResourceTextMatches(Summaries, Jobs));
    }
}
