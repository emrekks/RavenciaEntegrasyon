using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // Hourly checking (plan of 5 Dec 2026, phase S1): additive only. A schedule may now be HOURLY, EVERY_2_HOURS or
    // EVERY_4_HOURS (its Frequency widens from 8 to 16 characters and its check takes the three new values); a run records
    // whether it is an hourly cycle (Cycle, null: the day's deep run, as every run so far) and why such a cycle sent nothing
    // (Breaker). Both new columns are nullable without a default, so adding them rewrites nothing and every existing row
    // reads exactly as before; no row is changed. Everything runs in one transaction, so a failed run leaves nothing behind.
    /// <inheritdoc />
    public partial class HourlyReconcileCycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_full_stock_reconcile_schedule",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            // A varchar widening: PostgreSQL changes only the catalog, no table rewrite.
            migrationBuilder.AlterColumn<string>(
                name: "Frequency",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(8)",
                oldMaxLength: 8);

            migrationBuilder.AddColumn<string>(
                name: "Breaker",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Cycle",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            // migration-lock-ok: integration.full_stock_reconcile_schedules holds one row per marketplace connection (6 on
            // live); the check scans them under the table lock in milliseconds and every stored value (OFF, DAILY, WEEKLY)
            // stays valid. The Frequency widening above is catalog-only.
            migrationBuilder.AddCheckConstraint(
                name: "ck_full_stock_reconcile_schedule",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                sql: "\"Hour\" BETWEEN 0 AND 23 AND \"Minute\" BETWEEN 0 AND 59 AND \"DayOfWeek\" BETWEEN 0 AND 6 AND \"Frequency\" IN ('OFF', 'DAILY', 'WEEKLY', 'HOURLY', 'EVERY_2_HOURS', 'EVERY_4_HOURS')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_full_stock_reconcile_schedule",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            // Going back: a sub-daily schedule keeps its day's deep run (its slot at the schedule's hour), which is DAILY.
            migrationBuilder.Sql("""
                UPDATE integration.full_stock_reconcile_schedules SET "Frequency" = 'DAILY'
                WHERE "Frequency" IN ('HOURLY', 'EVERY_2_HOURS', 'EVERY_4_HOURS');
                """);

            migrationBuilder.DropColumn(
                name: "Breaker",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "Cycle",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.AlterColumn<string>(
                name: "Frequency",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16);

            migrationBuilder.AddCheckConstraint(
                name: "ck_full_stock_reconcile_schedule",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                sql: "\"Hour\" BETWEEN 0 AND 23 AND \"Minute\" BETWEEN 0 AND 59 AND \"DayOfWeek\" BETWEEN 0 AND 6 AND \"Frequency\" IN ('OFF', 'DAILY', 'WEEKLY')");
        }
    }
}
