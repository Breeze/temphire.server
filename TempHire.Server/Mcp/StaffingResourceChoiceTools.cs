using System.ComponentModel;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TempHire.Model;
using TempHire.Server.Auth;
using static TempHire.Server.Mcp.EditingTools;

namespace TempHire.Server.Mcp;

/// <summary>
/// The first step of every change (<see cref="AddressUpdateTools"/>, <see cref="PhoneNumberUpdateTools"/>):
/// whose data to change, settled with the user before anything else is asked.
///
/// <para>
/// "Update Nancy's address" names a person by a part of their name.  Before this tool, Quinn asked
/// for the new address first, and only then found out that there was no Nancy, or two of them.
/// Now the person comes first, through the user, not the model:
/// </para>
/// <list type="bullet">
///   <item>No one matches: the model is told so, and asks the user who they meant.</item>
///   <item>Several match: the user picks one of them.</item>
///   <item>One matches part of the name: the user confirms that it is the person they meant.</item>
///   <item>One matches the full name exactly: no question.  The user named the person in full, or
///   an earlier answer did after the user confirmed them.  (The update itself still shows the
///   person's name when the user confirms the change.)</item>
///   <item>The user already picked or confirmed someone for this name, recently, and no change has
///   been saved since (<see cref="ChosenPeople"/>): that person, no question.  The tool calls of
///   earlier answers are not in the conversation, so the model calls this again in the answer
///   after the user gives the new value, and may pass the same partial name.</item>
/// </list>
/// </summary>
[McpServerToolType]
public class StaffingResourceChoiceTools(TempHireDbContext db, IDataProtectionProvider protection, ChosenPeople chosenPeople)
{
    /// <summary>The tools in this class: for editors only (see the MCP filters in Program.cs).</summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string> { "choose_staffing_resource" };

    /// <summary>More matches than this are not offered as a choice: the user is asked for more of the name.</summary>
    public const int MaxChoices = 10;

    private readonly TempHireDbContext _db = db;
    private readonly IDataProtectionProvider _protection = protection;
    private readonly ChosenPeople _chosenPeople = chosenPeople;

    [McpServerTool(Name = "choose_staffing_resource", Title = "Choose the staffing resource to change", ReadOnly = true)]
    [Description("First step of changing an address or phone number (editors only), before asking for or checking " +
                 "the new value: finds the person by the name the user gave. If several people match, the app asks " +
                 "the user to pick one; if one matches only part of the name, the app asks the user to confirm them. " +
                 "Returns the person's id and full name, that no one matched, or that the user cancelled.")]
    public Task<object> ChooseStaffingResource(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("The person's name as the user gave it, e.g. 'Nancy', or the full name from an earlier answer")] string name,
        CancellationToken cancellationToken = default) =>
        Run(server, context, _protection, input => ChooseAsync(context.User, input, name, cancellationToken));

    /// <summary>The person: the only exact match, or the one the user picks or confirms.</summary>
    internal async Task<object> ChooseAsync(ClaimsPrincipal user, IUserInput input, string name, CancellationToken cancellationToken)
    {
        if (!TempHirePolicies.CanEdit(user))
        {
            return new { chosen = false, message = NotAnEditor };
        }

        var text = string.Join(" ", (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            return new { chosen = false, message = "No name was given. Nothing was changed. Ask the user whose data to change." };
        }

        var matches = await MatchesAsync(text, cancellationToken);
        if (matches.Count == 0)
        {
            return new
            {
                chosen = false,
                message = $"No staffing resource matches '{text}'. Nothing was changed. Tell the user, and ask who they " +
                          "meant; don't ask for the new address or phone number yet."
            };
        }

        // A full name, as the user or an earlier answer wrote it, needs no question; with a middle
        // name or without.  Several people of that same full name still need one.
        var exact = matches.Where(m => m.ExactNames.Any(n => n.Equals(text, StringComparison.OrdinalIgnoreCase))).ToList();
        if (exact.Count == 1)
        {
            return ChosenPerson(exact[0]);
        }

        var candidates = exact.Count > 1 ? exact : matches;
        if (candidates.Count > MaxChoices)
        {
            return new
            {
                chosen = false,
                message = $"{candidates.Count} people match '{text}'. Nothing was changed. Ask the user for the " +
                          "person's full name; don't ask for the new address or phone number yet."
            };
        }

        // Already answered for this name, earlier in the change: not asked again.
        var tenantId = _db.CurrentTenantId;
        if (_chosenPeople.Recall(user, tenantId, text) is { } earlier
            && candidates.FirstOrDefault(c => c.Id == earlier) is { } remembered)
        {
            return ChosenPerson(remembered);
        }

        var fingerprint = McpUserInput.Fingerprint(text, candidates.Select(c => c.Id));
        Match chosen;
        if (candidates.Count == 1)
        {
            var answer = input.Ask("person", Confirmation($"Do you mean **{candidates[0].Label}**?"), fingerprint);
            chosen = answer.IsAccepted ? candidates[0] : null;
            if (chosen is null)
            {
                _chosenPeople.Forget(user, tenantId, text);
                return new
                {
                    chosen = false,
                    message = $"The user said {candidates[0].Name} is not the person they meant. Nothing was changed. " +
                              "Ask the user who they meant, by their full name."
                };
            }
        }
        else
        {
            var answer = input.Ask("person",
                Choice($"{candidates.Count} people match **{text}**. Which one do you mean?",
                    candidates.Select(c => (c.Id.ToString(), c.Label))),
                fingerprint);

            chosen = Chosen(answer) is { } id ? candidates.FirstOrDefault(c => c.Id.ToString() == id) : null;
            if (chosen is null)
            {
                _chosenPeople.Forget(user, tenantId, text);
                return new
                {
                    chosen = false,
                    message = "The user cancelled: none of them was the person they meant. Nothing was changed. " +
                              "Ask the user who they meant, by their full name."
                };
            }
        }

        _chosenPeople.Remember(user, tenantId, text, chosen.Id);
        return ChosenPerson(chosen);
    }

    private static object ChosenPerson(Match person) => new
    {
        chosen = true,
        staffingResourceId = person.Id,
        // Named as the other tools name people, so the app links the name in the answer.
        person = new { id = person.Id, name = person.Name },
        next = $"Nothing is changed yet. Go on with {person.Name}, by this id. If the user hasn't given the new " +
               $"address or phone number yet, ask for it now and write the name {person.Name} in full in that " +
               "question; once they give it, call this tool again with that full name."
    };

    /// <summary>A person who matches: their id, full name, the names that count as exact, and where they live.</summary>
    private sealed record Match(Guid Id, string Name, IReadOnlyList<string> ExactNames, string Place)
    {
        /// <summary>How a choice shows them: <c>Nancy Davolio (Seattle, WA)</c>, the place telling two of one name apart.</summary>
        public string Label => string.IsNullOrEmpty(Place) ? Name : $"{Name} ({Place})";
    }

    /// <summary>
    /// The people whose name contains <paramref name="text"/>, as search_staffing_resources matches
    /// names: with or without the middle name.  One more than <see cref="MaxChoices"/> at most.  Only
    /// the user's tenant's, by the context's query filter, as for the read tools; the update tools
    /// check the chosen person's tenant again (<see cref="EditingTools.ResourceAsync"/>).
    /// </summary>
    private async Task<List<Match>> MatchesAsync(string text, CancellationToken cancellationToken)
    {
        var rows = await _db.StaffingResources.AsNoTracking()
            .Where(r => (r.FirstName + " " + r.MiddleName + " " + r.LastName).Contains(text)
                        || (r.FirstName + " " + r.LastName).Contains(text))
            // Exact matches first, so the limit never drops one.
            .OrderBy(r => r.FirstName + " " + r.LastName == text || r.FirstName + " " + r.MiddleName + " " + r.LastName == text ? 0 : 1)
            .ThenBy(r => r.LastName).ThenBy(r => r.FirstName)
            .Take(MaxChoices + 1)
            .Select(r => new
            {
                r.Id,
                r.FirstName,
                r.MiddleName,
                r.LastName,
                City = r.Addresses.Where(a => a.Primary).Select(a => a.City).FirstOrDefault(),
                State = r.Addresses.Where(a => a.Primary).Select(a => a.State.ShortName).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        return
        [
            .. rows.Select(r =>
            {
                var full = Join(r.FirstName, r.MiddleName, r.LastName);
                return new Match(r.Id, full, [full, Join(r.FirstName, r.LastName)], string.Join(", ",
                    new[] { r.City, r.State }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())));
            })
        ];
    }

    private static string Join(params string[] parts) =>
        string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));
}
