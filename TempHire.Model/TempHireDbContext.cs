using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace TempHire.Model;

/// <summary>
/// The business data store.  Replaces the DevForce <c>TempHireDbContext</c> / <c>TempHireEntities</c>
/// pair: DevForce needed a DbContext for the schema *and* an <c>EntityManager</c> subclass to expose
/// <c>EntityQuery&lt;T&gt;</c> properties.  With Breeze the EntityManager lives on the client, so only
/// the DbContext remains here.
/// <para>
/// Breeze reads its metadata straight off this model (see
/// <c>TempHirePersistenceManager.Metadata()</c>), which is why the fluent configuration below matters:
/// whatever you declare here is what the client app will validate against.
/// </para>
/// </summary>
public class TempHireDbContext(
    DbContextOptions<TempHireDbContext> options,
    ICurrentTenant currentTenant = null)
    : DbContext(options)
{
    private readonly ICurrentTenant _currentTenant = currentTenant;
    private Guid? _tenantOverride;

    /// <summary>
    /// The tenant whose rows this context sees and writes: the signed-in user's, from their access
    /// token, unless code that runs without a user (seeding, the metadata export) has chosen one
    /// with <see cref="UseTenant"/>.  Null means no tenant, and then every tenant-owned query is
    /// empty and every tenant-owned write is refused.
    /// </summary>
    public Guid? CurrentTenantId => _tenantOverride ?? _currentTenant?.TenantId;

    /// <summary>Makes this context work on behalf of <paramref name="tenantId"/>.  Not for request code.</summary>
    public void UseTenant(Guid? tenantId) => _tenantOverride = tenantId;

    public DbSet<Tenant> Tenants { get; set; }
    public DbSet<StaffingResource> StaffingResources { get; set; }
    public DbSet<Address> Addresses { get; set; }
    public DbSet<AddressType> AddressTypes { get; set; }
    public DbSet<PhoneNumber> PhoneNumbers { get; set; }
    public DbSet<PhoneNumberType> PhoneNumberTypes { get; set; }
    public DbSet<Rate> Rates { get; set; }
    public DbSet<RateType> RateTypes { get; set; }
    public DbSet<Skill> Skills { get; set; }
    public DbSet<State> States { get; set; }
    public DbSet<WorkExperienceItem> WorkExperienceItems { get; set; }

    private const string SkillKey = "DescriptionKey";

    /// <summary>
    /// The rows the unique indexes cover: all but those a save has set aside, with a negative
    /// version, while it writes the others (<see cref="SetAsideRowsTradingValuesAsync"/>).
    /// </summary>
    private const string NotSetAside = "[RowVersion] >= 0";

    /// <summary>
    /// The unique indexes and check constraints mirror rules of the validation metadata
    /// (TempHire.Server/Validation/validation.metadata.json), named next to each.  The rules are
    /// what users see; the constraints are the last resort, above all for two saves at the same
    /// moment, neither of which sees the other's changes when it is validated.  A constraint must
    /// never be stricter than its rule, or a valid save would fail.
    /// </summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<StaffingResource>(b =>
        {
            b.ToTable("StaffingResources", t =>
            {
                // DATE_OF_BIRTH_REQUIRED_WITH_HIRE_DATE and ADULT_WHEN_HIRED
                t.HasCheckConstraint("CK_StaffingResources_DateOfBirth", "[HireDate] IS NULL OR [DateOfBirth] IS NOT NULL");
                t.HasCheckConstraint("CK_StaffingResources_HireDate", Database.IsSqlServer()
                    ? "DATEADD(year, 18, [DateOfBirth]) <= [HireDate]"
                    : "date([DateOfBirth], '+18 years') <= [HireDate]");
            });
            b.HasMany(e => e.Addresses)
                .WithOne(e => e.StaffingResource)
                .HasForeignKey(e => e.StaffingResourceId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasMany(e => e.PhoneNumbers)
                .WithOne(e => e.StaffingResource)
                .HasForeignKey(e => e.StaffingResourceId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasMany(e => e.Rates)
                .WithOne(e => e.StaffingResource)
                .HasForeignKey(e => e.StaffingResourceId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasMany(e => e.Skills)
                .WithOne(e => e.StaffingResource)
                .HasForeignKey(e => e.StaffingResourceId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasMany(e => e.WorkExperience)
                .WithOne(e => e.StaffingResource)
                .HasForeignKey(e => e.StaffingResourceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Address>(b =>
        {
            b.ToTable("Addresses");
            // Lookups are never deleted, so Restrict rather than Cascade.
            b.HasOne(e => e.AddressType)
                .WithMany()
                .HasForeignKey(e => e.AddressTypeId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne(e => e.State)
                .WithMany()
                .HasForeignKey(e => e.StateId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(e => e.StaffingResourceId);
            b.HasIndex(e => new { e.StaffingResourceId, e.AddressTypeId }).IsUnique().HasFilter(NotSetAside); // ADDRESS_TYPES_DIFFERENT
        });

        modelBuilder.Entity<PhoneNumber>(b =>
        {
            b.ToTable("PhoneNumbers");
            b.HasOne(e => e.PhoneNumberType)
                .WithMany()
                .HasForeignKey(e => e.PhoneNumberTypeId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(e => e.StaffingResourceId);
            b.HasIndex(e => new { e.StaffingResourceId, e.PhoneNumberTypeId }).IsUnique().HasFilter(NotSetAside); // PHONE_NUMBER_TYPES_DIFFERENT
        });

        modelBuilder.Entity<Rate>(b =>
        {
            b.ToTable("Rates", t => t.HasCheckConstraint("CK_Rates_Amount", "[Amount] >= 0")); // RATE_NOT_NEGATIVE
            b.HasOne(e => e.RateType)
                .WithMany()
                .HasForeignKey(e => e.RateTypeId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(e => e.StaffingResourceId);
            b.HasIndex(e => new { e.StaffingResourceId, e.RateTypeId }).IsUnique().HasFilter(NotSetAside); // RATE_TYPES_DIFFERENT
        });

        modelBuilder.Entity<Skill>(b =>
        {
            b.ToTable("Skills");
            b.HasIndex(e => e.StaffingResourceId);

            // SKILLS_DIFFERENT: the description as the rule compares it, without regard to case or
            // surrounding spaces.  The database computes it; the entity and the client don't have
            // it.  The binary collation keeps the index from being stricter than the rule: the
            // default one also takes "m2" and "m²" for the same.
            b.Property<string>(SkillKey).HasMaxLength(200).HasComputedColumnSql(Database.IsSqlServer()
                ? "LOWER(LTRIM(RTRIM([Description])) COLLATE Latin1_General_100_BIN2)"
                : "LOWER(TRIM([Description]))", stored: true);
            b.HasIndex(nameof(Skill.StaffingResourceId), SkillKey).IsUnique().HasFilter(NotSetAside);
        });

        modelBuilder.Entity<WorkExperienceItem>(b =>
        {
            // WORK_EXPERIENCE_ENDS_AFTER_START
            b.ToTable("WorkExperienceItems", t => t.HasCheckConstraint("CK_WorkExperienceItems_To", "[To] > [From]"));
            b.HasIndex(e => e.StaffingResourceId);
        });

        // The lookups: no two entries users or code couldn't tell apart.  No rule mirrors these;
        // the client can't save lookups.
        modelBuilder.Entity<AddressType>(b =>
        {
            b.ToTable("AddressTypes");
            b.HasIndex(e => e.Name).IsUnique();
            b.HasIndex(e => e.DisplayName).IsUnique();
        });
        modelBuilder.Entity<PhoneNumberType>(b =>
        {
            b.ToTable("PhoneNumberTypes");
            b.HasIndex(e => e.Name).IsUnique();
        });
        modelBuilder.Entity<RateType>(b =>
        {
            b.ToTable("RateTypes");
            b.HasIndex(e => e.Name).IsUnique();
            b.HasIndex(e => e.DisplayName).IsUnique();
        });
        modelBuilder.Entity<State>(b =>
        {
            b.ToTable("States");
            b.HasIndex(e => e.ShortName).IsUnique();
            b.HasIndex(e => e.Name).IsUnique();
        });

        modelBuilder.Entity<Tenant>(b =>
        {
            b.ToTable("Tenants");
            b.HasIndex(e => e.EmailDomain).IsUnique();
        });

        // Multi-tenancy: every tenant-owned entity gets a foreign key to its tenant and a global
        // query filter on the current tenant.  Found by interface rather than listed, so a new
        // tenant-owned entity cannot be forgotten.
        foreach (var entityType in modelBuilder.Model.GetEntityTypes()
                     .Where(t => typeof(ITenantOwned).IsAssignableFrom(t.ClrType))
                     .ToList())
        {
            ConfigureTenantOwnedMethod.MakeGenericMethod(entityType.ClrType).Invoke(this, [modelBuilder]);
        }
    }

    private static readonly MethodInfo ConfigureTenantOwnedMethod =
        typeof(TempHireDbContext).GetMethod(nameof(ConfigureTenantOwned), BindingFlags.NonPublic | BindingFlags.Instance);

    private void ConfigureTenantOwned<T>(ModelBuilder modelBuilder) where T : class, ITenantOwned
    {
        modelBuilder.Entity<T>(b =>
        {
            b.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);

            // EF Core evaluates CurrentTenantId per context instance, i.e. per request, so this one
            // filter limits every LINQ query against T - Breeze's, the search, the MCP tools - to
            // the caller's tenant.  Only IgnoreQueryFilters() gets past it, and only the seeding
            // and the ownership check below use that.
            b.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });
    }

    // ------------------------------------------------------------------------------------------
    // Writes
    // ------------------------------------------------------------------------------------------

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnforceTenant();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnforceTenant();

        var trading = RowsTradingValues();
        if (trading.Count == 0)
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        // Setting rows aside and writing them is one transaction: the caller's, if there is one.
        await using var transaction = Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(cancellationToken)
            : null;
        await SetAsideRowsTradingValuesAsync(trading, cancellationToken);
        var count = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return count;
    }

    /// <summary>
    /// The modified rows that may trade values of a unique index with each other: several rows of
    /// one type whose indexed values change, such as a Home and a Work address that swap types.
    /// </summary>
    private List<EntityEntry<AuditEntityBase>> RowsTradingValues()
    {
        return [.. ChangeTracker.Entries<AuditEntityBase>()
            .Where(e => e.State == EntityState.Modified && IndexedValuesChange(e))
            .GroupBy(e => e.Metadata)
            .Where(g => g.Count() > 1)
            .SelectMany(g => g)];

        static bool IndexedValuesChange(EntityEntry entry)
        {
            return entry.Entity switch
            {
                Address => Changes(nameof(Address.StaffingResourceId), nameof(Address.AddressTypeId)),
                PhoneNumber => Changes(nameof(PhoneNumber.StaffingResourceId), nameof(PhoneNumber.PhoneNumberTypeId)),
                Rate => Changes(nameof(Rate.StaffingResourceId), nameof(Rate.RateTypeId)),
                Skill => Changes(nameof(Skill.StaffingResourceId), nameof(Skill.Description)),
                _ => false,
            };

            bool Changes(params string[] names) =>
                names.Select(entry.Property).Any(p => !Equals(p.OriginalValue, p.CurrentValue));
        }
    }

    /// <summary>
    /// Takes the rows out of the unique indexes until they are written.  SQL Server checks an index
    /// after each UPDATE, not at the end of the transaction, so of two rows that swap types the
    /// first one written would be refused for the value the second still has.  A negative version
    /// takes a row out (the indexes' filter), and the UPDATE that follows gives it its new one.
    /// <para>
    /// The concurrency check still holds: a row is only set aside while it has the version the
    /// client loaded, and the UPDATE that follows looks for the version it was set aside with.
    /// </para>
    /// </summary>
    private async Task SetAsideRowsTradingValuesAsync(List<EntityEntry<AuditEntityBase>> rows, CancellationToken cancellationToken)
    {
        foreach (var row in rows)
        {
            await (Task)SetAsideMethod.MakeGenericMethod(row.Metadata.ClrType).Invoke(this, [row, cancellationToken]);
        }
    }

    private static readonly MethodInfo SetAsideMethod =
        typeof(TempHireDbContext).GetMethod(nameof(SetAsideAsync), BindingFlags.NonPublic | BindingFlags.Instance);

    private async Task SetAsideAsync<T>(EntityEntry<AuditEntityBase> row, CancellationToken cancellationToken) where T : AuditEntityBase
    {
        var id = (Guid)row.Property("Id").CurrentValue;
        var version = row.Property(e => e.RowVersion);
        var loaded = version.OriginalValue;
        var setAside = -1 - loaded;

        await Set<T>()
            .Where(e => EF.Property<Guid>(e, "Id") == id && e.RowVersion == loaded)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.RowVersion, setAside), cancellationToken);
        version.OriginalValue = setAside;
    }

    /// <summary>
    /// The write side of multi-tenancy.  A query filter cannot stop a write: Breeze attaches the
    /// client's entities and saves them by key, so a client that knew another tenant's key could
    /// otherwise update or delete that tenant's row.  So for every tenant-owned entity being saved:
    /// <list type="bullet">
    ///   <item>an insert gets the current tenant;</item>
    ///   <item>an update or delete must target a row that the current tenant owns in the database,
    ///         and can never change the row's tenant.  One aimed at another tenant's row is refused
    ///         (403).  One aimed at a row that no longer exists is a concurrency conflict (409):
    ///         another user deleted it.</item>
    /// </list>
    /// The client's copy carries no tenant at all (<c>TenantId</c> is never sent), so the
    /// database is the only thing consulted.
    /// </summary>
    private void EnforceTenant()
    {
        var pending = ChangeTracker.Entries<ITenantOwned>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();
        if (pending.Count == 0)
        {
            return;
        }

        var tenantId = CurrentTenantId
            ?? throw new TenantAccessException("There is no tenant to save data for.");

        foreach (var entry in pending.Where(e => e.State == EntityState.Added))
        {
            entry.Entity.TenantId = tenantId;
        }

        foreach (var group in pending.Where(e => e.State != EntityState.Added).GroupBy(e => e.Metadata.ClrType))
        {
            var ids = group.Select(e => (Guid)e.Property("Id").CurrentValue).ToList();
            var tenants = (Dictionary<Guid, Guid>)TenantsOfMethod.MakeGenericMethod(group.Key).Invoke(this, [ids]);

            foreach (var entry in group)
            {
                // A row that no longer exists, in any tenant, was deleted by someone else after the
                // client read it.  It is left to EF Core, whose UPDATE or DELETE then matches no row:
                // a concurrency conflict, which the client reports as one.
                if (tenants.TryGetValue((Guid)entry.Property("Id").CurrentValue, out var owner) && owner != tenantId)
                {
                    throw new TenantAccessException($"The {group.Key.Name} being saved was not found.");
                }

                entry.Entity.TenantId = tenantId;
                entry.Property(nameof(ITenantOwned.TenantId)).IsModified = false;
            }
        }
    }

    private static readonly MethodInfo TenantsOfMethod =
        typeof(TempHireDbContext).GetMethod(nameof(TenantsOf), BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>The tenant of each row, of those with the given ids that exist in any tenant.</summary>
    private Dictionary<Guid, Guid> TenantsOf<T>(List<Guid> ids) where T : class, ITenantOwned
    {
        return Set<T>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(e => ids.Contains(EF.Property<Guid>(e, "Id")))
            .Select(e => new { Id = EF.Property<Guid>(e, "Id"), e.TenantId })
            .ToDictionary(e => e.Id, e => e.TenantId);
    }
}

/// <summary>The current user's tenant, from their access token.  Null when there is none.</summary>
public interface ICurrentTenant
{
    Guid? TenantId { get; }
}

/// <summary>Thrown for a write outside the current tenant.  The server answers it with 403.</summary>
public class TenantAccessException(string message) : UnauthorizedAccessException(message)
{
}
