namespace TempHire.Server.FreeTextSearch;

/// <summary>
/// How Quinn's free-text searches search (for now <c>staffing_resource_free_text_search</c>, over
/// summaries and job descriptions): the <c>FreeTextSearch</c> section of appsettings.  Program.cs
/// reads it to register the search each tool is given.
///
/// <para>
/// Off by default, so TempHire runs on LocalDB, which has no Full-Text Search: Program.cs then
/// registers <see cref="StaffingResourceKeywordSearch"/>.  On, it registers SQL Server Full-Text
/// Search (<see cref="StaffingResourceFullTextSearch"/>), and the server creates the full-text
/// indexes at startup (<c>FullTextIndexes</c>); the instance must have Full-Text Search installed,
/// or the server stops at startup and says so.  One setting for every entity's search: it says
/// what the database can do, not how one entity is searched.
/// </para>
/// </summary>
public sealed class FreeTextSearchOptions
{
    public const string SectionName = "FreeTextSearch";

    /// <summary>Whether to search with SQL Server Full-Text Search rather than by keyword.</summary>
    public bool UseFullTextSearch { get; set; }
}
