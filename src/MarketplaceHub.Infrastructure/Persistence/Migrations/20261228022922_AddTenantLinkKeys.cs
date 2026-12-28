using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantLinkKeys : Migration
    {
        // A row that belongs to a job, a notice, a phone or a tariff row names it by its Id alone, so the database would accept one that
        // points at another tenant's row. For a foreign key over ("TenantId", "Id") these four tables first need that pair unique; the
        // links themselves change in a later release (tenant plan, task 1.6). Id is already the primary key, so no row can refuse the pair.
        // Each key: a unique index built CONCURRENTLY under a name of its own (reads and writes go on, so no lock_timeout there), then one
        // short ALTER TABLE makes it the constraint EF expects, which renames it. Safe to run again: the building name is dropped first and
        // last, and a constraint that is already there stays. No row changes.
        private static readonly (string Schema, string Table)[] Tables =
        [
            ("ops", "push_devices"),
            ("ops", "panel_notifications"),
            ("integration", "jobs"),
            ("catalog", "commission_tariff_rows"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var (schema, table) in Tables)
            {
                migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
                migrationBuilder.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {schema}.\"UX_{table}_tenant_link\"", suppressTransaction: true);
                migrationBuilder.Sql($"CREATE UNIQUE INDEX CONCURRENTLY \"UX_{table}_tenant_link\" ON {schema}.{table} (\"TenantId\", \"Id\")", suppressTransaction: true);
                migrationBuilder.Sql("SET lock_timeout = '5s'", suppressTransaction: true);
                migrationBuilder.Sql($"""
                    DO $$
                    BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = '{schema}.{table}'::regclass AND conname = 'AK_{table}_TenantId_Id') THEN
                            ALTER TABLE {schema}.{table} ADD CONSTRAINT "AK_{table}_TenantId_Id" UNIQUE USING INDEX "UX_{table}_tenant_link";
                        END IF;
                    END $$
                    """, suppressTransaction: true);
                migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
                migrationBuilder.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {schema}.\"UX_{table}_tenant_link\"", suppressTransaction: true);
            }
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var (schema, table) in Tables)
                migrationBuilder.DropUniqueConstraint(name: $"AK_{table}_TenantId_Id", schema: schema, table: table);
        }
    }
}
