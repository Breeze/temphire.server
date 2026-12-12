using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace TempHire.Model;

/// <summary>
/// Lets rows trade the values of a unique index in one save.
/// <para>
/// Example: a resource has address A (Home) and address B (Work), and a save swaps their types.
/// The result is valid, but EF Core writes one row at a time, and SQL Server checks a unique index
/// after each statement, not when the transaction commits:
/// </para>
/// <code>
/// UPDATE A: Home -> Work    -- refused: B is still Work
/// UPDATE B: Work -> Home    -- never runs
/// </code>
/// <para>
/// So the save first sets both rows aside, by giving them a negative <c>RowVersion</c>.  The unique
/// indexes cover only rows whose version isn't negative (<see cref="IndexFilter"/>), so neither row
/// is in the index any more:
/// </para>
/// <code>
/// UPDATE A: RowVersion 1 -> -2
/// UPDATE B: RowVersion 1 -> -2
/// UPDATE A: Home -> Work, RowVersion -2 -> 2    -- back in the index, as the only Work address
/// UPDATE B: Work -> Home, RowVersion -2 -> 2    -- back in the index, as the only Home address
/// </code>
/// <para>
/// All of it is one transaction, Breeze's, so no one else sees a row that is set aside, and a save that fails
/// leaves none behind.  Real duplicates are still refused, when the second row is back in the index.
/// </para>
/// <para>
/// The clients can cause this with skills, whose descriptions are edited in place.  They don't let a
/// user change the type of an address, phone number or rate, but another caller of the API can.
/// </para>
/// </summary>
internal static class UniqueValueSwaps
{
    /// <summary>The filter of every unique index whose values rows can trade: all rows but those set aside.</summary>
    public const string IndexFilter = "[RowVersion] >= 0";

    /// <summary>
    /// Sets aside the rows that may trade values in the save that follows.  Most saves have none, and
    /// then this does nothing.
    /// </summary>
    /// <exception cref="InvalidOperationException">There are such rows, but no transaction.</exception>
    public static async Task SetAsideAsync(DbContext context, CancellationToken cancellationToken)
    {
        // Step 1: find the rows that may trade values.
        var rows = FindRows(context.ChangeTracker);
        if (rows.Count == 0)
        {
            return;
        }

        // Step 2: make sure there is a transaction.  Breeze starts one around every save
        // (TempHirePersistenceManager.SaveChangesAsync) and rolls it back if the save fails, so the
        // rows go back to how they were.  Without one, a save that fails would leave them set aside
        // for good: no longer in the index, and with a version no client has loaded.
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Rows that may trade the values of a unique index must be saved in a transaction: start one before SaveChangesAsync.");
        }

        // Step 3: set the rows aside, all of them before any is saved.  These UPDATEs run right away
        // and change only RowVersion, to a negative number, which takes the rows out of the index.
        foreach (var row in rows)
        {
            await SetAsideAsync(context, row, cancellationToken);
        }

        // Step 4 is the caller's: the normal save.  EF Core's UPDATE of each row writes the new values
        // and the new, positive RowVersion together, so the row returns to the index with its new
        // value, which no row in the index has any more.
        //
        // Step 5 is Breeze's: it commits the transaction, which makes the changes permanent, and
        // visible to others.
    }

    /// <summary>
    /// The rows that may trade values: two or more modified rows of one type whose indexed values
    /// change.  Whether they really trade them doesn't matter: setting a row aside does no harm.
    /// </summary>
    private static List<EntityEntry<AuditEntityBase>> FindRows(ChangeTracker changeTracker) =>
        [.. changeTracker.Entries<AuditEntityBase>()
            .Where(row => row.State == EntityState.Modified && IndexedValuesChange(row))
            .GroupBy(row => row.Metadata)
            .Where(rowsOfOneType => rowsOfOneType.Count() > 1)
            .SelectMany(rowsOfOneType => rowsOfOneType)];

    /// <summary>Whether the save changes a value of the row's unique index (see <c>TempHireDbContext.OnModelCreating</c>).</summary>
    private static bool IndexedValuesChange(EntityEntry<AuditEntityBase> row)
    {
        return row.Entity switch
        {
            Address => Changes(nameof(Address.StaffingResourceId), nameof(Address.AddressTypeId)),
            PhoneNumber => Changes(nameof(PhoneNumber.StaffingResourceId), nameof(PhoneNumber.PhoneNumberTypeId)),
            Rate => Changes(nameof(Rate.StaffingResourceId), nameof(Rate.RateTypeId)),
            Skill => Changes(nameof(Skill.StaffingResourceId), nameof(Skill.Description)),
            _ => false,
        };

        // Compares the values: Breeze marks every property of a modified entity as modified.
        bool Changes(params string[] names) =>
            names.Select(name => row.Property(name)).Any(p => !Equals(p.OriginalValue, p.CurrentValue));
    }

    private static Task SetAsideAsync(DbContext context, EntityEntry<AuditEntityBase> row, CancellationToken cancellationToken) =>
        row.Entity switch
        {
            Address => SetAsideAsync<Address>(context, row, cancellationToken),
            PhoneNumber => SetAsideAsync<PhoneNumber>(context, row, cancellationToken),
            Rate => SetAsideAsync<Rate>(context, row, cancellationToken),
            Skill => SetAsideAsync<Skill>(context, row, cancellationToken),
            _ => throw new InvalidOperationException($"{row.Metadata.ClrType.Name} has no unique index whose values rows can trade."),
        };

    /// <summary>
    /// Gives the stored row a negative version.  The save that follows gives it its new one.
    /// <para>
    /// <c>RowVersion</c> is also the concurrency check: EF Core's UPDATE has a WHERE clause with the
    /// version's <i>original</i> value, and finding no row means another user changed it.  That still
    /// works.  For a row the client loaded with version 1:
    /// </para>
    /// <code>
    /// here:      UPDATE ... SET RowVersion = -2                    WHERE Id = ... AND RowVersion = 1
    /// the save:  UPDATE ... SET AddressTypeId = ..., RowVersion = 2 WHERE Id = ... AND RowVersion = -2
    /// </code>
    /// <para>
    /// If another user saved the row meanwhile, its version is no longer 1: the first UPDATE changes
    /// nothing, so the second finds no row with version -2, and the save fails with a concurrency
    /// conflict as usual.
    /// </para>
    /// </summary>
    private static async Task SetAsideAsync<T>(DbContext context, EntityEntry<AuditEntityBase> row, CancellationToken cancellationToken)
        where T : AuditEntityBase
    {
        var id = (Guid)row.Property("Id").CurrentValue;
        var version = row.Property(e => e.RowVersion);
        var loaded = version.OriginalValue;
        var setAside = -1 - loaded; // 1 becomes -2; not just -loaded, as version 0 would stay 0

        await context.Set<T>()
            .Where(e => EF.Property<Guid>(e, "Id") == id && e.RowVersion == loaded)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.RowVersion, setAside), cancellationToken);

        // Tell EF Core the version the row now has, for the WHERE clause of its UPDATE.  The current
        // value, the new version it will write, stays as it is.
        version.OriginalValue = setAside;
    }
}
