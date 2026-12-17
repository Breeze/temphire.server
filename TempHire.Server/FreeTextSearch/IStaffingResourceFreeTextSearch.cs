namespace TempHire.Server.FreeTextSearch;

/// <summary>
/// A way to search the staffing resources' free text, each person's <c>Summary</c> and each job's
/// <c>Description</c>, for the MCP tool <c>staffing_resource_free_text_search</c>
/// (<see cref="Mcp.StaffingResourceTools.SearchFreeText"/>).  It only finds and scores the matches;
/// the tool turns them into people, best first.
///
/// <para>
/// Two of them: <see cref="StaffingResourceFullTextSearch"/> (SQL Server Full-Text Search) and
/// <see cref="StaffingResourceKeywordSearch"/> (word by word, on any database).  Program.cs registers
/// one of them, per <see cref="FreeTextSearchOptions.UseFullTextSearch"/>, so the tool doesn't know
/// which it gets, and its tests can give it a stand-in.  Both query through the tenant-filtered
/// entity sets, so they only find the caller's company's rows.
/// </para>
/// <para>
/// Specific to staffing resources: another entity's free text (a workspace of its own) gets an
/// interface and two implementations of its own, which can share <see cref="SearchWords"/> and
/// <see cref="FreeTextSearchOptions"/>.
/// </para>
/// </summary>
public interface IStaffingResourceFreeTextSearch
{
    /// <summary>What the tool reports as <c>searchStrategy</c>: <c>fullText</c> or <c>keyword</c>.</summary>
    string Strategy { get; }

    /// <summary>What the tool tells the model about how it searched, and so how far to trust the result.</summary>
    string Note { get; }

    /// <param name="text">What to look for, in plain words; trimmed, with at least one letter or digit.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    Task<StaffingResourceTextMatches> FindAsync(string text, CancellationToken cancellationToken);
}

/// <summary>
/// The matches of a search: the summaries that match, by person, and the jobs that match.  A
/// higher score is a better match; the scores of one search compare, those of two strategies don't.
/// </summary>
public sealed record StaffingResourceTextMatches(IReadOnlyDictionary<Guid, int> SummaryScores, IReadOnlyList<JobMatch> Jobs);

/// <summary>A job whose description matches, whose it is, and how well it matches.</summary>
public sealed record JobMatch(Guid Id, Guid StaffingResourceId, int Score);
