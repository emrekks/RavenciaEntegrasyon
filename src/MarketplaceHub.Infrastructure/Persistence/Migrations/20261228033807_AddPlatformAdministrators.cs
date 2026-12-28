using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformAdministrators : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "platform_administrators",
                schema: "iam",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_administrators", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_platform_administrators_users_UserId",
                        column: x => x.UserId,
                        principalSchema: "iam",
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            // The installation's first owner (BootstrapService) manages it. An installation without that marker gets no administrator here.
            migrationBuilder.Sql("""
                INSERT INTO iam.platform_administrators ("UserId", "CreatedAt")
                SELECT marker."OwnerUserId", now()
                FROM iam.bootstrap_state marker
                JOIN iam.users account ON account."Id" = marker."OwnerUserId"
                WHERE marker."Key" = 'initial-owner'
                ON CONFLICT ("UserId") DO NOTHING
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "platform_administrators",
                schema: "iam");
        }
    }
}
