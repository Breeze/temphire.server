using Microsoft.EntityFrameworkCore;
using TempHire.Model;

namespace TempHire.Server.FreeTextSearch;

/// <summary>
/// The staffing resources' free text searched by keyword, for a database without Full-Text Search
/// (LocalDB, the default): what Program.cs registers unless
/// <see cref="FreeTextSearchOptions.UseFullTextSearch"/> is on.
///
/// <para>
/// The text becomes words through <see cref="SearchWords"/> (no common words, endings such as -s,
/// -ed or -ing cut off).  Each word is then looked for, case-insensitively, anywhere in the
/// summaries and the job descriptions (<c>LIKE '%word%'</c>), through the tenant-filtered entity
/// sets.  A summary or job scores one point per word it contains.  Cruder than Full-Text Search: no
/// other forms beyond those endings ("spoke" doesn't find "speaks"), a word can match inside another
/// ("art" in "start"), and no index, so every search reads every summary and job description.  Fine
/// for a sample's few hundred people.
/// </para>
/// </summary>
public sealed class StaffingResourceKeywordSearch(TempHireDbContext db) : IStaffingResourceFreeTextSearch
{
    private readonly TempHireDbContext _db = db;

    public string Strategy => "keyword";

    public string Note =>
        "Keyword search: this database has no SQL Server Full-Text Search, so only the words as written " +
        "(and simple forms such as plurals) were matched, and people are ranked by how many of the words " +
        "they match. Some matches may be missing.";

    public async Task<StaffingResourceTextMatches> FindAsync(string text, CancellationToken cancellationToken)
    {
        var summaryScores = new Dictionary<Guid, int>();
        var jobs = new Dictionary<Guid, JobMatch>();

        foreach (var word in SearchWords.Of(text))
        {
            // Only letters and digits (see SearchWords), so nothing in the pattern needs escaping.
            var pattern = $"%{word}%";

            var people = await _db.StaffingResources.AsNoTracking()
                .Where(r => EF.Functions.Like(r.Summary, pattern))
                .Select(r => r.Id)
                .ToListAsync(cancellationToken);
            foreach (var id in people)
            {
                summaryScores[id] = summaryScores.GetValueOrDefault(id) + 1;
            }

            var jobHits = await _db.WorkExperienceItems.AsNoTracking()
                .Where(w => EF.Functions.Like(w.Description, pattern))
                .Select(w => new { w.Id, w.StaffingResourceId })
                .ToListAsync(cancellationToken);
            foreach (var job in jobHits)
            {
                jobs[job.Id] = new JobMatch(job.Id, job.StaffingResourceId, (jobs.GetValueOrDefault(job.Id)?.Score ?? 0) + 1);
            }
        }

        return new StaffingResourceTextMatches(summaryScores, [.. jobs.Values]);
    }
}
