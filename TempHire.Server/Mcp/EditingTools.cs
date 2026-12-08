using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TempHire.Model;

namespace TempHire.Server.Mcp;

/// <summary>
/// What the MCP tools that change data share: the address update (<see cref="AddressUpdateTools"/>)
/// and the phone number update (<see cref="PhoneNumberUpdateTools"/>).  Both work the same way -
/// choose the person (<see cref="StaffingResourceChoiceTools"/>), choose what to change, prepare
/// the new value, then check, confirm and save - and all are for editors only.
/// </summary>
internal static class EditingTools
{
    /// <summary>All the tools that change data: for editors only (see <see cref="McpAccessRules"/>).</summary>
    public static readonly IReadOnlySet<string> Names =
        new HashSet<string>(StaffingResourceChoiceTools.Names.Concat(AddressUpdateTools.Names).Concat(PhoneNumberUpdateTools.Names));

    public const string NotAnEditor =
        "Access denied: only editors can make changes, and this user can only read the staffing data. " +
        "Tell the user they can't make changes. Nothing was changed.";

    /// <summary>
    /// A wrong id, most likely one the model made up: ids from earlier answers are not in the
    /// conversation, and a model may invent one rather than look it up.  It says how to go on,
    /// as "not found" alone was taken to mean that the person doesn't exist.
    /// </summary>
    public const string UnknownResource =
        "No staffing resource with that id was found: the id is wrong, which doesn't mean the person doesn't exist. " +
        "Nothing was changed. Don't tell the user or ask them anything: call choose_staffing_resource now with the " +
        "person's full name, from the conversation, and go on with the id it returns.";

    public const string CannotAsk =
        "This MCP client can't ask the user to choose or confirm, so nothing can be changed from it. " +
        "Nothing was changed.";

    /// <summary>Refuses a client that can't ask the user; otherwise runs the tool.</summary>
    public static Task<object> Run(
        McpServer server, RequestContext<CallToolRequestParams> context, IDataProtectionProvider protection,
        Func<IUserInput, Task<object>> tool)
    {
        var input = new McpUserInput(server, context, protection);
        return input.Supported ? tool(input) : Task.FromResult<object>(new { updated = false, message = CannotAsk });
    }

    // ------------------------------------------------------------------------------------------
    // Reading
    // ------------------------------------------------------------------------------------------

    public sealed record ResourceRow(Guid Id, string Name);

    /// <summary>
    /// The staffing resource, if it is the user's tenant's.  The query filter already limits the
    /// query to that tenant; the explicit tenant check repeats it here, where the change is made.
    /// </summary>
    public static async Task<ResourceRow> ResourceAsync(TempHireDbContext db, Guid id, CancellationToken cancellationToken)
    {
        var tenantId = db.CurrentTenantId;
        var row = await db.StaffingResources.AsNoTracking()
            .Where(r => r.Id == id && r.TenantId == tenantId)
            .Select(r => new { r.Id, r.FirstName, r.MiddleName, r.LastName })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null || tenantId is null
            ? null
            : new ResourceRow(row.Id, string.Join(" ", new[] { row.FirstName, row.MiddleName, row.LastName }
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())));
    }

    public static string Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // ------------------------------------------------------------------------------------------
    // Questions
    // ------------------------------------------------------------------------------------------

    /// <summary>The form field a choice is made in.</summary>
    public const string ChoiceField = "choice";

    /// <summary>Pick one of <paramref name="options"/> (value, label): a single required choice.</summary>
    public static ElicitRequestParams Choice(string message, IEnumerable<(string Value, string Label)> options) => new()
    {
        Message = message,
        RequestedSchema = new ElicitRequestParams.RequestSchema
        {
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
            {
                [ChoiceField] = new ElicitRequestParams.TitledSingleSelectEnumSchema
                {
                    Title = "Choose one",
                    OneOf = [.. options.Select(o => new ElicitRequestParams.EnumSchemaOption { Const = o.Value, Title = o.Label })]
                }
            },
            Required = [ChoiceField]
        }
    };

    /// <summary>Confirm or cancel: a form without fields.</summary>
    public static ElicitRequestParams Confirmation(string message) => new()
    {
        Message = message,
        RequestedSchema = new ElicitRequestParams.RequestSchema
        {
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>()
        }
    };

    /// <summary>The value the user chose, if they accepted.</summary>
    public static string Chosen(ElicitResult answer) =>
        answer.IsAccepted && answer.Content?.TryGetValue(ChoiceField, out var value) == true
            && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;
}
