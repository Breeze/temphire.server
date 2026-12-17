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
using TempHire.Server.Auth;
using TempHire.Server.Persistence;
using TempHire.Server.PhoneNumbers;
using EntityState = Breeze.Persistence.EntityState;
using static TempHire.Server.Mcp.EditingTools;

namespace TempHire.Server.Mcp;

/// <summary>
/// Lets an editor change one existing phone number of a staffing resource, through Quinn or another
/// MCP client.  It works as the address update does (<see cref="AddressUpdateTools"/>), with the
/// same checks and in the same order: the person first (<see cref="StaffingResourceChoiceTools"/>),
/// then the new value.  A number the rules refuse is no change at all, so the new one is checked
/// against the validation rules and written the preferred way, <c>(206) 555-1234</c>
/// (<see cref="PhoneNumberFormatter"/>, as the clients write it), before the user is asked which
/// phone number to change.
///
/// <para>Three tools, called in turn:</para>
/// <list type="number">
///   <item><c>format_phone_number</c>: the new number, checked against the phone number rules and
///   formatted, or the rules it breaks.</item>
///   <item><c>staffing_resource_choose_phone_number</c>: which of the person's phone numbers.  It checks the
///   new number again first, and asks nothing while it is invalid.  If the user named no phone
///   number type and the person has several, or named one the person doesn't have, the user picks one.</item>
///   <item><c>staffing_resource_update_phone_number</c>: checks the change, shows the user the
///   current and the new number, and saves it only once the user confirms.</item>
/// </list>
/// <para>
/// The user picks and confirms through MCP elicitation (<see cref="IUserInput"/>), not the model.
/// The update checks, whatever the model passes: that the user is an editor; that the staffing
/// resource and the phone number are the user's tenant's; that the phone number is the resource's;
/// that only an existing phone number's number changes, nothing else; and the validation rules,
/// before the user is asked, with the save interceptor's own check.  It saves through
/// <see cref="TempHirePersistenceManager"/>, as a Breeze save bundle, so the save interceptor runs
/// as for any client save (and formats the number again, as it does every phone number it saves).
/// </para>
/// </summary>
[McpServerToolType]
public class PhoneNumberUpdateTools(
    TempHireDbContext db,
    ValidationService validation,
    IDataProtectionProvider protection,
    ChosenPeople chosenPeople)
{
    /// <summary>The tools in this class: for editors only (see the MCP filters in Program.cs).</summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string>
    {
        "staffing_resource_choose_phone_number", "format_phone_number", "staffing_resource_update_phone_number"
    };

    private readonly TempHireDbContext _db = db;
    private readonly ValidationService _validation = validation;
    private readonly IDataProtectionProvider _protection = protection;
    private readonly ChosenPeople _chosenPeople = chosenPeople;

    // ------------------------------------------------------------------------------------------
    // The tools, as MCP sees them
    // ------------------------------------------------------------------------------------------

    [McpServerTool(Name = "format_phone_number", Title = "Check and format a phone number", ReadOnly = true)]
    [Description("Step 1 of changing a phone number (editors only), once staffing_resource_choose has returned " +
                 "the person, and before choosing which phone number: checks the new number the " +
                 "user gave against the phone number rules (a U.S. number, area code included) and writes it the " +
                 "preferred way, e.g. '253.555.0147' becomes '(253) 555-0147'. Returns the formatted number, or the " +
                 "rules it breaks: then ask the user for a corrected number, and don't go on until it is valid.")]
    public Task<object> FormatPhoneNumber(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("The new phone number as the user gave it, area code included")] string number,
        CancellationToken cancellationToken = default) =>
        Run(server, context, _protection, _ => Task.FromResult(FormatNumber(context.User, number)));

    [McpServerTool(Name = "staffing_resource_choose_phone_number", Title = "Choose the phone number to update", ReadOnly = true)]
    [Description("Step 2 of changing a phone number (editors only), once format_phone_number has accepted the new " +
                 "number: which of a staffing resource's existing phone numbers to change. Pass the phone number type " +
                 "if the user named one (home, work, mobile...). If they named none and the person has several, or " +
                 "named one the person doesn't have, the app asks the user to pick. An invalid new number is refused " +
                 "without asking. Returns the phone number id, the current and the new number, or that the user cancelled.")]
    public Task<object> ChoosePhoneNumberToUpdate(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("The staffing resource's id, from staffing_resource_choose")] Guid staffingResourceId,
        [Description("The new number, from format_phone_number")] string number,
        [Description("The phone number type the user named, e.g. 'home' or 'mobile'; leave out if they named none")] string phoneNumberType = null,
        CancellationToken cancellationToken = default) =>
        Run(server, context, _protection, input => ChoosePhoneNumberAsync(context.User, input, staffingResourceId, number, phoneNumberType, cancellationToken));

    [McpServerTool(Name = "staffing_resource_update_phone_number", Title = "Update a staffing resource's phone number",
        ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("Step 3 of changing a phone number (editors only): changes one existing phone number of a staffing " +
                 "resource to the formatted number. Checks it, then the app shows the user the current and the new " +
                 "number and saves only if the user confirms. Returns whether it was updated, the rules it broke, " +
                 "or that the user cancelled. Can't add, delete or change anything else.")]
    public Task<object> UpdateStaffingResourcePhoneNumber(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("The staffing resource's id")] Guid staffingResourceId,
        [Description("The id of the phone number to change, from staffing_resource_choose_phone_number")] Guid phoneNumberId,
        [Description("The new number, from staffing_resource_choose_phone_number")] string number,
        CancellationToken cancellationToken = default) =>
        Run(server, context, _protection, input => UpdatePhoneNumberAsync(
            context.User, input, new PhoneNumberChange(staffingResourceId, phoneNumberId, number), cancellationToken));

    // ------------------------------------------------------------------------------------------
    // Step 1: check and format the new number
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// The number the user gave, written as <c>(206) 555-1234</c> if the phone number's own rules
    /// accept it: the rules of the <c>number</c> property in the validation metadata, the rules the
    /// clients check as the user types.  Rules across entities wait for the update, which knows the
    /// phone number it changes.  First, so the user isn't asked which phone number to change for a
    /// number that can't be saved.
    /// </summary>
    internal object FormatNumber(ClaimsPrincipal user, string number)
    {
        if (!TempHirePolicies.CanEdit(user))
        {
            return new { valid = false, message = NotAnEditor };
        }

        var text = (number ?? "").Trim();
        var errors = NumberErrors(text);
        if (errors.Count > 0)
        {
            return new
            {
                valid = false,
                message = "That isn't a phone number TempHire can save. Nothing was changed. Tell the user what to correct.",
                errors
            };
        }

        return new
        {
            valid = true,
            number = PhoneNumberFormatter.Format(text),
            next = "Choose the phone number to change with staffing_resource_choose_phone_number, with this number."
        };
    }

    /// <summary>
    /// The messages of the number property's rules that <paramref name="number"/> breaks.  No number
    /// at all is one: the format rule leaves that to <c>[Required]</c>, which the metadata's
    /// entity-wide <c>breeze</c> validator runs, not a rule of the property.
    /// </summary>
    private List<string> NumberErrors(string number) => string.IsNullOrWhiteSpace(number)
        ? ["A new phone number is required."]
        :
    [
        .. _validation.ValidateModel(new PhoneNumber { Number = number }, nameof(PhoneNumber), new ValidationOptions
            {
                RuleFilter = rule => string.Equals(rule.Property?.PropertyName, nameof(PhoneNumber.Number), StringComparison.OrdinalIgnoreCase)
            })
            .Select(e => e.ErrorMessage)
            .Distinct()
    ];

    // ------------------------------------------------------------------------------------------
    // Step 2: which phone number
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// The phone number to change: the one named, the only one, or the one the user picks.  Only for
    /// a valid new number: checked again here, before anything is asked, so a model that skips
    /// <c>format_phone_number</c> can't have the user pick for a number that will be refused.
    /// </summary>
    internal async Task<object> ChoosePhoneNumberAsync(
        ClaimsPrincipal user, IUserInput input, Guid staffingResourceId, string number, string phoneNumberType,
        CancellationToken cancellationToken)
    {
        if (!TempHirePolicies.CanEdit(user))
        {
            return new { chosen = false, message = NotAnEditor };
        }

        var newNumber = (number ?? "").Trim();
        var numberErrors = NumberErrors(newNumber);
        if (numberErrors.Count > 0)
        {
            return new
            {
                chosen = false,
                message = "The new number isn't a phone number TempHire can save, so no phone number was chosen. " +
                          "Nothing was changed. Tell the user what to correct, and ask for a corrected number.",
                errors = numberErrors
            };
        }

        if (await ResourceAsync(_db, staffingResourceId, cancellationToken) is not { } resource)
        {
            return new { chosen = false, message = UnknownResource };
        }

        var phoneNumbers = await PhoneNumbersOf(resource.Id).ToListAsync(cancellationToken);
        if (phoneNumbers.Count == 0)
        {
            return new { chosen = false, message = $"{resource.Name} has no phone number to change, and adding one isn't possible here." };
        }

        var type = phoneNumberType?.Trim();
        var named = string.IsNullOrEmpty(type)
            ? []
            : phoneNumbers.Where(p => p.TypeName.Equals(type, StringComparison.OrdinalIgnoreCase)
                                      || p.TypeName.Equals(StripSuffix(type), StringComparison.OrdinalIgnoreCase))
                .ToList();

        PhoneNumberRow chosen = null;
        if (named.Count == 1)
        {
            chosen = named[0];
        }
        else if (string.IsNullOrEmpty(type) && phoneNumbers.Count == 1)
        {
            chosen = phoneNumbers[0];
        }
        else
        {
            var question = string.IsNullOrEmpty(type) || named.Count > 1
                ? $"**{resource.Name}** has {phoneNumbers.Count} phone numbers. Which one do you want to update?"
                : $"**{resource.Name}** has no {type} phone number. Which phone number do you want to update?";

            var answer = input.Ask("phoneNumber", Choice(question, phoneNumbers.Select(p => (p.Id.ToString(), p.Label))),
                McpUserInput.Fingerprint(resource.Id, phoneNumbers.Select(p => (p.Id, p.RowVersion))));

            chosen = Chosen(answer) is { } id ? phoneNumbers.FirstOrDefault(p => p.Id.ToString() == id) : null;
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
            phoneNumberId = chosen.Id,
            phoneNumberType = chosen.TypeName,
            currentNumber = chosen.Number,
            newNumber = PhoneNumberFormatter.Format(newNumber),
            next = "Update the phone number with staffing_resource_update_phone_number, with this id and newNumber."
        };
    }

    /// <summary>"mobile phone" or "work number" for the type <c>Mobile</c> or <c>Work</c>.</summary>
    private static string StripSuffix(string type)
    {
        foreach (var suffix in new[] { " phone number", " number", " phone" })
        {
            if (type.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return type[..^suffix.Length].Trim();
            }
        }

        return type;
    }

    // ------------------------------------------------------------------------------------------
    // Step 3: check, confirm and save
    // ------------------------------------------------------------------------------------------

    /// <summary>The change the model asks for: which phone number, and its new number.</summary>
    internal sealed record PhoneNumberChange(Guid StaffingResourceId, Guid PhoneNumberId, string Number);

    /// <summary>Checks the change, asks the user to confirm it, and saves it.</summary>
    internal async Task<object> UpdatePhoneNumberAsync(
        ClaimsPrincipal user, IUserInput input, PhoneNumberChange change, CancellationToken cancellationToken)
    {
        if (!TempHirePolicies.CanEdit(user))
        {
            return new { updated = false, message = NotAnEditor };
        }

        if (await ResourceAsync(_db, change.StaffingResourceId, cancellationToken) is not { } resource)
        {
            return new { updated = false, message = UnknownResource };
        }

        // The phone number, by its id alone, then checked: one of another resource is refused rather
        // than simply not found, so the model learns it passed the wrong id.
        var tenantId = _db.CurrentTenantId;
        var stored = await _db.PhoneNumbers.AsNoTracking()
            .Include(p => p.PhoneNumberType)
            .FirstOrDefaultAsync(p => p.Id == change.PhoneNumberId, cancellationToken);
        if (stored is null || stored.TenantId != tenantId)
        {
            return new { updated = false, message = "No phone number with that id was found. Nothing was changed." };
        }

        if (stored.StaffingResourceId != resource.Id)
        {
            return new
            {
                updated = false,
                message = $"That phone number isn't one of {resource.Name}'s. Nothing was changed. " +
                          "Choose the phone number again with staffing_resource_choose_phone_number."
            };
        }

        // The stored phone number with the new number: only the number can change.
        var updated = Copy(stored);
        updated.Number = Clean(change.Number);
        var typeName = stored.PhoneNumberType.Name;

        // The validation rules, explicitly and before the user is asked: the same check the save
        // interceptor makes on every Breeze save.  On the number as given, so a number the rules
        // refuse isn't turned into one they accept by formatting it.
        var manager = new TempHirePersistenceManager(_db, user, _validation);
        var errors = await manager.ValidateAsync(updated, EntityState.Modified, cancellationToken);
        if (errors.Count > 0)
        {
            return new
            {
                updated = false,
                message = "The new phone number breaks the validation rules, so it can't be saved. Nothing was changed. " +
                          "Tell the user what to correct.",
                errors = errors.Select(e => e.ErrorMessage).Distinct()
            };
        }

        // Then written the way the save will store it, so the user confirms what is saved.
        updated.Number = PhoneNumberFormatter.Format(updated.Number) ?? updated.Number;

        var from = stored.Number;
        var to = updated.Number;
        if (from == to)
        {
            return new { updated = false, message = $"{resource.Name}'s {typeName} phone number already is {to}. Nothing was changed." };
        }

        var confirmation = input.Ask("confirm",
            Confirmation(
                $"Update **{resource.Name}**'s {typeName} phone number?\n\n" +
                $"- **Current:** {from}\n" +
                $"- **New:** {to}"),
            McpUserInput.Fingerprint(resource.Id, stored.Id, stored.RowVersion, updated.Number));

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
                message = "Someone else changed or deleted this phone number meanwhile. Nothing was changed. " +
                          "Start again with staffing_resource_choose_phone_number."
            };
        }

        // The change is done: the next one asks whom again.
        _chosenPeople.ForgetAll(user, tenantId);

        return new
        {
            updated = true,
            staffingResource = resource.Name,
            phoneNumberType = typeName,
            previousNumber = from,
            newNumber = to,
            // What was saved, for the client to refresh, and to remember in the conversation
            // (Agent/ToolResultChanges).
            changed = new[]
            {
                new
                {
                    entityType = nameof(PhoneNumber),
                    id = stored.Id,
                    staffingResourceId = resource.Id,
                    summary = $"Updated {resource.Name}'s {typeName} phone number from {from} to {to}."
                }
            }
        };
    }

    /// <summary>
    /// A Breeze save bundle that modifies one phone number's number, as the Breeze client sends it:
    /// the entity with its new number, and the number read as the original value.  See
    /// <c>AddressUpdateTools.SaveBundle</c>.
    /// </summary>
    private static JObject SaveBundle(PhoneNumber stored, PhoneNumber updated)
    {
        var entity = JObject.FromObject(updated, JsonSerializer.Create(new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore,
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore
        }));

        entity["entityAspect"] = new JObject
        {
            ["entityTypeName"] = $"{nameof(PhoneNumber)}:#{typeof(PhoneNumber).Namespace}",
            ["defaultResourceName"] = "PhoneNumbers",
            ["entityState"] = "Modified",
            ["originalValuesMap"] = new JObject { [nameof(PhoneNumber.Number)] = stored.Number }
        };

        return new JObject { ["entities"] = new JArray(entity), ["saveOptions"] = new JObject() };
    }

    /// <summary>The phone number's own values, without its navigation properties.</summary>
    private static PhoneNumber Copy(PhoneNumber p) => new()
    {
        Id = p.Id,
        Number = p.Number,
        PhoneNumberTypeId = p.PhoneNumberTypeId,
        StaffingResourceId = p.StaffingResourceId,
        Primary = p.Primary,
        Created = p.Created,
        CreatedUser = p.CreatedUser,
        Modified = p.Modified,
        ModifyUser = p.ModifyUser,
        RowVersion = p.RowVersion,
        TenantId = p.TenantId
    };

    // ------------------------------------------------------------------------------------------
    // Reading
    // ------------------------------------------------------------------------------------------

    private sealed record PhoneNumberRow(Guid Id, string TypeName, bool Primary, int RowVersion, string Number)
    {
        /// <summary>How a choice shows it: <c>Mobile: (206) 555-1234 (primary)</c>.</summary>
        public string Label => $"{TypeName}: {Number}{(Primary ? " (primary)" : "")}";
    }

    /// <summary>The resource's phone numbers, primary first, each checked to be the user's tenant's.</summary>
    private IQueryable<PhoneNumberRow> PhoneNumbersOf(Guid resourceId)
    {
        var tenantId = _db.CurrentTenantId;
        return _db.PhoneNumbers.AsNoTracking()
            .Where(p => p.StaffingResourceId == resourceId && p.TenantId == tenantId)
            .OrderByDescending(p => p.Primary).ThenBy(p => p.PhoneNumberType.Name)
            .Select(p => new PhoneNumberRow(p.Id, p.PhoneNumberType.Name, p.Primary, p.RowVersion, p.Number));
    }
}
