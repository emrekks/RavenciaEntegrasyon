using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

// Queue phase 4, item 2: the circuit breakers' shared state (PostgresSharedCircuitStore). Additive only: a new table, no
// existing table or row changes. No tenant column (a circuit is a marketplace API family of one account).
[DbContext(typeof(AppDbContext))]
[Migration("20261128120000_AddMarketplaceCircuits")]
public sealed class AddMarketplaceCircuits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE IF NOT EXISTS integration.marketplace_circuits (
                "CircuitKey" varchar(32) NOT NULL PRIMARY KEY,
                "Scope" varchar(160) NOT NULL DEFAULT '',
                "OpenUntil" timestamptz NULL,
                "OpenedForQuota" boolean NOT NULL DEFAULT false,
                "OpenedAt" timestamptz NULL,
                "ClosedAt" timestamptz NULL,
                "Opens" integer NOT NULL DEFAULT 0,
                "ProbeOwner" uuid NULL,
                "ProbeUntil" timestamptz NULL,
                "Probes" integer NOT NULL DEFAULT 0,
                "UpdatedAt" timestamptz NOT NULL
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS integration.marketplace_circuits;");
    }
}
