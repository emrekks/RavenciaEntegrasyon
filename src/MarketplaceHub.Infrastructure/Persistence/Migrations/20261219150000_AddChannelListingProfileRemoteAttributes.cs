using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddChannelListingProfileRemoteAttributes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RemoteAttributesJson",
                schema: "catalog",
                table: "channel_listing_profiles",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RemoteAttributesReadAt",
                schema: "catalog",
                table: "channel_listing_profiles",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RemoteAttributesJson",
                schema: "catalog",
                table: "channel_listing_profiles");

            migrationBuilder.DropColumn(
                name: "RemoteAttributesReadAt",
                schema: "catalog",
                table: "channel_listing_profiles");
        }
    }
}
