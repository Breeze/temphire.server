namespace TempHire.Server.Mcp;

/// <summary>
/// How Quinn's <c>search_free_text</c> searches the free text (summaries and job descriptions): the
/// <c>FreeTextSearch</c> section of appsettings.
///
/// <para>
/// Off by default, so TempHire runs on LocalDB, which has no Full-Text Search: the tool then uses
/// <see cref="FreeTextSearch.KeywordSearch"/>.  On, it uses SQL Server Full-Text Search
/// (<see cref="FreeTextSearch.FullTextSearch"/>), and the server creates the full-text indexes at
/// startup (<c>FullTextIndexes</c>); the instance must have Full-Text Search installed, or the
/// server stops at startup and says so.
/// </para>
/// </summary>
public sealed class FreeTextSearchOptions
{
    public const string SectionName = "FreeTextSearch";

    /// <summary>Whether to search with SQL Server Full-Text Search rather than by keyword.</summary>
    public bool UseFullTextSearch { get; set; }
}
