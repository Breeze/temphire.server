using Microsoft.EntityFrameworkCore;
using TempHire.Model;

namespace TempHire.Server.FreeTextSearch;

/// <summary>
/// The staffing resources' free text searched with SQL Server Full-Text Search, through
/// <c>FREETEXTTABLE</c> and the full-text indexes that <c>FullTextIndexes</c> creates at startup when
/// <see cref="FreeTextSearchOptions.UseFullTextSearch"/> is on (Program.cs registers this class then).
///
/// <para>
/// The whole text goes to SQL Server, which breaks it into words, leaves out the noise words,
/// matches the forms of each word ("speak" finds "speaks") and ranks each summary and job
/// description by how well it matches.  The ranks come from <c>FREETEXTTABLE</c> as a
/// <c>SqlQuery</c>, joined in LINQ to the entity sets, so the tenant filter still applies.  The
/// indexes follow changes in the background, so a summary saved a moment ago may not be found yet.
/// </para>
/// </summary>
public sealed class StaffingResourceFullTextSearch(TempHireDbContext db) : IStaffingResourceFreeTextSearch
{
    private readonly TempHireDbContext _db = db;

    public string Strategy => "fullText";

    public string Note =>
        "Searched with SQL Server Full-Text Search: other forms of each word count too, and the best matches come first.";

    public async Task<StaffingResourceTextMatches> FindAsync(string text, CancellationToken cancellationToken)
    {
        var summaryScores = await _db.StaffingResources.AsNoTracking()
            .Join(_db.Database.SqlQuery<FreeTextRank>(
                    $"SELECT [KEY] AS [Id], [RANK] AS [Rank] FROM FREETEXTTABLE([StaffingResources], [Summary], {text})"),
                r => r.Id, hit => hit.Id, (r, hit) => new { r.Id, hit.Rank })
            .ToDictionaryAsync(h => h.Id, h => h.Rank, cancellationToken);

        var jobs = await _db.WorkExperienceItems.AsNoTracking()
            .Join(_db.Database.SqlQuery<FreeTextRank>(
                    $"SELECT [KEY] AS [Id], [RANK] AS [Rank] FROM FREETEXTTABLE([WorkExperienceItems], [Description], {text})"),
                w => w.Id, hit => hit.Id, (w, hit) => new JobMatch(w.Id, w.StaffingResourceId, hit.Rank))
            .ToListAsync(cancellationToken);

        return new StaffingResourceTextMatches(summaryScores, jobs);
    }

    /// <summary>A row of <c>FREETEXTTABLE</c>: the key of a matching row, and how well it matches.</summary>
    private sealed class FreeTextRank
    {
        public Guid Id { get; set; }
        public int Rank { get; set; }
    }
}
