using System.Reflection;
using Breeze.Persistence;
using IdeaBlade.Validation;
using Microsoft.EntityFrameworkCore;

using EntityState = Breeze.Persistence.EntityState;

namespace TempHire.Server.Persistence;

/// <summary>
/// What the validation rules see during a save: the database as it will be once the save is done.
///
/// <para>
/// A Breeze save bundle holds only what the client changed.  A rule such as "a staffing resource has
/// at least one address" (<c>store('Address').some(...)</c> in the validation metadata) needs the
/// resource's other addresses too, the ones already stored.  So, for the aggregates the save concerns
/// (<see cref="SaveAggregates"/>), whatever their types:
/// </para>
/// <list type="bullet">
///   <item>
///     <see cref="Entities"/>, the entities to validate, are those the save adds or modifies, plus
///     the stored roots whose children it changes.  Deleting a resource's last address breaks a
///     rule of the resource, even when the resource itself is not in the save.
///   </item>
///   <item>
///     <see cref="GetEntities"/>, behind <c>store(type)</c>, returns the stored roots and children of
///     those aggregates, with the save's deletions taken out and its additions and changes put in.
///   </item>
/// </list>
/// <para>
/// Everything is read from the database up front, asynchronously, by <see cref="CreateAsync"/>:
/// the rules call <c>store(type)</c> while they evaluate, which can't wait for a query.  Rows are
/// read with <c>AsNoTracking</c>: Breeze attaches the save's entities to the same
/// <c>DbContext</c>, so nothing read here may be tracked.  The children of a root that is being
/// deleted are left out; a resource on its way out need not keep an address.
/// </para>
/// </summary>
internal sealed class SaveValidationStore : IValidationEntityStore, IValidationEntityTypeLookup
{
    private static readonly MethodInfo StoredMethod =
        typeof(SaveValidationStore).GetMethod(nameof(StoredAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly DbContext _context;
    private readonly HashSet<object> _pendingKeys;
    private readonly Dictionary<Type, List<object>> _storedChildren;
    private readonly Dictionary<string, List<object>> _byType = [];

    private SaveValidationStore(
        DbContext context,
        List<EntityInfo> pending,
        List<object> entities,
        Dictionary<Type, List<object>> storedChildren)
    {
        _context = context;
        _pendingKeys = [.. pending.Select(info => KeyOf(context, info.Entity))];
        _storedChildren = storedChildren;
        Entities = entities;
    }

    /// <summary>Reads what the rules may need for this save from the database.</summary>
    public static async Task<SaveValidationStore> CreateAsync(
        DbContext context, Dictionary<Type, List<EntityInfo>> saveMap, SaveAggregates aggregates, CancellationToken cancellationToken)
    {
        var pending = saveMap.SelectMany(kv => kv.Value).ToList();
        var live = pending.Where(info => info.EntityState != EntityState.Deleted).Select(info => info.Entity).ToList();

        var storedRoots = new List<object>();
        var storedChildren = new Dictionary<Type, List<object>>();
        foreach (var roots in aggregates.Roots.Where(root => root.State != EntityState.Deleted).GroupBy(root => root.Type))
        {
            // The roots that aren't in the save themselves.
            var onlyChildrenSaved = roots.Where(root => root.State is null).Select(root => root.Id).ToList();
            if (onlyChildrenSaved.Count > 0)
            {
                storedRoots.AddRange(await ReadAsync(roots.Key, "Id", onlyChildrenSaved));
            }

            // All their children, of every type a rule might read.
            var ids = roots.Select(root => root.Id).ToList();
            foreach (var childType in context.Model.GetEntityTypes().Where(t => SaveAggregates.RootTypeOf(t.ClrType) == roots.Key))
            {
                storedChildren[childType.ClrType] = await ReadAsync(childType.ClrType, SaveAggregates.RootIdProperty(childType), ids);
            }
        }

        return new SaveValidationStore(context, pending, [.. live, .. storedRoots], storedChildren);

        Task<List<object>> ReadAsync(Type type, string property, List<Guid> ids) =>
            (Task<List<object>>)StoredMethod.MakeGenericMethod(type).Invoke(null, [context, property, ids, cancellationToken])!;
    }

    /// <summary>The entities to validate.</summary>
    public IReadOnlyList<object> Entities { get; }

    /// <summary>The entities of a type as they will be after the save, for <c>store(type)</c>.</summary>
    public IEnumerable<object> GetEntities(string entityType)
    {
        if (!_byType.TryGetValue(entityType, out var entities))
        {
            var clrType = _context.Model.GetEntityTypes().FirstOrDefault(t => t.ClrType.Name == entityType)?.ClrType;
            var stored = clrType is not null && _storedChildren.TryGetValue(clrType, out var rows) ? rows : [];

            // The stored children the save doesn't touch, and everything that is validated: what the
            // save adds and changes, and the stored roots.
            entities = [.. stored
                .Where(entity => !_pendingKeys.Contains(KeyOf(_context, entity)))
                .Concat(Entities.Where(entity => entity.GetType().Name == entityType))];

            _byType[entityType] = entities;
        }

        return entities;
    }

    /// <summary>The stored rows of a type whose <paramref name="property"/> is one of the given ids.</summary>
    private static async Task<List<object>> StoredAsync<T>(
        DbContext context, string property, List<Guid> ids, CancellationToken cancellationToken) where T : class
    {
        var rows = await context.Set<T>().AsNoTracking()
            .Where(row => ids.Contains(EF.Property<Guid>(row, property)))
            .ToListAsync(cancellationToken);
        return [.. rows.Cast<object>()];
    }

    private static object KeyOf(DbContext context, object entity)
    {
        var key = context.Model.FindEntityType(entity.GetType())?.FindPrimaryKey()?.Properties.Single().PropertyInfo;
        return (entity.GetType(), key?.GetValue(entity));
    }
}
