using System.Reflection;
using System.Transactions;
using Breeze.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using TempHire.Model;

using EntityState = Breeze.Persistence.EntityState;

namespace TempHire.Server.Persistence;

/// <summary>
/// The aggregates a save concerns, such as a staffing resource with its addresses, phone numbers,
/// rates, skills and work experience.  The one place that works this out: the save locks these
/// aggregates (<see cref="LockAsync"/>), and the rules see what is stored of them
/// (<see cref="SaveValidationStore"/>).
/// <para>
/// Nothing here names an entity type.  A child says which aggregate it belongs to with
/// <see cref="IHasRoot{TRoot}"/>, and the EF Core model has the foreign key.  Any other entity is the
/// root of its own aggregate.  So a new aggregate needs no change here: implement
/// <c>IHasRoot&lt;NewRoot&gt;</c> on its children, and give each a foreign key to the root, children of
/// children too.  <c>SaveAggregatesTests</c> fails for a child that doesn't name its root.
/// </para>
/// </summary>
internal sealed class SaveAggregates
{
    private static readonly MethodInfo LockMethod =
        typeof(SaveAggregates).GetMethod(nameof(LockRootAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly List<Root> _roots;

    private SaveAggregates(List<Root> roots) => _roots = roots;

    /// <summary>The root of an aggregate, and what the save does to the root itself, if anything.</summary>
    /// <param name="Type">The root's entity type.</param>
    /// <param name="Id">The root's key.</param>
    /// <param name="State">What the save does to the root; null if it only concerns its children.</param>
    public sealed record Root(Type Type, Guid Id, EntityState? State);

    /// <summary>The aggregates' roots, in a fixed order: by type, then by key.</summary>
    public IReadOnlyList<Root> Roots => _roots;

    /// <summary>
    /// Finds the aggregates: those whose root is in the save, and those a child in the save belongs to
    /// now or belonged to before (a child moved to another root leaves its old one).
    /// </summary>
    public static SaveAggregates Of(Dictionary<Type, List<EntityInfo>> saveMap, IModel model)
    {
        var states = new Dictionary<(Type Type, Guid Id), EntityState?>();

        foreach (var info in saveMap.SelectMany(kv => kv.Value))
        {
            var type = info.Entity.GetType();
            if (RootTypeOf(type) is not { } rootType)
            {
                states[(type, (Guid)type.GetProperty("Id")!.GetValue(info.Entity)!)] = info.EntityState;
                continue;
            }

            var rootId = RootIdProperty(model.FindEntityType(type)!);
            states.TryAdd((rootType, (Guid)type.GetProperty(rootId)!.GetValue(info.Entity)!), null);
            if (OriginalRootId(info, rootId) is { } originalId)
            {
                states.TryAdd((rootType, originalId), null);
            }
        }

        return new SaveAggregates([.. states
            .Select(s => new Root(s.Key.Type, s.Key.Id, s.Value))
            .OrderBy(root => root.Type.FullName, StringComparer.Ordinal)
            .ThenBy(root => root.Id)]);
    }

    /// <summary>The type of the aggregate root a child type belongs to; null if it isn't a child.</summary>
    public static Type RootTypeOf(Type type) =>
        type.GetInterfaces()
            .SingleOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IHasRoot<>))
            ?.GetGenericArguments()[0];

    /// <summary>The name of a child's property with its root's key: its foreign key to the root's type.</summary>
    public static string RootIdProperty(IEntityType childType)
    {
        var rootType = RootTypeOf(childType.ClrType);
        var keys = childType.GetForeignKeys().Where(key => key.PrincipalEntityType.ClrType == rootType).ToList();
        return keys.Count == 1
            ? keys[0].Properties.Single().Name
            : throw new InvalidOperationException(
                $"{childType.ClrType.Name} must have one foreign key to its aggregate root, {rootType?.Name}, but has {keys.Count}.");
    }

    /// <summary>
    /// Makes saves of the same aggregate take turns, from before they are validated until they are
    /// committed.
    /// <para>
    /// Without it, two users can each delete a different one of a resource's last two addresses at
    /// the same moment.  Both saves are validated before either is written, both see an address left,
    /// and the resource ends up with none.  Here the second save waits for the first to commit, then
    /// validates against what it left, and is refused with the rule's message.
    /// </para>
    /// <para>
    /// The lock is the one SQL Server puts on any row a transaction updates, held until the
    /// transaction ends, so this needs one (<see cref="TempHirePersistenceManager"/> has Breeze start
    /// it).  The update sets the root's version to itself, so it changes nothing.  It works because
    /// every rule that reads other rows is about one aggregate; a rule that compares aggregates with
    /// each other would need more.
    /// </para>
    /// <para>
    /// Not the serializable isolation level, which closes the gap too, but by locking the ranges of rows
    /// the validation read.  Saves of unrelated resources then deadlocked often when measured.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// There is no transaction.  Each lock would be gone as soon as it was taken, with nothing to show
    /// that it protects nothing.
    /// </exception>
    public async Task LockAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is null && Transaction.Current is null)
        {
            throw new InvalidOperationException(
                "A save must run in a transaction, which holds the lock on its aggregates until everything is written: "
                + $"use {nameof(TransactionType)}.{nameof(TransactionType.DbTransaction)}.");
        }

        // One at a time, in the order of Roots: otherwise two saves that each move a child between the
        // same two roots could each hold the one the other waits for.  A root this save adds isn't in
        // the database yet, so no one else can be saving it.
        foreach (var root in _roots.Where(root => root.State != EntityState.Added))
        {
            await (Task)LockMethod.MakeGenericMethod(root.Type).Invoke(null, [context, root.Id, cancellationToken])!;
        }
    }

    private static Task LockRootAsync<T>(DbContext context, Guid id, CancellationToken cancellationToken) where T : AuditEntityBase =>
        context.Set<T>()
            .Where(root => EF.Property<Guid>(root, "Id") == id)
            .ExecuteUpdateAsync(u => u.SetProperty(root => root.RowVersion, root => root.RowVersion), cancellationToken);

    /// <summary>The root a modified child belonged to before this save, if it was moved.</summary>
    private static Guid? OriginalRootId(EntityInfo info, string rootId) =>
        info.OriginalValuesMap is not null
        && info.OriginalValuesMap.TryGetValue(rootId, out var value)
        && Guid.TryParse(value?.ToString(), out var id)
            ? id
            : null;
}
