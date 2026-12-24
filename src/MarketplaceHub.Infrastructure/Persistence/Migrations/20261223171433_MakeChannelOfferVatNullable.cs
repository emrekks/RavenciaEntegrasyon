using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MakeChannelOfferVatNullable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "VatRate",
                schema: "inventory",
                table: "channel_offers",
                type: "numeric(7,4)",
                precision: 7,
                scale: 4,
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(7,4)",
                oldPrecision: 7,
                oldScale: 4);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // An unknown rate is never turned into 0: with one in the table the way back stops and the owner's model rate comes first.
            migrationBuilder.Sql("""
                DO $$
                DECLARE unknown bigint;
                BEGIN
                    SELECT count(*) INTO unknown FROM inventory.channel_offers WHERE "VatRate" IS NULL;
                    IF unknown > 0 THEN
                        RAISE EXCEPTION 'inventory.channel_offers holds % offer(s) without a VAT rate (NULL); it cannot become NOT NULL without guessing one.', unknown
                            USING HINT = 'Do not go back: fix forward (docs/RUNBOOK-GERI-ALMA.md). A KDV rate given to the product model does not fill these rows; the next catalog import or a save of the offer does.';
                    END IF;
                END $$;
                """);
            migrationBuilder.AlterColumn<decimal>(
                name: "VatRate",
                schema: "inventory",
                table: "channel_offers",
                type: "numeric(7,4)",
                precision: 7,
                scale: 4,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(7,4)",
                oldPrecision: 7,
                oldScale: 4,
                oldNullable: true);
        }
    }
}
