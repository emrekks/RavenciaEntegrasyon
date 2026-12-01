using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // Owner decisions of 2 Dec 2026 ("Tam uzlaştırmayı buraya ekle, günde 1 kere her platform göndersin"; "Stok fiyat bir
    // olsun"). Runs: the price mode they were started with (PriceMode; every existing run is STOCK, stock only, and stays so
    // to its end), the prices a run holds (PriceHeld*) and its paused time (PausedAt, PausedSeconds) and whether a rate-limit answer halved its pace (PaceHalved). Schedules: the minute
    // and the reason of the last slot that started nothing; every marketplace connection without a stored schedule gets the
    // daily default at its marketplace's staggered Istanbul time (FullStockReconcilePolicy.DefaultTime). A schedule the owner
    // saved is never touched. A passive connection, or one whose automatic writes are off, gets the row too but stays
    // ineligible at run time (FullStockReconcileRuns.SkipReason) until its writes are on. Each tenant's count per marketplace
    // goes to ops.audit_logs (FULL_STOCK_SCHEDULE_DEFAULTED). A second run inserts nothing. The rows carry
    // UpdatedAt = DefaultedAt until the owner saves them, so Down removes only the defaults nobody changed.
    public partial class FullStockReconcileDailyDefault : Migration
    {
        internal const string DefaultedAt = "2026-12-02 00:00:00+00";

        internal const string InsertDefaults = $"""
            WITH defaults ("PlatformCode", "Hour", "Minute") AS (
                VALUES ('TRENDYOL', 1, 10), ('HEPSIBURADA', 1, 25), ('N11', 1, 40), ('PAZARAMA', 1, 55), ('PTTAVM', 2, 10), ('SHOPIFY', 2, 25)),
            inserted AS (
                INSERT INTO integration.full_stock_reconcile_schedules ("Id", "TenantId", "ConnectionId", "Frequency", "Hour", "Minute", "DayOfWeek", "LastStartedAt", "LastSkippedAt", "LastSkipReason", "UpdatedAt", "Version")
                SELECT gen_random_uuid(), c."TenantId", c."Id", 'DAILY', d."Hour", d."Minute", 1, NULL, NULL, NULL, TIMESTAMPTZ '{DefaultedAt}', 1
                FROM integration.platform_connections c
                JOIN defaults d ON d."PlatformCode" = c."PlatformCode"
                WHERE c."Status" <> 'DELETED'
                  AND NOT EXISTS (SELECT 1 FROM integration.full_stock_reconcile_schedules s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id")
                ON CONFLICT ("TenantId", "ConnectionId") DO NOTHING
                RETURNING "TenantId", "ConnectionId")
            INSERT INTO ops.audit_logs ("TenantId", "ActorUserId", "Action", "TargetType", "TargetId", "Reason", "CorrelationId", "CreatedAt")
            SELECT i."TenantId", NULL::uuid, 'FULL_STOCK_SCHEDULE_DEFAULTED', 'Marketplace', c."PlatformCode",
                   'Sahip kararı 2 Ara 2026: tam stok ve fiyat uzlaştırması günde bir açıldı; ' || count(*) || ' bağlantı.',
                   'migration:20261201232043_FullStockReconcileDailyDefault', now()
            FROM inserted i
            JOIN integration.platform_connections c ON c."TenantId" = i."TenantId" AND c."Id" = i."ConnectionId"
            GROUP BY i."TenantId", c."PlatformCode";
            """;

        internal const string RemoveDefaults = $"""
            DELETE FROM integration.full_stock_reconcile_schedules WHERE "UpdatedAt" = TIMESTAMPTZ '{DefaultedAt}';
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_full_stock_reconcile_schedule",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            migrationBuilder.AddColumn<string>(
                name: "LastSkipReason",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastSkippedAt",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Minute",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "PaceHalved",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PausedAt",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PausedSeconds",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "PriceHeldCount",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "PriceHeldJson",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PriceHeldReason",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PriceMode",
                schema: "integration",
                table: "full_stock_reconcile_runs",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "STOCK");

            migrationBuilder.AddCheckConstraint(
                name: "ck_full_stock_reconcile_schedule",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                sql: "\"Hour\" BETWEEN 0 AND 23 AND \"Minute\" BETWEEN 0 AND 59 AND \"DayOfWeek\" BETWEEN 0 AND 6 AND \"Frequency\" IN ('OFF', 'DAILY', 'WEEKLY')");

            migrationBuilder.Sql(InsertDefaults);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The defaults nobody changed go; a schedule the owner saved stays (its minute is lost with the column).
            migrationBuilder.Sql(RemoveDefaults);

            migrationBuilder.DropCheckConstraint(
                name: "ck_full_stock_reconcile_schedule",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            migrationBuilder.DropColumn(
                name: "LastSkipReason",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            migrationBuilder.DropColumn(
                name: "LastSkippedAt",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            migrationBuilder.DropColumn(
                name: "Minute",
                schema: "integration",
                table: "full_stock_reconcile_schedules");

            migrationBuilder.DropColumn(
                name: "PaceHalved",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "PausedAt",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "PausedSeconds",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "PriceHeldCount",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "PriceHeldJson",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "PriceHeldReason",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.DropColumn(
                name: "PriceMode",
                schema: "integration",
                table: "full_stock_reconcile_runs");

            migrationBuilder.AddCheckConstraint(
                name: "ck_full_stock_reconcile_schedule",
                schema: "integration",
                table: "full_stock_reconcile_schedules",
                sql: "\"Hour\" BETWEEN 0 AND 23 AND \"DayOfWeek\" BETWEEN 0 AND 6 AND \"Frequency\" IN ('OFF', 'DAILY', 'WEEKLY')");
        }
    }
}
