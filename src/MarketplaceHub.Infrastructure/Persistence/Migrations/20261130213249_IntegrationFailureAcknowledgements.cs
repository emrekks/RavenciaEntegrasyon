using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IntegrationFailureAcknowledgements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "failure_acknowledgements",
                schema: "integration",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Flow = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AcknowledgedUpTo = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AcknowledgedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcknowledgedByName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    AcknowledgedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_failure_acknowledgements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_failure_acknowledgements_tenants_TenantId",
                        column: x => x.TenantId,
                        principalSchema: "iam",
                        principalTable: "tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_failure_acknowledgements_TenantId_ConnectionId_Flow",
                schema: "integration",
                table: "failure_acknowledgements",
                columns: new[] { "TenantId", "ConnectionId", "Flow" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "failure_acknowledgements",
                schema: "integration");
        }
    }
}
