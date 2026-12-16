using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TempHire.Model;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// A TempHire database on a real SQL Server, for what SQLite can't do: Full-Text Search.  Created
/// with the migrations and <see cref="FullTextIndexes"/>, as the server does at startup with
/// Full-Text Search on, so the tests also check the full-text indexes; dropped afterwards.  One per test class (an <see cref="IClassFixture{TFixture}"/>); each test keeps to a
/// company of its own (<see cref="NewTenant"/>), so the tests don't see each other's rows.
///
/// <para>
/// The server is the one in <c>TEMPHIRE_TEST_SQLSERVER</c>, a connection string without a
/// database, or else the local default instance.  It needs Full-Text Search; without it, or without
/// the server, the tests are skipped (<see cref="SqlServerFactAttribute"/>).
/// </para>
/// </summary>
public sealed class SqlServerDatabase : IDisposable
{
    private readonly string _connectionString;

    public SqlServerDatabase()
    {
        if (SqlServerFactAttribute.SkipReason is not null)
        {
            return;
        }

        _connectionString = new SqlConnectionStringBuilder(SqlServerFactAttribute.ServerConnectionString)
        {
            InitialCatalog = $"TempHireTests_{Guid.NewGuid():N}"
        }.ConnectionString;

        using var db = NewContext(null);
        db.Database.Migrate();
        FullTextIndexes.EnsureCreated(db.Database, NullLogger.Instance);
    }

    public void Dispose()
    {
        if (_connectionString is null)
        {
            return;
        }

        using var db = NewContext(null);
        db.Database.EnsureDeleted();
    }

    /// <summary>A context on behalf of <paramref name="tenant"/>.</summary>
    public TempHireDbContext NewContext(Guid? tenant)
    {
        var db = new TempHireDbContext(new DbContextOptionsBuilder<TempHireDbContext>().UseSqlServer(_connectionString).Options);
        db.UseTenant(tenant);
        return db;
    }

    /// <summary>A new company, for one test's rows.</summary>
    public Guid NewTenant()
    {
        var id = Guid.NewGuid();
        using var db = NewContext(null);
        db.Tenants.Add(new Tenant { Id = id, Name = $"Company {id:N}", EmailDomain = $"{id:N}.test" });
        db.SaveChanges();
        return id;
    }

    /// <summary>
    /// Stores entities for <paramref name="tenant"/>, then waits until the full-text indexes have
    /// them: SQL Server adds changed rows to the indexes in the background.
    /// </summary>
    public async Task StoreAsync(Guid tenant, params object[] entities)
    {
        using (var db = NewContext(tenant))
        {
            db.AddRange(entities);
            await db.SaveChangesAsync();
        }
        await WaitForFullTextIndexesAsync();
    }

    private async Task WaitForFullTextIndexesAsync()
    {
        const string busy =
            """
            SELECT COUNT(*) FROM (VALUES ('StaffingResources'), ('WorkExperienceItems')) AS t(name)
            WHERE OBJECTPROPERTYEX(OBJECT_ID(t.name), 'TableFullTextPendingChanges') > 0
               OR OBJECTPROPERTYEX(OBJECT_ID(t.name), 'TableFullTextPopulateStatus') <> 0
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await using var command = new SqlCommand(busy, connection);
            if ((int)await command.ExecuteScalarAsync() == 0)
            {
                return;
            }
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The full-text indexes didn't catch up within 30 seconds.");
            }
            await Task.Delay(100);
        }
    }
}

/// <summary>
/// A test that needs <see cref="SqlServerDatabase"/>: skipped, with the reason, when there is no
/// SQL Server with Full-Text Search to run it on.
/// </summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public static readonly string ServerConnectionString =
        Environment.GetEnvironmentVariable("TEMPHIRE_TEST_SQLSERVER")
        ?? "Server=localhost;Trusted_Connection=True;TrustServerCertificate=True";

    private static readonly Lazy<string> Probe = new(() =>
    {
        try
        {
            using var connection = new SqlConnection(
                new SqlConnectionStringBuilder(ServerConnectionString) { ConnectTimeout = 5 }.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('IsFullTextInstalled') AS int)", connection);
            return (int)command.ExecuteScalar() == 1
                ? null
                : "The SQL Server in TEMPHIRE_TEST_SQLSERVER (or localhost) has no Full-Text Search.";
        }
        catch (SqlException e)
        {
            return $"No SQL Server to test Full-Text Search on (TEMPHIRE_TEST_SQLSERVER, or localhost): {e.Message}";
        }
    });

    /// <summary>Why the tests can't run, or null if they can.</summary>
    public static string SkipReason => Probe.Value;

    public SqlServerFactAttribute() => Skip = SkipReason;
}
