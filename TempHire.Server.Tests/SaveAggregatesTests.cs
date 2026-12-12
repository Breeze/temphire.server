using Breeze.Persistence;
using Breeze.Persistence.EFCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using TempHire.Model;
using TempHire.Server.Persistence;
using Xunit;

using EntityState = Breeze.Persistence.EntityState;

namespace TempHire.Server.Tests;

/// <summary>
/// Finding the aggregates a save concerns, locking them and loading them work for any aggregate, not
/// only a staffing resource.  Shown with a model of its own: customers with contacts, and visits,
/// which refer to a customer but are not part of it.
/// </summary>
public sealed class SaveAggregatesTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly CrmContext _db;
    private readonly EFPersistenceManager<CrmContext> _manager;
    private readonly Customer _customer = new() { Id = Guid.NewGuid() };
    private readonly Customer _other = new() { Id = Guid.NewGuid() };
    private readonly Contact _contact;
    private readonly Contact _othersContact;

    public SaveAggregatesTests()
    {
        _connection.Open();
        _db = new CrmContext(new DbContextOptionsBuilder<CrmContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _manager = new EFPersistenceManager<CrmContext>(_db);

        _contact = new() { Id = Guid.NewGuid(), CustomerId = _customer.Id };
        _othersContact = new() { Id = Guid.NewGuid(), CustomerId = _other.Id };
        _db.AddRange(_customer, _other, _contact, _othersContact);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public void AChildConcernsItsRootAndAnythingElseIsItsOwn()
    {
        var visit = new Visit { Id = Guid.NewGuid(), CustomerId = _other.Id };

        var aggregates = Of((_contact, EntityState.Modified), (visit, EntityState.Added));

        // The visit doesn't concern the customer it refers to.
        Assert.Equal(
            [new(typeof(Customer), _customer.Id, null), new(typeof(Visit), visit.Id, EntityState.Added)],
            aggregates.Roots);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void ARootInTheSaveKeepsItsStateWhateverTheOrder(bool rootFirst)
    {
        (object, EntityState)[] changes = [(_customer, EntityState.Deleted), (_contact, EntityState.Deleted)];

        var aggregates = Of(rootFirst ? changes : [.. changes.Reverse()]);

        Assert.Equal([new(typeof(Customer), _customer.Id, EntityState.Deleted)], aggregates.Roots);
    }

    [Fact]
    public async Task LockingChangesNothing()
    {
        using (var transaction = _db.Database.BeginTransaction())
        {
            await Of((_contact, EntityState.Modified)).LockAsync(_db, default);
            transaction.Commit();
        }

        Assert.Equal(0, _db.Customers.AsNoTracking().Single(c => c.Id == _customer.Id).RowVersion);
    }

    /// <summary>Without one, each lock would be gone as soon as it was taken.</summary>
    [Fact]
    public async Task LockingWithoutATransactionIsRefused()
    {
        var aggregates = Of((_contact, EntityState.Modified));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => aggregates.LockAsync(_db, default));

        Assert.Contains("must run in a transaction", error.Message);
    }

    [Fact]
    public async Task TheRulesSeeTheWholeAggregateAndNoOther()
    {
        var kept = new Contact { Id = Guid.NewGuid(), CustomerId = _customer.Id };
        _db.Add(kept);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        var saveMap = SaveMap((_contact, EntityState.Deleted));

        var store = await SaveValidationStore.CreateAsync(_db, saveMap, SaveAggregates.Of(saveMap, _db.Model), default);

        // The customer is validated though it isn't in the save, and has the one contact left.
        Assert.Equal(_customer.Id, Assert.IsType<Customer>(Assert.Single(store.Entities)).Id);
        Assert.Equal(_customer.Id, Assert.IsType<Customer>(Assert.Single(store.GetEntities(nameof(Customer)))).Id);
        Assert.Equal(kept.Id, Assert.IsType<Contact>(Assert.Single(store.GetEntities(nameof(Contact)))).Id);
    }

    /// <summary>
    /// A child that doesn't implement <see cref="IHasRoot{TRoot}"/> would count as an aggregate of its
    /// own: its changes would neither lock nor validate the root.  A child is what is deleted with
    /// its parent.
    /// </summary>
    [Fact]
    public void EveryChildInTheModelNamesItsRoot()
    {
        using var fixture = new SaveFixture();
        using var db = fixture.NewContext();

        Assert.Empty(ChildrenWithoutRoot(db.Model));
        Assert.All(
            db.Model.GetEntityTypes().Where(t => SaveAggregates.RootTypeOf(t.ClrType) is not null),
            child => Assert.Equal("StaffingResourceId", SaveAggregates.RootIdProperty(child)));

        // The check itself finds one.
        Assert.Equal([nameof(Note)], ChildrenWithoutRoot(_db.Model));
    }

    private static List<string> ChildrenWithoutRoot(IModel model) =>
        [.. model.GetEntityTypes()
            .Where(type => type.GetForeignKeys().Any(key =>
                key.DeleteBehavior == DeleteBehavior.Cascade && typeof(AuditEntityBase).IsAssignableFrom(key.PrincipalEntityType.ClrType)))
            .Where(type => SaveAggregates.RootTypeOf(type.ClrType) is null)
            .Select(type => type.ClrType.Name)];

    private SaveAggregates Of(params (object, EntityState)[] changes) => SaveAggregates.Of(SaveMap(changes), _db.Model);

    private Dictionary<Type, List<EntityInfo>> SaveMap(params (object Entity, EntityState State)[] changes) =>
        changes.GroupBy(c => c.Entity.GetType())
            .ToDictionary(g => g.Key, g => g.Select(c => _manager.CreateEntityInfo(c.Entity, c.State)).ToList());

    private sealed class Customer : AuditEntityBase
    {
        public Guid Id { get; set; }
    }

    private sealed class Contact : AuditEntityBase, IHasRoot<Customer>
    {
        public Guid Id { get; set; }
        public Guid CustomerId { get; set; }
        Customer IHasRoot<Customer>.Root => null;
    }

    private sealed class Visit : AuditEntityBase
    {
        public Guid Id { get; set; }
        public Guid CustomerId { get; set; }
    }

    /// <summary>A child of a customer that doesn't say so.</summary>
    private sealed class Note : AuditEntityBase
    {
        public Guid Id { get; set; }
        public Guid CustomerId { get; set; }
    }

    private sealed class CrmContext(DbContextOptions<CrmContext> options) : DbContext(options)
    {
        public DbSet<Customer> Customers => Set<Customer>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Contact>().HasOne<Customer>().WithMany().HasForeignKey(c => c.CustomerId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<Visit>().HasOne<Customer>().WithMany().HasForeignKey(v => v.CustomerId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<Note>().HasOne<Customer>().WithMany().HasForeignKey(n => n.CustomerId).OnDelete(DeleteBehavior.Cascade);
        }
    }
}
