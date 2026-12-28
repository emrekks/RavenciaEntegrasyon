using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tenant plan, task 1.5: a unique index over a tenant's rows without the tenant makes one shop's barcode or order number refuse another's,
// and the refusal tells the second shop that the value exists. Read from the database, so an index a migration writes in SQL counts too.
[Collection("postgres-integration")]
public sealed class TenantUniqueIndexPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string OfOneRow = "One row per row it belongs to: the key is that row's id, which no two tenants share.";

    // The unique indexes without the tenant, and why each may be one. An index over a row's own Id is not counted.
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["catalog.PK_commission_tariff_picks"] = OfOneRow,
        ["catalog.PK_commission_tariff_selections"] = OfOneRow,
        ["catalog.PK_commission_tariff_source_files"] = OfOneRow,
        ["integration.IX_job_acknowledgements_JobId"] = OfOneRow,
        ["integration.IX_job_attempts_JobId_AttemptNumber"] = OfOneRow,
        ["integration.IX_job_read_summaries_JobId"] = OfOneRow,
        ["integration.IX_job_variant_results_JobId_Barcode"] = OfOneRow,
        ["inventory.PK_offer_write_states"] = OfOneRow,
        ["ops.PK_panel_notification_user_states"] = OfOneRow,
        ["ops.PK_push_claims"] = OfOneRow,
        ["ops.IX_push_deliveries_NotificationId_DeviceId"] = OfOneRow,
        ["iam.PK_bootstrap_state"] = "The installation is set up once; the key is a fixed word.",
        ["iam.IX_user_sessions_TokenHash"] = "The session's own random token finds it before any workspace is known.",
        ["integration.IX_platform_connections_PublicId"] = "The random id in the public addresses finds the store before its tenant is known.",
        ["integration.IX_store_claims_Fingerprint"] = "One store belongs to one workspace of the installation: refusing the second is what the index is for (StoreClaims).",
        ["ops.IX_push_devices_DeviceToken_Environment"] = "One phone is registered once: registering it in another workspace takes it from the first.",
    };

    [PostgreSqlFact]
    public async Task Every_unique_index_over_a_tenants_rows_begins_with_or_holds_the_tenant()
    {
        await using var db = fixture.CreateContext();
        var found = await db.Database.SqlQueryRaw<string>("""
            SELECT n.nspname || '.' || i.relname AS "Value"
            FROM pg_index x
            JOIN pg_class i ON i.oid = x.indexrelid
            JOIN pg_class t ON t.oid = x.indrelid
            JOIN pg_namespace n ON n.oid = t.relnamespace
            JOIN pg_attribute tenant ON tenant.attrelid = t.oid AND tenant.attname = 'TenantId' AND NOT tenant.attisdropped
            WHERE x.indisunique AND NOT tenant.attnum = ANY((x.indkey::int2[])[0:x.indnkeyatts - 1])
              AND n.nspname IN ('ai', 'billing', 'catalog', 'iam', 'integration', 'inventory', 'ops', 'sales')
              AND NOT (x.indnkeyatts = 1 AND EXISTS (SELECT 1 FROM pg_attribute id WHERE id.attrelid = t.oid AND id.attname = 'Id' AND id.attnum = x.indkey[0]))
            """).ToListAsync();
        Assert.Contains("iam.IX_user_sessions_TokenHash", found);
        var fresh = found.Except(Allowed.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        Assert.True(fresh.Count == 0, $"A unique index of a tenant table without \"TenantId\": one shop's value would refuse another's. Add the tenant to it, or list it with its reason: {string.Join(", ", fresh)}");
    }
}
