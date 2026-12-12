using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TempHire.Model.Migrations.TempHire
{
    /// <summary>
    /// Unique indexes and check constraints that mirror validation rules, the last resort when two
    /// saves run at the same moment, and unique names for the lookups: see
    /// <c>TempHireDbContext.OnModelCreating</c>.  Fails if the database has rows that break them,
    /// such as a resource with two Home addresses: correct those first.  Deciding which of two to
    /// keep isn't the migration's business.
    /// </summary>
    public partial class RuleConstraints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_States_ShortName",
                table: "States");

            migrationBuilder.AddColumn<string>(
                name: "DescriptionKey",
                table: "Skills",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true,
                computedColumnSql: "LOWER(LTRIM(RTRIM([Description])) COLLATE Latin1_General_100_BIN2)",
                stored: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_WorkExperienceItems_To",
                table: "WorkExperienceItems",
                sql: "[To] > [From]");

            migrationBuilder.CreateIndex(
                name: "IX_States_Name",
                table: "States",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_States_ShortName",
                table: "States",
                column: "ShortName",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_StaffingResources_DateOfBirth",
                table: "StaffingResources",
                sql: "[HireDate] IS NULL OR [DateOfBirth] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_StaffingResources_HireDate",
                table: "StaffingResources",
                sql: "DATEADD(year, 18, [DateOfBirth]) <= [HireDate]");

            migrationBuilder.CreateIndex(
                name: "IX_Skills_StaffingResourceId_DescriptionKey",
                table: "Skills",
                columns: new[] { "StaffingResourceId", "DescriptionKey" },
                unique: true,
                filter: "[RowVersion] >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_RateTypes_DisplayName",
                table: "RateTypes",
                column: "DisplayName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RateTypes_Name",
                table: "RateTypes",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Rates_StaffingResourceId_RateTypeId",
                table: "Rates",
                columns: new[] { "StaffingResourceId", "RateTypeId" },
                unique: true,
                filter: "[RowVersion] >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Rates_Amount",
                table: "Rates",
                sql: "[Amount] >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_PhoneNumberTypes_Name",
                table: "PhoneNumberTypes",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PhoneNumbers_StaffingResourceId_PhoneNumberTypeId",
                table: "PhoneNumbers",
                columns: new[] { "StaffingResourceId", "PhoneNumberTypeId" },
                unique: true,
                filter: "[RowVersion] >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_AddressTypes_DisplayName",
                table: "AddressTypes",
                column: "DisplayName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AddressTypes_Name",
                table: "AddressTypes",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Addresses_StaffingResourceId_AddressTypeId",
                table: "Addresses",
                columns: new[] { "StaffingResourceId", "AddressTypeId" },
                unique: true,
                filter: "[RowVersion] >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_WorkExperienceItems_To",
                table: "WorkExperienceItems");

            migrationBuilder.DropIndex(
                name: "IX_States_Name",
                table: "States");

            migrationBuilder.DropIndex(
                name: "IX_States_ShortName",
                table: "States");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StaffingResources_DateOfBirth",
                table: "StaffingResources");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StaffingResources_HireDate",
                table: "StaffingResources");

            migrationBuilder.DropIndex(
                name: "IX_Skills_StaffingResourceId_DescriptionKey",
                table: "Skills");

            migrationBuilder.DropIndex(
                name: "IX_RateTypes_DisplayName",
                table: "RateTypes");

            migrationBuilder.DropIndex(
                name: "IX_RateTypes_Name",
                table: "RateTypes");

            migrationBuilder.DropIndex(
                name: "IX_Rates_StaffingResourceId_RateTypeId",
                table: "Rates");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Rates_Amount",
                table: "Rates");

            migrationBuilder.DropIndex(
                name: "IX_PhoneNumberTypes_Name",
                table: "PhoneNumberTypes");

            migrationBuilder.DropIndex(
                name: "IX_PhoneNumbers_StaffingResourceId_PhoneNumberTypeId",
                table: "PhoneNumbers");

            migrationBuilder.DropIndex(
                name: "IX_AddressTypes_DisplayName",
                table: "AddressTypes");

            migrationBuilder.DropIndex(
                name: "IX_AddressTypes_Name",
                table: "AddressTypes");

            migrationBuilder.DropIndex(
                name: "IX_Addresses_StaffingResourceId_AddressTypeId",
                table: "Addresses");

            migrationBuilder.DropColumn(
                name: "DescriptionKey",
                table: "Skills");

            migrationBuilder.CreateIndex(
                name: "IX_States_ShortName",
                table: "States",
                column: "ShortName");
        }
    }
}
