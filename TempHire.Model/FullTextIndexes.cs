using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace TempHire.Model;

/// <summary>
/// The full-text indexes for Quinn's <c>staffing_resource_free_text_search</c> with SQL Server Full-Text Search: each
/// staffing resource's <c>Summary</c> and each job's <c>Description</c>, in one catalog, in English.
/// Created at startup when the server's <c>FreeTextSearch:UseFullTextSearch</c> setting is on
/// (<see cref="DatabaseSetup.Prepare"/>), after the migrations; without it, nothing here runs and the
/// tool searches by keyword.
///
/// <para>
/// Not a migration, because they depend on a setting: a migration runs once per database, so one
/// that skipped them with the setting off would never create them once it was turned on.  Here each
/// start creates what is missing, so turning the setting on later just works.  EF Core's model has
/// no full-text indexes, so this is SQL, and the statements can't run in a transaction.  An instance
/// without Full-Text Search (LocalDB, SQL Server Express before 2025 without Advanced Services, the
/// default Linux container image) stops the start with a message that says so.
/// </para>
///
/// <para>
/// <c>CHANGE_TRACKING AUTO</c>: SQL Server updates the indexes in the background after every change,
/// so a saved summary can be found a moment later, not at once.  A migration that changes either
/// column, or the table's primary key, has to drop its index first; the next start creates it again.
/// </para>
/// </summary>
public static class FullTextIndexes
{
    public static void EnsureCreated(DatabaseFacade database, ILogger logger)
    {
        var existing = database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS [Value] FROM sys.fulltext_indexes
                WHERE object_id IN (OBJECT_ID('[StaffingResources]'), OBJECT_ID('[WorkExperienceItems]'))
                """)
            .AsEnumerable().Single();
        if (existing == 2)
        {
            return;
        }

        var installed = database.SqlQueryRaw<int>("SELECT CAST(SERVERPROPERTY('IsFullTextInstalled') AS int) AS [Value]")
            .AsEnumerable().Single();
        if (installed != 1)
        {
            throw new InvalidOperationException(
                "FreeTextSearch:UseFullTextSearch is on, but this SQL Server instance has no Full-Text Search " +
                "(LocalDB never has it).  Turn the setting off, or use an instance with Full-Text Search, such as " +
                "SQL Server Developer Edition or SQL Server 2025 Express.  See \"Full-Text Search (optional)\" in " +
                "the TempHire server README.");
        }

        logger.LogInformation("Creating the full-text indexes for Quinn's free-text search.");

        database.ExecuteSqlRaw(
            """
            IF NOT EXISTS (SELECT * FROM sys.fulltext_catalogs WHERE name = 'TempHireFreeText')
                CREATE FULLTEXT CATALOG [TempHireFreeText];
            """);

        database.ExecuteSqlRaw(
            """
            IF NOT EXISTS (SELECT * FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID('[StaffingResources]'))
            CREATE FULLTEXT INDEX ON [StaffingResources] ([Summary] LANGUAGE 1033)
                KEY INDEX [PK_StaffingResources] ON [TempHireFreeText]
                WITH CHANGE_TRACKING AUTO;
            """);

        database.ExecuteSqlRaw(
            """
            IF NOT EXISTS (SELECT * FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID('[WorkExperienceItems]'))
            CREATE FULLTEXT INDEX ON [WorkExperienceItems] ([Description] LANGUAGE 1033)
                KEY INDEX [PK_WorkExperienceItems] ON [TempHireFreeText]
                WITH CHANGE_TRACKING AUTO;
            """);
    }
}
