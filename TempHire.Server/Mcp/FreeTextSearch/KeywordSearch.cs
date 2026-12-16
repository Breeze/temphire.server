using Microsoft.EntityFrameworkCore;
using TempHire.Model;

namespace TempHire.Server.Mcp.FreeTextSearch;

/// <summary>
/// A ranked keyword search, for a database without Full-Text Search (LocalDB, the default): what
/// <c>search_free_text</c> uses unless <see cref="FreeTextSearchOptions.UseFullTextSearch"/> is on.
///
/// <para>
/// The text is broken into words; common words ("who", "can", "the") are left out, and each word
/// loses an ending such as -s, -ed or -ing, so that "speaks" and "speak" both find "speaks" and
/// "speaking".  Each word is then looked for, case-insensitively, anywhere in the summaries and the
/// job descriptions (<c>LIKE '%word%'</c>), through the tenant-filtered entity sets.  A summary or
/// job scores one point per word it contains.  Cruder than Full-Text Search: no other forms beyond
/// those endings ("spoke" doesn't find "speaks"), a word can match inside another ("art" in
/// "start"), and no index, so every search reads every summary and job description.  Fine for a
/// sample's few hundred people.
/// </para>
/// </summary>
public sealed class KeywordSearch(TempHireDbContext db) : IFreeTextSearch
{
    /// <summary>The most words a search looks for; one query per word and table.</summary>
    internal const int MaxWords = 8;

    private readonly TempHireDbContext _db = db;

    public string Strategy => "keyword";

    public string Note =>
        "Keyword search: this database has no SQL Server Full-Text Search, so only the words as written " +
        "(and simple forms such as plurals) were matched, and people are ranked by how many of the words " +
        "they match. Some matches may be missing.";

    public async Task<FreeTextMatches> FindAsync(string text, CancellationToken cancellationToken)
    {
        var summaryScores = new Dictionary<Guid, int>();
        var jobs = new Dictionary<Guid, JobMatch>();

        foreach (var word in Words(text))
        {
            // Only letters and digits (see Words), so nothing in the pattern needs escaping.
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

        return new FreeTextMatches(summaryScores, [.. jobs.Values]);
    }

    /// <summary>
    /// The words to look for: letters and digits only, lowercase, without one-letter and common
    /// words, each cut to its stem, at most <see cref="MaxWords"/>.  None for a text of only common
    /// words ("who can"): looking for those would find nearly everyone.
    /// </summary>
    internal static IReadOnlyList<string> Words(string text)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var c in text + " ")
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }

        return words
            .Where(w => w.Length > 1 && !CommonWords.Contains(w))
            .Select(Stem)
            .Distinct()
            .Take(MaxWords)
            .ToList();
    }

    /// <summary>
    /// The word without an ending that its other forms don't share: "speaks", "speaking" and
    /// "speaker" (not cut) all contain "speak".  Only when at least three letters are left.
    /// </summary>
    internal static string Stem(string word)
    {
        foreach (var ending in (ReadOnlySpan<string>)["ing", "ed", "es", "s"])
        {
            if (word.EndsWith(ending, StringComparison.Ordinal) && word.Length - ending.Length >= 3
                && !(ending == "s" && word.EndsWith("ss", StringComparison.Ordinal)))
            {
                return word[..^ending.Length];
            }
        }
        return word;
    }

    /// <summary>Words that say nothing about a person: how a question is asked, not what it asks for.</summary>
    private static readonly HashSet<string> CommonWords =
    [
        "a", "about", "all", "an", "and", "any", "anybody", "anyone", "are", "as", "at", "be", "been", "but", "by",
        "can", "could", "did", "do", "does", "employee", "employees", "find", "for", "from", "has", "have", "he",
        "her", "him", "his", "how", "if", "in", "into", "is", "it", "its", "know", "knows", "list", "me", "my", "of",
        "on", "or", "our", "people", "person", "she", "show", "some", "somebody", "someone", "staff", "that", "the",
        "their", "them", "there", "these", "they", "this", "those", "to", "us", "was", "we", "were", "what", "when",
        "where", "which", "who", "whom", "whose", "why", "will", "with", "would", "you", "your"
    ];
}
