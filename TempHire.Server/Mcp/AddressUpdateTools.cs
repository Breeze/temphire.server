using System.ComponentModel;
using System.Security.Claims;
using Breeze.Persistence;
using IdeaBlade.Validation;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TempHire.Model;
using TempHire.Server.Addresses;
using TempHire.Server.Auth;
using TempHire.Server.Controllers;
using TempHire.Server.Persistence;
using EntityState = Breeze.Persistence.EntityState;
using static TempHire.Server.Mcp.EditingTools;

namespace TempHire.Server.Mcp;

/// <summary>
/// One of the MCP server's two sets of tools that change data (the other is
/// <see cref="PhoneNumberUpdateTools"/>, which works the same way): they let an editor change one
/// existing address of a staffing resource, through Quinn or another MCP client.
///
/// <para>Three tools, called in turn:</para>
/// <list type="number">
///   <item><c>complete_address</c>: the new address, completed by the address service (Photon).
///   If several addresses match, the user picks one, or cancels and gives a corrected address.
///   First, like <c>format_phone_number</c>: an address that can't be completed, or an address
///   service that can't be reached, ends the change before the user picks which address.</item>
///   <item><c>staffing_resource_choose_address</c>: which of the person's addresses.  If the user named
///   none and the person has several, or named one the person doesn't have, the user picks one.</item>
///   <item><c>staffing_resource_update_address</c>: checks the change, shows the user the
///   current and the new address, and saves it only once the user confirms.</item>
/// </list>
/// <para>
/// The user answers those questions, not the model: they are MCP elicitations (<see cref="IUserInput"/>),
/// which the client shows the user.  So the model cannot pick for the user or confirm for them,
/// and neither can text in the data that the model reads.  A client that can't ask the user gets
/// a refusal, and nothing changes.
/// </para>
/// <para>What the update checks, whatever the model passes:</para>
/// <list type="bullet">
///   <item>The user is an editor.  The MCP server's filters also hide these tools from anyone else
///   and refuse their calls (Program.cs); this is the same check where the work happens, like the
///   save interceptor's.</item>
///   <item>The staffing resource and the address belong to the user's tenant.  The context's query
///   filter already hides every other tenant's rows, and its save refuses writes to them; the
///   tools check the rows' tenant as well, so a mistake in one place doesn't open the data.</item>
///   <item>The address belongs to the staffing resource.</item>
///   <item>Only an existing address changes, and only its street, city, state and ZIP code: no
///   new address, no other property, no other entity.</item>
///   <item>The validation rules pass, checked explicitly before the user is asked to confirm, with
///   the same check the save interceptor makes (<see cref="TempHirePersistenceManager.ValidateAsync"/>).</item>
/// </list>
/// <para>
/// The change is then saved through <see cref="TempHirePersistenceManager"/>, as a Breeze save
/// bundle built here: the save interceptor runs as for any client save - the editor check, the
/// entity-type check, the audit columns, the row version and the validation again - and the
/// row version catches an address someone else changed since it was read.
/// </para>
/// </summary>
[McpServerToolType]
public class AddressUpdateTools(
    TempHireDbContext db,
    PhotonAddressSuggester suggester,
    ValidationService validation,
    IDataProtectionProvider protection,
    ChosenPeople chosenPeople)
{
    /// <summary>The tools in this class: for editors only (see the MCP filters in Program.cs).</summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string>
    {
        "staffing_resource_choose_address", "complete_address", "staffing_resource_update_address"
    };

    private readonly TempHireDbContext _db = db;
    private readonly PhotonAddressSuggester _suggester = suggester;
    private readonly ValidationService _validation = validation;
    private readonly IDataProtectionProvider _protection = protection;
    private readonly ChosenPeople _chosenPeople = chosenPeople;

    // ------------------------------------------------------------------------------------------
    // The tools, as MCP sees them
    // ------------------------------------------------------------------------------------------

    [McpServerTool(Name = "staffing_resource_choose_address", Title = "Choose the address to update", ReadOnly = true)]
    [Description("Step 2 of changing an address (editors only), once complete_address has completed the new " +
                 "address: which of a staffing resource's existing " +
                 "addresses to change. Pass the address type if the user named one (home, work, mailing...). " +
                 "If they named none and the person has several, or named one the person doesn't have, the app " +
                 "asks the user to pick. Returns the address id and the current address, or that the user cancelled.")]
    public Task<object> ChooseAddressToUpdate(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("The staffing resource's id, from staffing_resource_choose")] Guid staffingResourceId,
        [Description("The address type the user named, e.g. 'home' or 'work'; leave out if they named none")] string addressType = null,
        CancellationToken cancellationToken = default) =>
        Run(server, context, _protection, input => ChooseAddressAsync(context.User, input, staffingResourceId, addressType, cancellationToken));

    [McpServerTool(Name = "complete_address", Title = "Complete an address", ReadOnly = true, OpenWorld = true)]
    [Description("Step 1 of changing an address (editors only), once staffing_resource_choose has returned the " +
                 "person, and before choosing which address: completes the new address the user gave with " +
                 "the address service, as one line, e.g. '908 W Capital Way, Tacoma, WA 98401'. If several " +
                 "addresses match, the app asks the user to pick one. Returns the completed address (street, city, " +
                 "state, ZIP code), that none matched, that the address service couldn't be reached, or that the " +
                 "user cancelled because none was right.")]
    public Task<object> CompleteAddress(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("The new address as the user gave it, house number first")] string address,
        CancellationToken cancellationToken = default) =>
        Run(server, context, _protection, input => CompleteAddressAsync(context.User, input, address, cancellationToken));

    [McpServerTool(Name = "staffing_resource_update_address", Title = "Update a staffing resource's address",
        ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("Step 3 of changing an address (editors only): changes one existing address of a staffing " +
                 "resource to the completed address. Checks it, then the app shows the user the current and the new " +
                 "address and saves only if the user confirms. Returns whether it was updated, the rules it broke, " +
                 "or that the user cancelled. Can't add, delete or change anything else.")]
    public Task<object> UpdateStaffingResourceAddress(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("The staffing resource's id")] Guid staffingResourceId,
        [Description("The id of the address to change, from staffing_resource_choose_address")] Guid addressId,
        [Description("House number and street, from complete_address")] string address1,
        [Description("City, from complete_address")] string city,
        [Description("State: two-letter code, from complete_address")] string state,
        [Description("ZIP code, from complete_address")] string zipcode,
        [Description("Second line (apartment, suite), only if the user gave one")] string address2 = null,
        CancellationToken cancellationToken = default) =>
        Run(server, context, _protection, input => UpdateAddressAsync(
            context.User, input,
            new AddressChange(staffingResourceId, addressId, address1, address2, city, state, zipcode),
            cancellationToken));

    // ------------------------------------------------------------------------------------------
    // Step 2: which address
    // ------------------------------------------------------------------------------------------

    /// <summary>The address to change: the one named, the only one, or the one the user picks.</summary>
    internal async Task<object> ChooseAddressAsync(
        ClaimsPrincipal user, IUserInput input, Guid staffingResourceId, string addressType, CancellationToken cancellationToken)
    {
        if (!TempHirePolicies.CanEdit(user))
        {
            return new { chosen = false, message = NotAnEditor };
        }

        if (await ResourceAsync(_db, staffingResourceId, cancellationToken) is not { } resource)
        {
            return new { chosen = false, message = UnknownResource };
        }

        var addresses = await AddressesOf(resource.Id).ToListAsync(cancellationToken);
        if (addresses.Count == 0)
        {
            return new { chosen = false, message = $"{resource.Name} has no address to change, and adding one isn't possible here." };
        }

        var type = addressType?.Trim();
        var named = string.IsNullOrEmpty(type)
            ? []
            : addresses.Where(a => a.TypeName.Equals(type, StringComparison.OrdinalIgnoreCase)
                                   || a.TypeDisplayName.Equals(type, StringComparison.OrdinalIgnoreCase)
                                   || a.TypeDisplayName.StartsWith(type + " ", StringComparison.OrdinalIgnoreCase))
                .ToList();

        AddressRow chosen = null;
        if (named.Count == 1)
        {
            chosen = named[0];
        }
        else if (string.IsNullOrEmpty(type) && addresses.Count == 1)
        {
            chosen = addresses[0];
        }
        else
        {
            var question = string.IsNullOrEmpty(type)
                ? $"**{resource.Name}** has {addresses.Count} addresses. Which one do you want to update?"
                : $"**{resource.Name}** has no {type} address. Which address do you want to update?";

            var answer = input.Ask("address", Choice(question, addresses.Select(a => (a.Id.ToString(), a.Label))),
                McpUserInput.Fingerprint(resource.Id, addresses.Select(a => (a.Id, a.RowVersion))));

            chosen = Chosen(answer) is { } id ? addresses.FirstOrDefault(a => a.Id.ToString() == id) : null;
            if (chosen is null)
            {
                return new { chosen = false, message = "The user cancelled. Nothing was changed." };
            }
        }

        return new
        {
            chosen = true,
            staffingResourceId = resource.Id,
            staffingResource = resource.Name,
            addressId = chosen.Id,
            addressType = chosen.TypeDisplayName,
            currentAddress = chosen.Text,
            next = "Nothing is changed yet. If complete_address has returned the completed address in this answer, " +
                   "call staffing_resource_update_address now with this address id and that address; it asks the " +
                   "user to confirm. Otherwise call complete_address with the new address the user gave first."
        };
    }

    // ------------------------------------------------------------------------------------------
    // Step 1: complete the new address
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// The address the user gave, completed by Photon; the user picks if several match.  If Photon
    /// failed, the result says so, with the reason, rather than that no address matched.
    /// </summary>
    internal async Task<object> CompleteAddressAsync(
        ClaimsPrincipal user, IUserInput input, string address, CancellationToken cancellationToken)
    {
        if (!TempHirePolicies.CanEdit(user))
        {
            return new { found = false, message = NotAnEditor };
        }

        var text = (address ?? "").Trim();
        var states = await _db.States.AsNoTracking().ToListAsync(cancellationToken);
        var suggestions = await _suggester.TrySuggestAsync(text, cancellationToken);

        // Photon failed: not the user's address but the service, so don't send the user to check it.
        if (!suggestions.Answered)
        {
            return new
            {
                found = false,
                serviceUnavailable = true,
                message = "The address service couldn't be reached, so the address can't be completed or changed now. " +
                          $"Nothing was changed. Tell the user exactly this: the address service couldn't be reached ({suggestions.Failure}) " +
                          "Ask them to contact their administrator. Don't ask them to check the address, and don't retry.",
                reason = suggestions.Failure
            };
        }

        var candidates = Complete(suggestions.Addresses, states);

        if (candidates.Count == 0)
        {
            return new
            {
                found = false,
                message = "The address service found no U.S. address like that. Ask the user to check it: " +
                          "house number, street, city and state. Nothing was changed."
            };
        }

        var completed = candidates[0];
        if (candidates.Count > 1)
        {
            var answer = input.Ask("match",
                Choice($"Several addresses match **{text}**. Which one is right?\n\n*Addresses {AddressController.Attribution}*",
                    candidates.Select((c, i) => (i.ToString(), c.Text))),
                McpUserInput.Fingerprint(text, candidates));

            completed = Chosen(answer) is { } chosen && int.TryParse(chosen, out var i) && i >= 0 && i < candidates.Count
                ? candidates[i]
                : null;
            if (completed is null)
            {
                return new
                {
                    found = false,
                    cancelled = true,
                    message = "None of the matches was right, and the user cancelled. Nothing was changed. " +
                              "Ask the user for a corrected address, then complete it again."
                };
            }
        }

        return new
        {
            found = true,
            address1 = completed.Address1,
            completed.City,
            state = completed.State,
            zipcode = completed.Zipcode,
            attribution = AddressController.Attribution,
            next = completed.Zipcode is null
                ? "The address service has no ZIP code for it: ask the user for it before updating."
                : "Nothing is changed yet. If staffing_resource_choose hasn't returned the person's id in this answer, " +
                  "call it with the person's full name now. Then call staffing_resource_choose_address, then " +
                  "staffing_resource_update_address with this completed address; it asks the user to confirm."
        };
    }

    /// <summary>A completed address: TempHire's fields, with the state as its two-letter code.</summary>
    internal sealed record CompletedAddress(string Address1, string City, string State, string Zipcode)
    {
        public string Text => AddressText(Address1, null, City, State, Zipcode);
    }

    /// <summary>
    /// Photon's matches as TempHire addresses, with the state as its two-letter code.  The address
    /// service has already filled a missing house number and ZIP code from what the user typed
    /// (<see cref="PhotonAddressSuggester.FillFromTyped"/>), as it does for the address form.  Matches
    /// in a state TempHire doesn't have are dropped: the address couldn't be saved.
    /// </summary>
    internal static List<CompletedAddress> Complete(IEnumerable<PhotonAddress> matches, IEnumerable<State> states)
    {
        var byName = states.ToDictionary(s => s.Name, s => s.ShortName, StringComparer.OrdinalIgnoreCase);

        return
        [
            .. matches
                .Where(m => m.State is not null && byName.ContainsKey(m.State))
                .Select(m => new CompletedAddress(m.Address1, m.City, byName[m.State], m.Zipcode))
                .Distinct()
        ];
    }

    // ------------------------------------------------------------------------------------------
    // Step 3: check, confirm and save
    // ------------------------------------------------------------------------------------------

    /// <summary>The change the model asks for: which address, and its new street, city, state and ZIP code.</summary>
    internal sealed record AddressChange(
        Guid StaffingResourceId, Guid AddressId, string Address1, string Address2, string City, string State, string Zipcode);

    /// <summary>Checks the change, asks the user to confirm it, and saves it.</summary>
    internal async Task<object> UpdateAddressAsync(
        ClaimsPrincipal user, IUserInput input, AddressChange change, CancellationToken cancellationToken)
    {
        if (!TempHirePolicies.CanEdit(user))
        {
            return new { updated = false, message = NotAnEditor };
        }

        if (await ResourceAsync(_db, change.StaffingResourceId, cancellationToken) is not { } resource)
        {
            return new { updated = false, message = UnknownResource };
        }

        // The address, by its id alone, then checked: one of another resource is refused rather than
        // simply not found, so the model learns it passed the wrong id.
        var tenantId = _db.CurrentTenantId;
        var stored = await _db.Addresses.AsNoTracking()
            .Include(a => a.AddressType)
            .Include(a => a.State)
            .FirstOrDefaultAsync(a => a.Id == change.AddressId, cancellationToken);
        if (stored is null || stored.TenantId != tenantId)
        {
            return new
            {
                updated = false,
                message = "No address with that id was found. Nothing was changed. " +
                          "Choose the address with staffing_resource_choose_address, and go on with the id it returns."
            };
        }

        if (stored.StaffingResourceId != resource.Id)
        {
            return new
            {
                updated = false,
                message = $"That address isn't one of {resource.Name}'s. Nothing was changed. " +
                          "Choose the address again with staffing_resource_choose_address."
            };
        }

        var stateCode = change.State?.Trim();
        var state = string.IsNullOrEmpty(stateCode)
            ? null
            : await _db.States.AsNoTracking()
                .FirstOrDefaultAsync(s => s.ShortName == stateCode || s.Name == stateCode, cancellationToken);
        if (state is null)
        {
            return new { updated = false, message = $"'{change.State}' is not a U.S. state TempHire knows. Nothing was changed." };
        }

        // The stored address with the new values: only these five properties can change.
        var updated = Copy(stored);
        updated.Address1 = Clean(change.Address1);
        updated.Address2 = Clean(change.Address2);
        updated.City = Clean(change.City);
        updated.StateId = state.Id;
        updated.Zipcode = Clean(change.Zipcode);

        var from = AddressText(stored.Address1, stored.Address2, stored.City, stored.State?.ShortName, stored.Zipcode);
        var to = AddressText(updated.Address1, updated.Address2, updated.City, state.ShortName, updated.Zipcode);
        if (from == to)
        {
            return new { updated = false, message = $"{resource.Name}'s {stored.AddressType.DisplayName} already is {to}. Nothing was changed." };
        }

        // The validation rules, explicitly and before the user is asked: the same check the save
        // interceptor makes on every Breeze save.
        var manager = new TempHirePersistenceManager(_db, user, _validation);
        var errors = await manager.ValidateAsync(updated, EntityState.Modified, cancellationToken);
        if (errors.Count > 0)
        {
            return new
            {
                updated = false,
                message = "The new address breaks the validation rules, so it can't be saved. Nothing was changed. " +
                          "Tell the user what to correct.",
                errors = errors.Select(e => e.ErrorMessage).Distinct()
            };
        }

        var confirmation = input.Ask("confirm",
            Confirmation(
                $"Update **{resource.Name}**'s {stored.AddressType.DisplayName}?\n\n" +
                $"- **Current:** {from}\n" +
                $"- **New:** {to}"),
            McpUserInput.Fingerprint(resource.Id, stored.Id, stored.RowVersion, updated.Address1, updated.Address2,
                updated.City, updated.StateId, updated.Zipcode));

        if (!confirmation.IsAccepted)
        {
            return new { updated = false, message = "The user cancelled the update. Nothing was changed." };
        }

        try
        {
            await manager.SaveChangesAsync(SaveBundle(stored, updated), cancellationToken: cancellationToken);
        }
        catch (EntityErrorsException e)
        {
            return new
            {
                updated = false,
                message = "The save was refused. Nothing was changed.",
                errors = e.EntityErrors.Select(x => x.ErrorMessage).Distinct()
            };
        }
        catch (DbUpdateConcurrencyException)
        {
            return new
            {
                updated = false,
                message = "Someone else changed or deleted this address meanwhile. Nothing was changed. " +
                          "Start again with staffing_resource_choose_address."
            };
        }

        // The change is done: the next one asks whom again.
        _chosenPeople.ForgetAll(user, tenantId);

        return new
        {
            updated = true,
            staffingResource = resource.Name,
            addressType = stored.AddressType.DisplayName,
            previousAddress = from,
            newAddress = to,
            // What was saved, for the client to refresh, and to remember in the conversation
            // (Agent/ToolResultChanges).
            changed = new[]
            {
                new
                {
                    entityType = nameof(Address),
                    id = stored.Id,
                    staffingResourceId = resource.Id,
                    summary = $"Updated {resource.Name}'s {stored.AddressType.DisplayName} from {from} to {to}."
                }
            }
        };
    }

    /// <summary>
    /// A Breeze save bundle that modifies one address: the entity with its new values, and the
    /// original values of what changed, as the Breeze client sends them.  The row version is the one
    /// read; the save interceptor increments it, and EF Core's UPDATE matches only that version.
    /// </summary>
    private static JObject SaveBundle(Address stored, Address updated)
    {
        var entity = JObject.FromObject(updated, JsonSerializer.Create(new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore,
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore
        }));

        entity["entityAspect"] = new JObject
        {
            ["entityTypeName"] = $"{nameof(Address)}:#{typeof(Address).Namespace}",
            ["defaultResourceName"] = "Addresses",
            ["entityState"] = "Modified",
            ["originalValuesMap"] = new JObject
            {
                [nameof(Address.Address1)] = stored.Address1,
                [nameof(Address.Address2)] = stored.Address2,
                [nameof(Address.City)] = stored.City,
                [nameof(Address.StateId)] = stored.StateId,
                [nameof(Address.Zipcode)] = stored.Zipcode
            }
        };

        return new JObject { ["entities"] = new JArray(entity), ["saveOptions"] = new JObject() };
    }

    /// <summary>The address's own values, without its navigation properties.</summary>
    private static Address Copy(Address a) => new()
    {
        Id = a.Id,
        Address1 = a.Address1,
        Address2 = a.Address2,
        City = a.City,
        StaffingResourceId = a.StaffingResourceId,
        AddressTypeId = a.AddressTypeId,
        Zipcode = a.Zipcode,
        Primary = a.Primary,
        StateId = a.StateId,
        Created = a.Created,
        CreatedUser = a.CreatedUser,
        Modified = a.Modified,
        ModifyUser = a.ModifyUser,
        RowVersion = a.RowVersion,
        TenantId = a.TenantId
    };

    // ------------------------------------------------------------------------------------------
    // Reading
    // ------------------------------------------------------------------------------------------

    private sealed record AddressRow(
        Guid Id, string TypeName, string TypeDisplayName, bool Primary, int RowVersion,
        string Address1, string Address2, string City, string State, string Zipcode)
    {
        public string Text => AddressText(Address1, Address2, City, State, Zipcode);

        /// <summary>How a choice shows it: <c>Home Address: 908 W Capital Way, Tacoma, WA 98401 (primary)</c>.</summary>
        public string Label => $"{TypeDisplayName}: {Text}{(Primary ? " (primary)" : "")}";
    }

    /// <summary>The resource's addresses, primary first, each checked to be the user's tenant's.</summary>
    private IQueryable<AddressRow> AddressesOf(Guid resourceId)
    {
        var tenantId = _db.CurrentTenantId;
        return _db.Addresses.AsNoTracking()
            .Where(a => a.StaffingResourceId == resourceId && a.TenantId == tenantId)
            .OrderByDescending(a => a.Primary).ThenBy(a => a.AddressType.DisplayName)
            .Select(a => new AddressRow(a.Id, a.AddressType.Name, a.AddressType.DisplayName, a.Primary, a.RowVersion,
                a.Address1, a.Address2, a.City, a.State.ShortName, a.Zipcode));
    }

    /// <summary>One line: <c>908 W Capital Way, Apt 2, Tacoma, WA 98401</c>.</summary>
    private static string AddressText(string address1, string address2, string city, string state, string zipcode) =>
        string.Join(", ", new[] { address1, address2, city, string.Join(" ", new[] { state, zipcode }.Where(p => !string.IsNullOrEmpty(p))) }
            .Where(p => !string.IsNullOrWhiteSpace(p)));
}
