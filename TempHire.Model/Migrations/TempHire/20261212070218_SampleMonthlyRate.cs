using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TempHire.Model.Migrations.TempHire
{
    /// <summary>
    /// Makes a sample resource's second weekly rate, of 6,000, the monthly rate it was meant to be, in
    /// a database seeded before the sample data was corrected.  A resource has only one rate per type
    /// (RATE_TYPES_DIFFERENT in the validation metadata), so it could no longer be saved.  Only that
    /// rate, as it was seeded, is changed, and only while the resource still has another weekly rate
    /// and no monthly one.
    /// </summary>
    public partial class SampleMonthlyRate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE rate
                SET RateTypeId = monthly.Id
                FROM Rates rate
                JOIN RateTypes weekly ON weekly.Id = rate.RateTypeId AND weekly.Name = 'weekly'
                JOIN RateTypes monthly ON monthly.Name = 'monthly'
                WHERE rate.CreatedUser = 'SampleData' AND rate.Amount = 6000
                  AND EXISTS (SELECT 1 FROM Rates other
                              WHERE other.StaffingResourceId = rate.StaffingResourceId AND other.RateTypeId = weekly.Id AND other.Id <> rate.Id)
                  AND NOT EXISTS (SELECT 1 FROM Rates other
                                  WHERE other.StaffingResourceId = rate.StaffingResourceId AND other.RateTypeId = monthly.Id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The rate stays monthly: it is valid sample data.
        }
    }
}
