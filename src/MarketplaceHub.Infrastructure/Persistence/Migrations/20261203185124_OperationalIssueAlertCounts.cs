using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OperationalIssueAlertCounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Additive only (stage 5 of plan 2 Dec 2026). Existing rows, and rows the previous release writes while this one
            // deploys (it does not name the columns), start at 1 / 1: opened once and already announced by the job alerts, so the
            // issue alerts never ring a burst for problems the bell knew. The model sets no default: the new code always writes
            // both values (a new problem 1 / 0).
            migrationBuilder.AddColumn<int>(
                name: "NotifiedOpenCount",
                schema: "ops",
                table: "operational_issues",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "OpenCount",
                schema: "ops",
                table: "operational_issues",
                type: "integer",
                nullable: false,
                defaultValue: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NotifiedOpenCount",
                schema: "ops",
                table: "operational_issues");

            migrationBuilder.DropColumn(
                name: "OpenCount",
                schema: "ops",
                table: "operational_issues");
        }
    }
}
