using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TempHire.Model.Migrations.TempHire
{
    /// <summary>
    /// Date of birth, hire date and a job's From and To become dates without a time: <c>date</c>
    /// columns, <see cref="DateOnly"/> in the model, <c>DateOnly</c> in Breeze's metadata.  As
    /// <c>datetime2</c> they reached the client with no time zone, which Breeze reads as UTC, so a
    /// date stored at midnight showed as the day before anywhere west of Greenwich.
    ///
    /// <para>
    /// The seed and the migrations wrote midnight.  A date a client saved was its local midnight in
    /// UTC instead: 07:00 or 08:00 from the US west coast, 23:00 the day before from Berlin.
    /// Rounding to the nearest day gives the date that was picked for every time zone between
    /// UTC-11 and UTC+11; converting to <c>date</c> on its own would cut the time off and move dates
    /// saved east of Greenwich back a day.  Midnight values don't change.
    /// </para>
    /// </summary>
    public partial class DateOnlyDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE StaffingResources
                SET DateOfBirth = CAST(DATEADD(hour, 12, DateOfBirth) AS date)
                WHERE CAST(DateOfBirth AS time) <> '00:00';
                UPDATE StaffingResources
                SET HireDate = CAST(DATEADD(hour, 12, HireDate) AS date)
                WHERE CAST(HireDate AS time) <> '00:00';
                UPDATE WorkExperienceItems
                SET [From] = CAST(DATEADD(hour, 12, [From]) AS date)
                WHERE CAST([From] AS time) <> '00:00';
                UPDATE WorkExperienceItems
                SET [To] = CAST(DATEADD(hour, 12, [To]) AS date)
                WHERE CAST([To] AS time) <> '00:00';
                """);

            migrationBuilder.AlterColumn<DateOnly>(
                name: "To",
                table: "WorkExperienceItems",
                type: "date",
                nullable: true,
                oldClrType: typeof(DateTime),
                oldType: "datetime2",
                oldNullable: true);

            migrationBuilder.AlterColumn<DateOnly>(
                name: "From",
                table: "WorkExperienceItems",
                type: "date",
                nullable: false,
                oldClrType: typeof(DateTime),
                oldType: "datetime2");

            migrationBuilder.AlterColumn<DateOnly>(
                name: "HireDate",
                table: "StaffingResources",
                type: "date",
                nullable: true,
                oldClrType: typeof(DateTime),
                oldType: "datetime2",
                oldNullable: true);

            migrationBuilder.AlterColumn<DateOnly>(
                name: "DateOfBirth",
                table: "StaffingResources",
                type: "date",
                nullable: true,
                oldClrType: typeof(DateTime),
                oldType: "datetime2",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<DateTime>(
                name: "To",
                table: "WorkExperienceItems",
                type: "datetime2",
                nullable: true,
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);

            migrationBuilder.AlterColumn<DateTime>(
                name: "From",
                table: "WorkExperienceItems",
                type: "datetime2",
                nullable: false,
                oldClrType: typeof(DateOnly),
                oldType: "date");

            migrationBuilder.AlterColumn<DateTime>(
                name: "HireDate",
                table: "StaffingResources",
                type: "datetime2",
                nullable: true,
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);

            migrationBuilder.AlterColumn<DateTime>(
                name: "DateOfBirth",
                table: "StaffingResources",
                type: "datetime2",
                nullable: true,
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);
        }
    }
}
