using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// KATALOG-14 D5 step C, release 2a: the variants' old "Desi" column is no longer mapped (the model's desi is the only
    /// one). The model snapshot drops it; the database keeps it untouched, so the release still serving during the deploy
    /// (which reads and writes it) and a code rollback keep working. Release 2b drops it with the cards' copy columns.
    /// </summary>
    public partial class VariantDesiUnmapped : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // No schema change (expand-contract): the column stays until release 2b.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing was changed.
        }
    }
}
