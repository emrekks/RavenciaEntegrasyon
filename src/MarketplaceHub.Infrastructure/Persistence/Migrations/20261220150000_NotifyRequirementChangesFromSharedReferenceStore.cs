using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

// ARC-010 D6: a shared list's entries (a field's name, whether it is required, its values) live in the shared store, and the
// category attribute requirements read them from there (ReferenceEntries.cs). The store's tables raise the same notification as
// the connection's reference rows (NotifyCatalogRequirementChanges), so the API's requirements cache is cleared when a read changes
// them instead of keeping the old entry for up to 30 minutes (CategoryRequirementsCache). Statement triggers: one notification per
// statement, however many rows it writes. Creating a trigger takes a short SHARE ROW EXCLUSIVE lock (the migrator's lock_timeout
// and retries apply); nothing is rewritten.
[DbContext(typeof(AppDbContext))]
[Migration("20261220150000_NotifyRequirementChangesFromSharedReferenceStore")]
public sealed class NotifyRequirementChangesFromSharedReferenceStore : Migration
{
    private static readonly string[] Tables =
    [
        "integration.shared_reference_items",
        "integration.shared_reference_lists",
    ];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var table in Tables)
            migrationBuilder.Sql($"""
                CREATE OR REPLACE TRIGGER trg_notify_requirements_changed
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON {table}
                    FOR EACH STATEMENT EXECUTE FUNCTION catalog.notify_requirements_changed();
                """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var table in Tables)
            migrationBuilder.Sql($"DROP TRIGGER IF EXISTS trg_notify_requirements_changed ON {table};");
    }
}
