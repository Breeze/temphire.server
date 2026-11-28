using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TempHire.Model.Migrations.TempHire
{
    /// <summary>
    /// A job's end date (<c>To</c>) becomes optional: empty while it is the person's current job.
    /// <c>From</c> stays required.
    ///
    /// <para>
    /// Also corrects a sample job that ended before it started, which the validation metadata now
    /// refuses: Janet Leverling's at Pharmabiz ran from 1998-03-02 to 1995-08-04, and her next, at
    /// Colaca, started 1995-08-04.  2005 was meant, as a new database is now seeded
    /// (<see cref="SampleData.SampleDataProvider"/>).  Only rows that still hold the seeded dates
    /// are changed.
    /// </para>
    /// </summary>
    public partial class WorkExperienceToOptional : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<DateTime>(
                name: "To",
                table: "WorkExperienceItems",
                type: "datetime2",
                nullable: true,
                oldClrType: typeof(DateTime),
                oldType: "datetime2");

            migrationBuilder.Sql("""
                UPDATE WorkExperienceItems SET [To] = '2005-08-04'
                WHERE Company = 'Pharmabiz' AND [From] = '1998-03-02' AND [To] = '1995-08-04';
                UPDATE WorkExperienceItems SET [From] = '2005-08-04'
                WHERE Company = 'Colaca' AND [From] = '1995-08-04' AND [To] = '2009-12-21';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<DateTime>(
                name: "To",
                table: "WorkExperienceItems",
                type: "datetime2",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified),
                oldClrType: typeof(DateTime),
                oldType: "datetime2",
                oldNullable: true);
        }
    }
}
