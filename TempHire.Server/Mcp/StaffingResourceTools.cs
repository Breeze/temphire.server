using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using TempHire.Model;
using TempHire.Server.FreeTextSearch;

namespace TempHire.Server.Mcp;

/// <summary>
/// The MCP server's read-only tools over the staffing resources, for Quinn (or any other MCP client
/// with a TempHire access token).  Each tool name starts with <c>staffing_resource_</c>: MCP has no
/// groups of tools, so the prefix is what keeps them apart from another workspace's tools (an
/// entity of its own, with its own tool class and prefix), and keeps them together in a list.
///
/// <para>
/// The tools are purpose-built rather than "run this SQL": each answers one kind of question, with
/// parameters a model can fill in reliably, and returns small JSON results.  They query through
/// EF Core, so <c>TempHireDbContext</c>'s global query filter limits every one of them to the
/// caller's tenant.  No tool has a tenant parameter, and the tenant comes from the access token,
/// so neither the model nor a prompt injection can widen what they see.
/// </para>
/// <para>
/// Every person in a result comes with their id (<c>id</c>, or <c>personId</c> next to
/// <c>person</c>).  The model has no use for it, but <c>ToolResultPeople</c> picks the people out
/// of the results, and the client links their names in Quinn's answer to their records.
/// </para>
/// <para>
/// A new instance is created per request, with that request's <see cref="TempHireDbContext"/>,
/// and the <see cref="IStaffingResourceFreeTextSearch"/> that Program.cs registered for
/// <c>staffing_resource_free_text_search</c>.
/// </para>
/// </summary>
[McpServerToolType]
public class StaffingResourceTools(TempHireDbContext db, IStaffingResourceFreeTextSearch freeTextSearch)
{
    private readonly TempHireDbContext _db = db;
    private readonly IStaffingResourceFreeTextSearch _freeTextSearch = freeTextSearch;

    [McpServerTool(Name = "staffing_resource_search", Title = "Search staffing resources", ReadOnly = true)]
    [Description("Finds staffing resources (the people the company places) by name, skill or location. " +
                 "Use it for any question about who has a skill or who lives somewhere. " +
                 "Returns each person's name, primary city and state, primary phone, skills and hourly rate. " +
                 "Call it with no filters to list everyone.")]
    public async Task<object> SearchStaffingResources(
        [Description("Part of the person's name, e.g. 'Garcia'")] string name = null,
        [Description("Only people with this skill, e.g. 'SQL' (see staffing_resource_list_skills)")] string skill = null,
        [Description("Only people whose primary address is in this city")] string city = null,
        [Description("Only people whose primary address is in this state: two-letter code, e.g. 'WA'")] string state = null,
        [Description("Maximum number of people to return; default 30")] int limit = 30,
        CancellationToken cancellationToken = default)
    {
        var query = _db.StaffingResources.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(name))
        {
            query = query.Where(r => (r.FirstName + " " + r.MiddleName + " " + r.LastName).Contains(name.Trim())
                                     || (r.FirstName + " " + r.LastName).Contains(name.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(skill))
        {
            query = query.Where(r => r.Skills.Any(s => s.Description.Contains(skill.Trim())));
        }

        if (!string.IsNullOrWhiteSpace(city))
        {
            query = query.Where(r => r.Addresses.Any(a => a.Primary && a.City.Contains(city.Trim())));
        }

        if (!string.IsNullOrWhiteSpace(state))
        {
            query = query.Where(r => r.Addresses.Any(a => a.Primary && a.State.ShortName == state.Trim()));
        }

        var total = await query.CountAsync(cancellationToken);
        var people = await query
            .OrderBy(r => r.LastName).ThenBy(r => r.FirstName)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(r => new
            {
                id = r.Id,
                name = FullName(r.FirstName, r.MiddleName, r.LastName),
                city = r.Addresses.Where(a => a.Primary).Select(a => a.City).FirstOrDefault(),
                state = r.Addresses.Where(a => a.Primary).Select(a => a.State.ShortName).FirstOrDefault(),
                phone = r.PhoneNumbers.Where(p => p.Primary)
                    .Select(p => p.Number).FirstOrDefault(),
                skills = r.Skills.OrderBy(s => s.Description).Select(s => s.Description).ToList(),
                hourlyRate = r.Rates.Where(x => x.RateType.Name == "hourly").Select(x => (decimal?)x.Amount).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        return new { matched = total, returned = people.Count, people };
    }

    [McpServerTool(Name = "staffing_resource_get", Title = "Get one staffing resource", ReadOnly = true)]
    [Description("Everything about one person: summary, addresses, phone numbers, rates, skills and work history. " +
                 "If the name matches several people, returns their names instead; ask again with a fuller name.")]
    public async Task<object> GetStaffingResource(
        [Description("The person's name, or part of it, e.g. 'Nancy Davolio'")] string name,
        CancellationToken cancellationToken = default)
    {
        var text = (name ?? "").Trim();
        var matches = await _db.StaffingResources.AsNoTracking()
            .Where(r => (r.FirstName + " " + r.MiddleName + " " + r.LastName).Contains(text)
                        || (r.FirstName + " " + r.LastName).Contains(text))
            .Select(r => new { r.Id, Name = FullName(r.FirstName, r.MiddleName, r.LastName) })
            .ToListAsync(cancellationToken);

        if (matches.Count == 0)
        {
            return new { found = false, message = $"Nobody named '{text}' was found." };
        }

        // "Jane Doe" also matches "Jane M Doe"; if one name is exactly what was asked for, that's the one.
        var exact = matches.Where(m => string.Equals(m.Name, text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1)
        {
            matches = exact;
        }

        if (matches.Count > 1)
        {
            return new { found = false, message = "Several people match; ask about one of them.", matches = matches.Select(m => new { id = m.Id, name = m.Name }) };
        }

        var id = matches[0].Id;

        // A split query: one SQL query for the person and one per collection.  As one query, the
        // JOINs would multiply the rows (addresses x phone numbers x rates x skills x work history),
        // and EF Core warns about it.
        return await _db.StaffingResources.AsNoTracking()
            .AsSplitQuery()
            .Where(r => r.Id == id)
            .Select(r => new
            {
                found = true,
                id = r.Id,
                name = FullName(r.FirstName, r.MiddleName, r.LastName),
                summary = r.Summary,
                addresses = r.Addresses.OrderByDescending(a => a.Primary).Select(a => new
                {
                    type = a.AddressType.DisplayName,
                    street = a.Address1 + (a.Address2 == "" || a.Address2 == null ? "" : ", " + a.Address2),
                    a.City,
                    state = a.State.ShortName,
                    zip = a.Zipcode,
                    primary = a.Primary
                }),
                phoneNumbers = r.PhoneNumbers.OrderByDescending(p => p.Primary).Select(p => new
                {
                    type = p.PhoneNumberType.Name,
                    number = p.Number,
                    primary = p.Primary
                }),
                rates = r.Rates.OrderBy(x => x.RateType.Sequence).Select(x => new { type = x.RateType.DisplayName, amountUsd = x.Amount }),
                skills = r.Skills.OrderBy(s => s.Description).Select(s => s.Description),
                workHistory = r.WorkExperience.OrderByDescending(w => w.From).Select(w => new
                {
                    w.Company,
                    position = w.PositionTitle,
                    w.Location,
                    from = w.From.Year + "-" + w.From.Month,
                    to = w.To.HasValue ? w.To.Value.Year + "-" + w.To.Value.Month : null,
                    w.Description
                })
            })
            .SingleAsync(cancellationToken);
    }

    [McpServerTool(Name = "staffing_resource_list_skills", Title = "List skills", ReadOnly = true)]
    [Description("Every skill in the staffing pool, with how many people have it, most common first. " +
                 "Only counts: to find out who has a skill, use staffing_resource_search with that skill.")]
    public async Task<object> ListSkills(CancellationToken cancellationToken = default)
    {
        var skills = await _db.Skills.AsNoTracking()
            .GroupBy(s => s.Description)
            .Select(g => new { skill = g.Key, people = g.Count() })
            .OrderByDescending(s => s.people).ThenBy(s => s.skill)
            .ToListAsync(cancellationToken);

        return new { skills };
    }

    [McpServerTool(Name = "staffing_resource_rate_statistics", Title = "Rate statistics", ReadOnly = true)]
    [Description("Lowest, average and highest rate in US dollars, overall or per state or per skill. " +
                 "Also returns the people with the highest and lowest rate.")]
    public async Task<object> RateStatistics(
        [Description("Which rate: 'hourly' (default), 'daily', 'weekly' or 'monthly'")] string rateType = "hourly",
        [Description("'none' (default) for one overall row, 'state' or 'skill' for one row each")] string groupBy = "none",
        [Description("Only people with this skill")] string skill = null,
        CancellationToken cancellationToken = default)
    {
        var type = (rateType ?? "hourly").Trim().ToLowerInvariant();
        var rates = _db.Rates.AsNoTracking().Where(x => x.RateType.Name == type);

        if (!string.IsNullOrWhiteSpace(skill))
        {
            rates = rates.Where(x => x.StaffingResource.Skills.Any(s => s.Description.Contains(skill.Trim())));
        }

        object rows = (groupBy ?? "none").Trim().ToLowerInvariant() switch
        {
            "state" => await rates
                .Select(x => new
                {
                    group = x.StaffingResource.Addresses.Where(a => a.Primary).Select(a => a.State.ShortName).FirstOrDefault(),
                    x.Amount
                })
                .GroupBy(x => x.group)
                .Select(g => new { state = g.Key, people = g.Count(), min = g.Min(x => x.Amount), average = Math.Round(g.Average(x => x.Amount), 2), max = g.Max(x => x.Amount) })
                .OrderByDescending(g => g.average)
                .ToListAsync(cancellationToken),

            "skill" => await _db.Skills.AsNoTracking()
                .SelectMany(s => s.StaffingResource.Rates.Where(x => x.RateType.Name == type), (s, x) => new { s.Description, x.Amount })
                .Where(x => string.IsNullOrWhiteSpace(skill) || x.Description.Contains(skill.Trim()))
                .GroupBy(x => x.Description)
                .Select(g => new { skill = g.Key, people = g.Count(), min = g.Min(x => x.Amount), average = Math.Round(g.Average(x => x.Amount), 2), max = g.Max(x => x.Amount) })
                .OrderByDescending(g => g.average)
                .ToListAsync(cancellationToken),

            _ => await rates
                .GroupBy(_ => 1)
                .Select(g => new { people = g.Count(), min = g.Min(x => x.Amount), average = Math.Round(g.Average(x => x.Amount), 2), max = g.Max(x => x.Amount) })
                .ToListAsync(cancellationToken)
        };

        var highest = await rates.OrderByDescending(x => x.Amount)
            .Select(x => new { id = x.StaffingResourceId, name = FullName(x.StaffingResource.FirstName, x.StaffingResource.MiddleName, x.StaffingResource.LastName), amountUsd = x.Amount })
            .FirstOrDefaultAsync(cancellationToken);
        var lowest = await rates.OrderBy(x => x.Amount)
            .Select(x => new { id = x.StaffingResourceId, name = FullName(x.StaffingResource.FirstName, x.StaffingResource.MiddleName, x.StaffingResource.LastName), amountUsd = x.Amount })
            .FirstOrDefaultAsync(cancellationToken);

        return new { rateType = type, currency = "USD", rows, highest, lowest };
    }

    [McpServerTool(Name = "staffing_resource_count_by_location", Title = "Count by location", ReadOnly = true)]
    [Description("How many staffing resources live in each state or city (by primary address), most first.")]
    public async Task<object> CountByLocation(
        [Description("'state' (default) or 'city'")] string groupBy = "state",
        CancellationToken cancellationToken = default)
    {
        var primary = _db.Addresses.AsNoTracking().Where(a => a.Primary);

        object rows = (groupBy ?? "state").Trim().ToLowerInvariant() == "city"
            ? await primary.GroupBy(a => new { a.City, a.State.ShortName })
                .Select(g => new { city = g.Key.City, state = g.Key.ShortName, people = g.Count() })
                .OrderByDescending(g => g.people).ThenBy(g => g.city)
                .ToListAsync(cancellationToken)
            : await primary.GroupBy(a => new { a.State.ShortName, a.State.Name })
                .Select(g => new { state = g.Key.ShortName, stateName = g.Key.Name, people = g.Count() })
                .OrderByDescending(g => g.people).ThenBy(g => g.state)
                .ToListAsync(cancellationToken);

        return new { total = await _db.StaffingResources.CountAsync(cancellationToken), rows };
    }

    [McpServerTool(Name = "staffing_resource_search_work_history", Title = "Search work history", ReadOnly = true)]
    [Description("Finds past jobs by company, position or location, with who held them and when.")]
    public async Task<object> SearchWorkHistory(
        [Description("Part of the company name, e.g. 'Bluewater'")] string company = null,
        [Description("Part of the position title, e.g. 'Developer'")] string position = null,
        [Description("Part of the location, e.g. 'Seattle'")] string location = null,
        [Description("Maximum number of jobs to return; default 30")] int limit = 30,
        CancellationToken cancellationToken = default)
    {
        var jobs = _db.WorkExperienceItems.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(company))
        {
            jobs = jobs.Where(w => w.Company.Contains(company.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(position))
        {
            jobs = jobs.Where(w => w.PositionTitle.Contains(position.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(location))
        {
            jobs = jobs.Where(w => w.Location.Contains(location.Trim()));
        }

        var total = await jobs.CountAsync(cancellationToken);
        var rows = await jobs
            // Current jobs (no end date) first, then the most recently ended.
            .OrderByDescending(w => w.To == null)
            .ThenByDescending(w => w.To)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(w => new
            {
                personId = w.StaffingResourceId,
                person = FullName(w.StaffingResource.FirstName, w.StaffingResource.MiddleName, w.StaffingResource.LastName),
                w.Company,
                position = w.PositionTitle,
                w.Location,
                from = w.From.Year + "-" + w.From.Month,
                to = w.To.HasValue ? w.To.Value.Year + "-" + w.To.Value.Month : null
            })
            .ToListAsync(cancellationToken);

        return new { matched = total, returned = rows.Count, jobs = rows };
    }

    /// <summary>
    /// A natural-language search of the free text: each person's summary and the descriptions of
    /// their past jobs, where languages, degrees and certifications are written down rather than
    /// listed as skills.
    ///
    /// <para>
    /// The tool doesn't know how the text is searched: it is given an
    /// <see cref="IStaffingResourceFreeTextSearch"/>, which Program.cs picks from the configuration
    /// (<see cref="FreeTextSearchOptions"/>): SQL Server Full-Text Search
    /// (<see cref="StaffingResourceFullTextSearch"/>) when it is on, a ranked keyword search
    /// (<see cref="StaffingResourceKeywordSearch"/>) on a database without it, LocalDB by default.
    /// Either scores each summary and job description; a person's score is that of their summary plus
    /// that of their best-matching job, and people with the higher score come first.  The result
    /// says which search ran (<c>searchStrategy</c>, and a <c>note</c> for the model), so that
    /// Quinn can tell the user, and with a keyword search that the answer may miss people.
    /// </para>
    /// </summary>
    [McpServerTool(Name = "staffing_resource_free_text_search", Title = "Search summaries and job descriptions", ReadOnly = true)]
    [Description("Finds staffing resources by what their summary or the descriptions of their past jobs say: " +
                 "languages, degrees, schools, certifications, anything that isn't a listed skill. " +
                 "Describe what to look for in plain words, e.g. 'speaks French' or 'MBA from Berkeley'. " +
                 "The best matches come first; searchStrategy and note say how it searched. " +
                 "Use it too when a skill search finds nobody.")]
    public async Task<object> SearchFreeText(
        [Description("What to look for, in plain words, e.g. 'speaks French'")] string text,
        [Description("Maximum number of people to return; default 30")] int limit = 30,
        CancellationToken cancellationToken = default)
    {
        text = text?.Trim() ?? "";
        if (!text.Any(char.IsLetterOrDigit))
        {
            return new { matched = 0, returned = 0, message = "Say what to search for, e.g. 'speaks French'." };
        }
        if (text.Length > FreeTextMaxLength)
        {
            text = text[..FreeTextMaxLength];
        }

        var matches = await _freeTextSearch.FindAsync(text, cancellationToken);

        var scores = new Dictionary<Guid, int>(matches.SummaryScores);
        foreach (var best in matches.Jobs.GroupBy(j => j.StaffingResourceId, j => j.Score))
        {
            scores[best.Key] = scores.GetValueOrDefault(best.Key) + best.Max();
        }

        var ids = scores.Keys.ToList();
        var jobIds = matches.Jobs.Select(j => j.Id).ToList();
        var candidates = await _db.StaffingResources.AsNoTracking()
            .AsSplitQuery()
            .Where(r => ids.Contains(r.Id))
            .Select(r => new
            {
                r.Id,
                r.FirstName,
                r.MiddleName,
                r.LastName,
                r.Summary,
                jobs = r.WorkExperience.Where(w => jobIds.Contains(w.Id))
                    .OrderByDescending(w => w.From)
                    .Select(w => new { w.Company, position = w.PositionTitle, w.Description })
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        var people = candidates
            .OrderByDescending(r => scores[r.Id]).ThenBy(r => r.LastName).ThenBy(r => r.FirstName)
            .Select(r => new
            {
                id = r.Id,
                name = FullName(r.FirstName, r.MiddleName, r.LastName),
                summary = matches.SummaryScores.ContainsKey(r.Id) ? r.Summary : null,
                jobs = r.jobs.Count > 0 ? r.jobs : null
            })
            .ToList();

        var returned = people.Take(Math.Clamp(limit, 1, 100)).ToList();
        return new
        {
            searchStrategy = _freeTextSearch.Strategy,
            note = _freeTextSearch.Note,
            matched = people.Count,
            returned = returned.Count,
            people = returned
        };
    }

    /// <summary>
    /// The longest text <c>staffing_resource_free_text_search</c> passes on: a question or a few key words, not a
    /// document.  <c>FREETEXT</c> itself takes up to 4,000 characters.
    /// </summary>
    private const int FreeTextMaxLength = 200;

    /// <summary>
    /// A person's name as every tool returns it: first, middle (if any) and last.  The middle name
    /// matters: "Jane Doe" and "Jane M Doe" are different people, and the model, and the people
    /// <c>ToolResultPeople</c> finds, can only tell them apart if the results do.  Called in the final
    /// projection of each query, which EF Core runs on the client.
    /// </summary>
    private static string FullName(string firstName, string middleName, string lastName) =>
        string.Join(" ", new[] { firstName, middleName, lastName }.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.Trim()));
}
