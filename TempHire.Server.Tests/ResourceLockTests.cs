using System.Data.Common;
using Breeze.Persistence;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TempHire.Model;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// A save locks the staffing resources it concerns before it reads anything to validate, so that two
/// saves of one resource are validated and written one after the other.
/// <para>
/// These check that the lock is taken, on the right resources and in time.  That it makes another
/// save wait is up to SQL Server: the tests' SQLite database has one connection.
/// </para>
/// </summary>
public sealed class ResourceLockTests : IDisposable
{
    private readonly SaveFixture _db = new();
    private readonly CommandLog _log = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task ASaveLocksTheResourceBeforeItReadsWhatItValidates()
    {
        var (resource, home, _) = _db.StoreValidResource();
        _db.Store(SaveFixture.Address(resource.Id, SaveFixture.WorkAddressTypeId));

        await _db.SaveAsync(new SaveBundle().Delete(home).Build(), _log);

        Assert.Equal([resource.Id], _log.Locked);
        Assert.True(_log.LockedBeforeReading);
    }

    [Fact]
    public async Task ASaveOfTheResourceItselfLocksItToo()
    {
        var (resource, _, _) = _db.StoreValidResource();
        var oldName = resource.FirstName;
        resource.FirstName = "Nora";

        await _db.SaveAsync(new SaveBundle().Modify(resource, new { FirstName = oldName }).Build(), _log);

        Assert.Equal([resource.Id], _log.Locked);
        // The lock leaves the version alone, or the save would conflict with itself.
        Assert.Equal(("Nora", 2), (_db.Load<StaffingResource>(resource.Id).FirstName, _db.Load<StaffingResource>(resource.Id).RowVersion));
    }

    /// <summary>Always in the same order, so two saves can't each hold the resource the other waits for.</summary>
    [Fact]
    public async Task MovingAChildLocksBothResourcesInOrder()
    {
        var (one, _, _) = _db.StoreValidResource();
        var (other, _, _) = _db.StoreValidResource();
        Guid[] inOrder = [.. new[] { one.Id, other.Id }.Order()];

        foreach (var (from, to) in new[] { (one, other), (other, one) })
        {
            var skill = SaveFixture.Skill(from.Id, "SQL " + from.Id);
            _db.Store(skill);
            skill.StaffingResourceId = to.Id;
            _log.Locked.Clear();

            await _db.SaveAsync(new SaveBundle().Modify(skill, new { StaffingResourceId = from.Id }).Build(), _log);

            Assert.Equal(inOrder, _log.Locked);
        }
    }

    [Fact]
    public async Task ANewResourceNeedsNoLock()
    {
        var resource = SaveFixture.Resource();

        await _db.SaveAsync(new SaveBundle()
            .Add(resource).Add(SaveFixture.Address(resource.Id)).Add(SaveFixture.Phone(resource.Id)).Build(), _log);

        Assert.Empty(_log.Locked);
    }

    /// <summary>Records the locks a save takes, and whether it read any children before the first.</summary>
    private sealed class CommandLog : DbCommandInterceptor
    {
        private bool _read;

        public List<Guid> Locked { get; } = [];
        public bool LockedBeforeReading { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE \"StaffingResources\""))
            {
                Assert.NotNull(command.Transaction); // or the lock would be gone at once
                LockedBeforeReading |= !_read;
                Locked.Add(command.Parameters.Cast<DbParameter>()
                    .Select(p => Guid.TryParse(p.Value?.ToString(), out var id) ? id : Guid.Empty)
                    .Single(id => id != Guid.Empty && id != SaveFixture.Tenant));
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _read |= command.CommandText.StartsWith("SELECT");
            return ValueTask.FromResult(result);
        }
    }
}
