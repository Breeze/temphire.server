using System.Security.Claims;
using Breeze.Persistence;
using Breeze.Persistence.EFCore;
using Microsoft.EntityFrameworkCore;
using ValidationService = IdeaBlade.Validation.ValidationService;
using Newtonsoft.Json.Linq;
using TempHire.Model;
using TempHire.Server.Auth;
using TempHire.Server.PhoneNumbers;

// Both Breeze and EF Core define an `EntityState`, and they are not the same enum: this file works
// with Breeze's, which describes what the *client* sent in the save bundle.
using EntityState = Breeze.Persistence.EntityState;

namespace TempHire.Server.Persistence;

/// <summary>
/// The Breeze equivalent of <c>DomainModel/SaveInterceptor.cs</c>
/// (DevForce's <c>EntityServerSaveInterceptor</c>).
///
/// <para>The original did three things on every save; all three are reproduced here:</para>
/// <list type="number">
///   <item>
///     <b>Authorization.</b>  <c>DefaultAuthorization</c> was <c>false</c>, so nothing could be saved
///     unless its type carried <c>[ClientCanSave(true)]</c> - which only <c>AuditEntityBase</c> did.
///     Here <see cref="BeforeSaveEntity"/> enforces the same rule.
///   </item>
///   <item>
///     <b>Validation.</b>  <c>ValidateSave</c> spun up a sandbox EntityManager, restored the cache
///     state into it and called <c>Validate</c> on every entity so that cross-entity rules
///     ("a resource must have an address") could see the whole graph.  Neither Breeze nor EF Core
///     validates on save, so <see cref="ValidateSaveAsync"/> does it here: the validation metadata,
///     the entities' data annotations and cross-entity rules included, against what the database
///     will hold after the save.
///   </item>
///   <item>
///     <b>Audit columns.</b>  <c>ExecuteSave</c> stamped Created/Modified and the user name.
///     Same here, plus the RowVersion bump that DevForce's
///     <c>ConcurrencyStrategy.AutoIncrement</c> used to do for us.
///   </item>
/// </list>
/// <para>
/// And one thing the original didn't: every phone number saved is written the preferred way,
/// <c>(206) 555-1234</c> (<see cref="FormatPhoneNumbers"/>), as the clients write it when the user
/// leaves the field.  So a save that skipped the clients' formatting stores it all the same.
/// </para>
/// <para>
/// Saves are asynchronous (<c>SaveChangesAsync</c>): validation rules may be, and the rules
/// read the database.  Breeze's asynchronous save calls the synchronous hooks as well as the
/// asynchronous ones, so the per-entity checks stay in <see cref="BeforeSaveEntity"/>, and the rest is
/// in <see cref="BeforeSaveEntitiesAsync"/>.  The synchronous <see cref="SaveChanges"/> would skip it,
/// so it refuses to run.
/// </para>
/// </summary>
/// <param name="dbContext">The staffing data the save goes to.</param>
/// <param name="principal">The signed-in user: their role decides whether they may save, and their name goes in the audit columns.</param>
/// <param name="validation">
/// Checks the validation metadata, data annotations included, on every save.
/// </param>
public class TempHirePersistenceManager(
    TempHireDbContext dbContext,
    ClaimsPrincipal principal,
    ValidationService validation)
    : EFPersistenceManager<TempHireDbContext>(dbContext)
{
    private readonly ClaimsPrincipal _principal = principal;
    private readonly ValidationService _validation = validation ?? throw new ArgumentNullException(nameof(validation));

    private string CurrentUserName =>
        _principal?.Identity?.Name
        ?? _principal?.FindFirst(ClaimTypes.Name)?.Value
        ?? "Unknown";

    /// <summary>
    /// Breeze's metadata, without multi-tenancy and without columns only the database uses (shadow
    /// properties, such as the key of the unique index on skills).  The tenant is the server's business: the client
    /// never reads or writes a tenant id (it is also <c>[JsonIgnore]</c>), so the <c>TenantId</c>
    /// columns and the <c>Tenant</c> type are left out.  Left in, the client would generate them
    /// into its entity classes and require a value for every new entity.
    ///
    /// <para>
    /// Breeze gives a <c>DateTime</c> property its <c>date</c> validator but not a
    /// <c>DateOnly</c> one (date of birth, hire date, a job's From and To), and the client only runs
    /// the validators the metadata lists.  Added here, so a date that isn't one is caught on the
    /// client, as it was when these were <c>DateTime</c>s.
    /// </para>
    /// </summary>
    protected override string BuildJsonMetadata()
    {
        var metadata = JObject.Parse(base.BuildJsonMetadata());

        if (metadata["structuralTypes"] is JArray types)
        {
            foreach (var tenantType in types.Where(t => (string)t["shortName"] == nameof(Tenant)).ToList())
            {
                tenantType.Remove();
            }

            foreach (var entityType in Context.Model.GetEntityTypes())
            {
                var shadow = entityType.GetProperties().Where(p => p.IsShadowProperty()).Select(p => p.Name).ToHashSet();
                foreach (var property in types
                             .Where(t => (string)t["shortName"] == entityType.ClrType.Name)
                             .SelectMany(t => t["dataProperties"])
                             .Where(p => shadow.Contains((string)p["nameOnServer"]))
                             .ToList())
                {
                    property.Remove();
                }
            }

            foreach (var properties in types.Select(t => t["dataProperties"]).OfType<JArray>())
            {
                foreach (var tenantId in properties
                             .Where(p => (string)p["nameOnServer"] == nameof(ITenantOwned.TenantId))
                             .ToList())
                {
                    tenantId.Remove();
                }

                foreach (var dateOnly in properties.Where(p => (string)p["dataType"] == "DateOnly"))
                {
                    var validators = dateOnly["validators"] as JArray ?? (JArray)(dateOnly["validators"] = new JArray());
                    if (!validators.Any(v => (string)v["name"] == "date"))
                    {
                        validators.Add(new JObject { ["name"] = "date" });
                    }
                }
            }
        }

        if (metadata["resourceEntityTypeMap"] is JObject resources)
        {
            foreach (var tenants in resources.Properties()
                         .Where(p => ((string)p.Value)?.StartsWith(nameof(Tenant) + ":#") == true)
                         .ToList())
            {
                tenants.Remove();
            }
        }

        return metadata.ToString(Newtonsoft.Json.Formatting.None);
    }

    /// <summary>
    /// Only an editor may save.  Enforced here, in the save interceptor, rather than only on the
    /// controller action, so every save that goes through Breeze is checked, whatever calls it.
    /// Readers can still query; the client hides its editing commands from them, so this is the
    /// guard against a hand-made request.  Answers 403 (see the exception filter in Program.cs).
    /// </summary>
    private void EnsureMaySave()
    {
        if (!TempHirePolicies.CanEdit(_principal))
        {
            throw new UnauthorizedAccessException("Only editors can save changes. You have read-only access.");
        }
    }

    /// <summary>
    /// Replaces <c>SaveInterceptor.DefaultAuthorization = false</c> plus <c>[ClientCanSave]</c>.
    /// Returning false tells Breeze to silently drop the entity from the save; throwing makes the
    /// rejection explicit, which is what the original did (it failed the whole save).
    /// </summary>
    protected override bool BeforeSaveEntity(EntityInfo entityInfo)
    {
        _bundleRead = true;

        // Breeze calls this for each entity before BeforeSaveEntitiesAsync, so the role is checked here
        // first: a reader's save is refused before anything else looks at it.
        EnsureMaySave();

        if (entityInfo.Entity is not AuditEntityBase)
        {
            throw new EntityErrorsException(
                $"Entities of type '{entityInfo.Entity.GetType().Name}' may not be saved by the client.",
                [
                    new EntityError
                    {
                        ErrorName = "NotAuthorized",
                        EntityTypeName = entityInfo.Entity.GetType().FullName,
                        KeyValues = KeyValuesOf(entityInfo.Entity),
                        ErrorMessage = "This entity type is read-only."
                    }
                ])
            {
                StatusCode = System.Net.HttpStatusCode.Forbidden
            };
        }

        return true;
    }

    /// <summary>
    /// Saves a Breeze save bundle, as Breeze's <c>SaveChangesAsync</c> does, but a bundle Breeze
    /// can't read - a date that isn't one, a number too large for a decimal, a value of the wrong
    /// JSON type - fails with an <see cref="UnreadableSaveBundleException"/>, which answers 400,
    /// rather than with the deserializer's own exception, which answers 500 as if the server had
    /// failed.  Breeze reads every entity of the bundle before it calls <see cref="BeforeSaveEntity"/>
    /// for any of them, so whatever fails before that is the reading.
    /// <para>
    /// Unless the caller chooses otherwise, validating and writing are one transaction
    /// (<see cref="OneTransaction"/>).
    /// </para>
    /// </summary>
    public new async Task<SaveResult> SaveChangesAsync(
        JObject saveBundle, TransactionSettings transactionSettings = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.SaveChangesAsync(saveBundle, transactionSettings ?? OneTransaction, cancellationToken);
        }
        catch (Exception e) when (!_bundleRead && e is not OperationCanceledException)
        {
            throw new UnreadableSaveBundleException(e);
        }
    }

    /// <summary>
    /// Has Breeze start a transaction before the save is validated, and commit it once everything is
    /// written.  Breeze's default is none, which leaves it to EF Core to write all or nothing.  But
    /// rows that trade values, such as two addresses that swap types, are written in two steps, which
    /// must succeed or fail together (<c>TempHire.Model/UniqueValueSwaps.cs</c>).
    /// </summary>
    private static readonly TransactionSettings OneTransaction = new() { TransactionType = TransactionType.DbTransaction };

    /// <summary>Set once Breeze has read the save bundle's entities: see <see cref="SaveChangesAsync"/>.</summary>
    private bool _bundleRead;

    /// <summary>Not supported: a save must be asynchronous, see <c>SaveChangesAsync</c>.</summary>
    public new SaveResult SaveChanges(JObject saveBundle, TransactionSettings transactionSettings = null) =>
        throw new NotSupportedException(
            "TempHire saves asynchronously, so that validation rules can be asynchronous: use SaveChangesAsync.");

    protected override async Task<Dictionary<Type, List<EntityInfo>>> BeforeSaveEntitiesAsync(
        Dictionary<Type, List<EntityInfo>> saveMap, CancellationToken cancellationToken)
    {
        _bundleRead = true;
        EnsureMaySave();
        StampAuditColumns(saveMap);
        await LockResourcesAsync(saveMap, cancellationToken);
        await ValidateSaveAsync(saveMap, cancellationToken);
        FormatPhoneNumbers(saveMap);

        return await base.BeforeSaveEntitiesAsync(saveMap, cancellationToken);
    }

    /// <summary>
    /// Makes saves of the same staffing resource take turns, from before they are validated until they
    /// are committed.
    /// <para>
    /// Without it, two users can each delete a different one of a resource's last two addresses at
    /// the same moment.  Both saves are validated before either is written, both see an address left,
    /// and the resource ends up with none.  Here the second save waits for the first to commit, then
    /// validates against what it left, and is refused with the rule's message.
    /// </para>
    /// <para>
    /// The lock is the one SQL Server puts on any row a transaction updates, held until the
    /// transaction ends (<see cref="OneTransaction"/>).  The update sets the version to itself, so it
    /// changes nothing.  It works because every rule that reads other rows is about one resource and
    /// its children; a rule that compares resources with each other would need more.
    /// </para>
    /// <para>
    /// Not the serializable isolation level, which closes the gap too, but by locking the ranges of rows
    /// the validation read.  Saves of unrelated resources then deadlocked often when measured.
    /// </para>
    /// </summary>
    private async Task LockResourcesAsync(Dictionary<Type, List<EntityInfo>> saveMap, CancellationToken cancellationToken)
    {
        // A resource this save adds isn't in the database yet, so no one else can be saving it.
        var added = saveMap.SelectMany(kv => kv.Value)
            .Where(info => info.EntityState == EntityState.Added)
            .Select(info => info.Entity)
            .OfType<StaffingResource>()
            .Select(resource => resource.Id)
            .ToHashSet();

        // One at a time and always in the same order: otherwise two saves that each move a child
        // between the same two resources could each hold the one the other waits for.
        foreach (var id in SaveValidationStore.ResourcesConcerned(saveMap).Where(id => !added.Contains(id)).Order())
        {
            await Context.StaffingResources
                .Where(resource => resource.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.RowVersion, r => r.RowVersion), cancellationToken);
        }
    }

    /// <summary>
    /// Writes every phone number the save adds or changes as <c>(206) 555-1234</c>
    /// (<see cref="PhoneNumberFormatter"/>), whatever format the client sent: the clients format a
    /// number when the user leaves the field, but a save may come from elsewhere.
    ///
    /// <para>
    /// After the validation, so it only rewrites numbers the <c>PHONE_NUMBER_FORMAT</c> rule
    /// accepted (the save fails otherwise): <c>206-555.1234</c> has ten digits but is refused, not
    /// quietly turned into a valid number.  The preferred format passes the same rule, so there is
    /// nothing to check again.  The save result carries the number as saved, so the Breeze client
    /// shows it that way.
    /// </para>
    /// <para>
    /// A modified phone number is formatted whatever the client changed: Breeze has EF Core write
    /// all of a modified entity's columns, so a number stored before the formatting is written the
    /// preferred way the next time its phone number is saved, for any change.
    /// </para>
    /// </summary>
    private static void FormatPhoneNumbers(Dictionary<Type, List<EntityInfo>> saveMap)
    {
        if (!saveMap.TryGetValue(typeof(PhoneNumber), out var phoneNumbers))
        {
            return;
        }

        foreach (var entityInfo in phoneNumbers.Where(e => e.EntityState is EntityState.Added or EntityState.Modified))
        {
            var phoneNumber = (PhoneNumber)entityInfo.Entity;
            phoneNumber.Number = PhoneNumberFormatter.Format(phoneNumber.Number) ?? phoneNumber.Number;
        }
    }

    /// <summary>Port of <c>SaveInterceptor.ExecuteSave</c>.</summary>
    private void StampAuditColumns(Dictionary<Type, List<EntityInfo>> saveMap)
    {
        var now = DateTime.UtcNow;
        var user = CurrentUserName;

        foreach (var entityInfo in saveMap.SelectMany(kv => kv.Value))
        {
            if (entityInfo.Entity is not AuditEntityBase entity)
            {
                continue;
            }

            switch (entityInfo.EntityState)
            {
                case EntityState.Added:
                    entity.Created = now;
                    entity.CreatedUser = user;
                    entity.Modified = now;
                    entity.ModifyUser = user;
                    entity.RowVersion = 1;
                    break;

                case EntityState.Modified:
                    entity.Modified = now;
                    entity.ModifyUser = user;
                    IncrementRowVersion(entityInfo, entity);
                    break;
            }
        }
    }

    /// <summary>
    /// The new version of a modified row - what DevForce's <c>ConcurrencyStrategy.AutoIncrement</c>
    /// did.  EF Core compares the stored row with the <i>original</i> <c>RowVersion</c>, the
    /// version the client loaded, in the UPDATE's WHERE clause, and writes the current one.
    /// <para>
    /// The Breeze client increments it itself before it saves, and sends the version it loaded
    /// among the original values; then there is nothing to do.  Any other client may not: then
    /// the version it sent is the one it loaded, so it is recorded as the original value, which
    /// Breeze hands to EF Core, and incremented.
    /// </para>
    /// </summary>
    private static void IncrementRowVersion(EntityInfo entityInfo, AuditEntityBase entity)
    {
        entityInfo.OriginalValuesMap ??= [];
        if (entityInfo.OriginalValuesMap.TryAdd(nameof(AuditEntityBase.RowVersion), entity.RowVersion))
        {
            entity.RowVersion += 1;
        }
    }

    /// <summary>
    /// Port of <c>SaveInterceptor.ValidateSave</c>.  Neither Breeze nor EF Core validates on save,
    /// so this is the server's check behind the client's own validation, and it is the same check:
    /// the validation metadata (<c>Validation/validation.metadata.json</c>), which the client
    /// installs into Breeze.  Its global <c>breeze</c> validator is, on the server, the entities'
    /// data annotations ([Required], [StringLength], ... - registered in Program.cs), the same
    /// annotations Breeze publishes to the client as validators; the rest are the rules beyond
    /// them, cross-entity ones included.  All of it sees the database as it will be after the save
    /// (<see cref="SaveValidationStore"/>), so "a resource keeps an address" also catches a save
    /// that deletes a resource's last address on its own.  Asynchronous rules run too.
    /// </summary>
    private async Task ValidateSaveAsync(Dictionary<Type, List<EntityInfo>> saveMap, CancellationToken cancellationToken)
    {
        var errors = await ValidationErrorsAsync(saveMap, cancellationToken);

        if (errors.Count > 0)
        {
            throw new EntityErrorsException(
                string.Join("\n", errors.Select(e => e.ErrorMessage).Distinct()), errors);
        }
    }

    /// <summary>
    /// Writes the save.  If the database refuses it - one of the constraints that mirror the rules
    /// (<c>TempHireDbContext.OnModelCreating</c>) - something else wrote between this one's validation
    /// and its writing.  Not another save through here, which waits its turn
    /// (<see cref="LockResourcesAsync"/>), but a script or another program might.  Its changes can be read now, so validating again finds the rule that is
    /// broken, and the user gets that rule's message on the entity it is about instead of the
    /// database's.  If no rule is broken, the database's error stands.
    /// </summary>
    protected override async Task SaveChangesCoreAsync(SaveWorkState saveWorkState, CancellationToken cancellationToken)
    {
        try
        {
            await base.SaveChangesCoreAsync(saveWorkState, cancellationToken);
        }
        // Breeze wraps the DbUpdateException; a concurrency conflict is an EntityErrorsException already.
        catch (Exception e) when (e is not EntityErrorsException && (e as DbUpdateException ?? e.InnerException) is DbUpdateException)
        {
            await ValidateSaveAsync(saveWorkState.SaveMap, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// The errors a save of <paramref name="entity"/> in <paramref name="state"/> would fail with,
    /// without saving it: the same check <see cref="ValidateSaveAsync"/> makes on every save, against
    /// the database as it would be after it.  For code that changes data outside a Breeze save
    /// bundle and must check it before it asks the user to confirm, such as Quinn's address and phone
    /// number updates (<c>Mcp/AddressUpdateTools</c>, <c>Mcp/PhoneNumberUpdateTools</c>).  The save that follows still checks it again.
    /// </summary>
    public Task<IReadOnlyList<EntityError>> ValidateAsync(object entity, EntityState state, CancellationToken cancellationToken)
    {
        var saveMap = new Dictionary<Type, List<EntityInfo>> { [entity.GetType()] = [CreateEntityInfo(entity, state)] };
        return ValidationErrorsAsync(saveMap, cancellationToken);
    }

    private async Task<IReadOnlyList<EntityError>> ValidationErrorsAsync(
        Dictionary<Type, List<EntityInfo>> saveMap, CancellationToken cancellationToken)
    {
        var store = await SaveValidationStore.CreateAsync(Context, saveMap, cancellationToken);
        return [.. (await _validation.ValidateEntitiesAsync(store, cancellationToken: cancellationToken)).SelectMany(ToEntityErrors)];
    }

    /// <summary>
    /// A validation metadata error as Breeze <see cref="EntityError"/>s: one for each property the
    /// error is about (a rule comparing two dates is about both), or one for the entity as a whole.
    /// The metadata names properties as the client does (<c>stateId</c>); the validation service's
    /// naming convention (camelCase, the default) has the errors name them as the entities do
    /// (<c>StateId</c>), both in <c>PropertyNames</c>, which the Breeze client maps back to its own
    /// names, and in a property rule's message: <c>'StateId' is required</c>.
    /// </summary>
    private IEnumerable<EntityError> ToEntityErrors(IdeaBlade.Validation.ValidationError error)
    {
        var entity = error.Model!;
        var propertyNames = error.PropertyNames.Count > 0 ? error.PropertyNames : [null];

        return propertyNames.Select(propertyName => new EntityError
        {
            ErrorName = error.Id,
            EntityTypeName = entity.GetType().FullName,
            KeyValues = KeyValuesOf(entity),
            PropertyName = propertyName,
            ErrorMessage = error.ErrorMessage
        });
    }

    /// <summary>
    /// The primary key values of an entity, for an <see cref="EntityError"/>.  Read from the EF
    /// model here rather than with Breeze's <c>GetKeyValues</c>, which threw a
    /// NullReferenceException for these entities.
    /// </summary>
    private object[] KeyValuesOf(object entity)
    {
        var entityType = Context.Model.FindEntityType(entity.GetType())
            ?? throw new InvalidOperationException($"{entity.GetType().Name} is not an entity type of the model.");
        return [.. entityType.FindPrimaryKey()!.Properties.Select(p => p.PropertyInfo?.GetValue(entity))];
    }
}
