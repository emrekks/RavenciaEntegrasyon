using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

// ARC-010 D6: a shared list's entries (a field's name, whether it is required, its values) live in the shared store, and the
// category attribute requirements read them from there (ReferenceEntries.cs). The store's entry table raises the same notification as
// the connection's reference rows (NotifyCatalogRequirementChanges), so the API's requirements cache is cleared when a read changes
// them instead of keeping the old entry for up to 30 minutes (CategoryRequirementsCache). A statement trigger: one notification per
// statement, however many rows it writes, and only on integration.shared_reference_items: every read updates its list row
// (shared_reference_lists: read time, source version) and makes it when missing, so a trigger there would clear the whole cache on
// every read; an entry that changes is always a statement on the items, and a read that changes nothing sends none
// (SharedReferenceWriter). Creating the trigger takes a short SHARE ROW EXCLUSIVE lock (the migrator's lock_timeout and retries
// apply); nothing is rewritten.
[DbContext(typeof(AppDbContext))]
[Migration("20261220150000_NotifyRequirementChangesFromSharedReferenceStore")]
public sealed class NotifyRequirementChangesFromSharedReferenceStore : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            CREATE OR REPLACE TRIGGER trg_notify_requirements_changed
                AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON integration.shared_reference_items
                FOR EACH STATEMENT EXECUTE FUNCTION catalog.notify_requirements_changed();
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_notify_requirements_changed ON integration.shared_reference_items;");
}
