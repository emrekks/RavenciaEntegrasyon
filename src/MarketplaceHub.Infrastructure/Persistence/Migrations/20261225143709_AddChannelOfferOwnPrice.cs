using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddChannelOfferOwnPrice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "OwnListPrice",
                schema: "inventory",
                table: "channel_offers",
                type: "numeric(19,4)",
                precision: 19,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "OwnSalePrice",
                schema: "inventory",
                table: "channel_offers",
                type: "numeric(19,4)",
                precision: 19,
                scale: 4,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OwnListPrice",
                schema: "inventory",
                table: "channel_offers");

            migrationBuilder.DropColumn(
                name: "OwnSalePrice",
                schema: "inventory",
                table: "channel_offers");
        }
    }
}
