using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TempHire.Model.Migrations.TempHire
{
    /// <summary>
    /// Full-text indexes on the free text, for Quinn's <c>search_free_text</c>: each staffing
    /// resource's <c>Summary</c> and each job's <c>Description</c>, in one catalog, in English.
    ///
    /// <para>
    /// EF Core's model has no full-text indexes, so this migration is SQL only and the model snapshot
    /// doesn't know about them: a new initial migration would leave them out.  The statements can't
    /// run in a transaction, so each runs on its own and skips what an earlier, interrupted run
    /// made.  An instance without Full-Text Search (LocalDB, SQL Server Express without Advanced
    /// Services, the default Linux container image) stops at the first one with a message that says
    /// so.
    /// </para>
    ///
    /// <para>
    /// <c>CHANGE_TRACKING AUTO</c>: SQL Server updates the indexes in the background after every
    /// change, so a saved summary can be found a moment later, not at once.  A later migration that
    /// changes either column, or the table's primary key, has to drop its index first.
    /// </para>
    /// </summary>
    public partial class FreeTextIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                IF CAST(SERVERPROPERTY('IsFullTextInstalled') AS int) = 0
                    THROW 50000, 'TempHire needs a SQL Server instance with Full-Text Search, such as SQL Server Developer Edition; LocalDB does not have it. See "Prerequisites" in the TempHire server README.', 1;
                """,
                suppressTransaction: true);

            migrationBuilder.Sql(
                """
                IF NOT EXISTS (SELECT * FROM sys.fulltext_catalogs WHERE name = 'TempHireFreeText')
                    CREATE FULLTEXT CATALOG [TempHireFreeText];
                """,
                suppressTransaction: true);

            migrationBuilder.Sql(
                """
                IF NOT EXISTS (SELECT * FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID('[StaffingResources]'))
                CREATE FULLTEXT INDEX ON [StaffingResources] ([Summary] LANGUAGE 1033)
                    KEY INDEX [PK_StaffingResources] ON [TempHireFreeText]
                    WITH CHANGE_TRACKING AUTO;
                """,
                suppressTransaction: true);

            migrationBuilder.Sql(
                """
                IF NOT EXISTS (SELECT * FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID('[WorkExperienceItems]'))
                CREATE FULLTEXT INDEX ON [WorkExperienceItems] ([Description] LANGUAGE 1033)
                    KEY INDEX [PK_WorkExperienceItems] ON [TempHireFreeText]
                    WITH CHANGE_TRACKING AUTO;
                """,
                suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FULLTEXT INDEX ON [WorkExperienceItems];", suppressTransaction: true);
            migrationBuilder.Sql("DROP FULLTEXT INDEX ON [StaffingResources];", suppressTransaction: true);
            migrationBuilder.Sql("DROP FULLTEXT CATALOG [TempHireFreeText];", suppressTransaction: true);
        }
    }
}
