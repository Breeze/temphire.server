namespace TempHire.Server.Mcp.FreeTextSearch;

/// <summary>
/// A way to search the free text, each staffing resource's <c>Summary</c> and each job's
/// <c>Description</c>, for <c>search_free_text</c> (<see cref="StaffingTools.SearchFreeText"/>).
/// It only finds and scores the matches; the tool turns them into people, best first.
///
/// <para>
/// Two of them: <see cref="FullTextSearch"/> (SQL Server Full-Text Search) and
/// <see cref="KeywordSearch"/> (word by word, on any database).  Both query through the
/// tenant-filtered entity sets, so they only find the caller's company's rows.
/// </para>
/// </summary>
public interface IFreeTextSearch
{
    /// <summary>What the tool reports as <c>searchStrategy</c>: <c>fullText</c> or <c>keyword</c>.</summary>
    string Strategy { get; }

    /// <summary>What the tool tells the model about how it searched, and so how far to trust the result.</summary>
    string Note { get; }

    /// <param name="text">What to look for, in plain words; trimmed, with at least one letter or digit.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    Task<FreeTextMatches> FindAsync(string text, CancellationToken cancellationToken);
}

/// <summary>
/// The matches of a search: the summaries that match, by person, and the jobs that match.  A
/// higher score is a better match; the scores of one search compare, those of two strategies don't.
/// </summary>
public sealed record FreeTextMatches(IReadOnlyDictionary<Guid, int> SummaryScores, IReadOnlyList<JobMatch> Jobs);

/// <summary>A job whose description matches, whose it is, and how well it matches.</summary>
public sealed record JobMatch(Guid Id, Guid StaffingResourceId, int Score);
