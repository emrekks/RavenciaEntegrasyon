using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TenantScopedLinks : Migration
    {
        // The second half of the tenant plan's database links (task 1.6; the keys are AddTenantLinkKeys): sixteen foreign keys that named
        // another row by its Id alone now name it by ("TenantId", "Id"), so the database itself refuses a row that points at another
        // tenant's job, notice, phone, tariff row, store or file. What a deletion does stays: the same rows go, stay or lose only the link
        // (SET NULL names its one column by hand; EF's would empty the tenant too).
        // Each link: the new key is added NOT VALID, then VALIDATE reads the rows without stopping writes, then the old key goes, so no row
        // is without a key in between. Only the first and the last take a lock, for a moment (lock_timeout 5 s). Safe to run again after a
        // stop. No row changes; a row that does point at another tenant's stops VALIDATE, and with it the release, with the old key in place.
        private sealed record Link(string Table, string Column, string Parent, string OnDelete, string Old, string New);

        private static readonly Link[] Links =
        [
            new("integration.job_acknowledgements", "JobId", "integration.jobs", "CASCADE", "FK_job_acknowledgements_jobs_JobId", "FK_job_acknowledgements_jobs_TenantId_JobId"),
            new("integration.job_attempts", "JobId", "integration.jobs", "CASCADE", "FK_job_attempts_jobs_JobId", "FK_job_attempts_jobs_TenantId_JobId"),
            new("integration.job_read_summaries", "JobId", "integration.jobs", "CASCADE", "FK_job_read_summaries_jobs_JobId", "FK_job_read_summaries_jobs_TenantId_JobId"),
            new("integration.job_variant_results", "JobId", "integration.jobs", "CASCADE", "FK_job_variant_results_jobs_JobId", "FK_job_variant_results_jobs_TenantId_JobId"),
            new("ops.panel_notification_user_states", "NotificationId", "ops.panel_notifications", "CASCADE", "FK_panel_notification_user_states_panel_notifications_Notifica~", "FK_panel_notification_user_states_panel_notifications_TenantId~"),
            new("ops.push_claims", "NotificationId", "ops.panel_notifications", "CASCADE", "FK_push_claims_panel_notifications_NotificationId", "FK_push_claims_panel_notifications_TenantId_NotificationId"),
            new("ops.push_deliveries", "NotificationId", "ops.panel_notifications", "CASCADE", "FK_push_deliveries_panel_notifications_NotificationId", "FK_push_deliveries_panel_notifications_TenantId_NotificationId"),
            new("ops.push_deliveries", "DeviceId", "ops.push_devices", "CASCADE", "FK_push_deliveries_push_devices_DeviceId", "FK_push_deliveries_push_devices_TenantId_DeviceId"),
            new("catalog.commission_tariff_picks", "RowId", "catalog.commission_tariff_rows", "CASCADE", "FK_commission_tariff_picks_commission_tariff_rows_RowId", "FK_commission_tariff_picks_commission_tariff_rows_TenantId_Row~"),
            new("integration.reconciliation_catches", "ConnectionId", "integration.platform_connections", "RESTRICT", "FK_reconciliation_catches_platform_connections_ConnectionId", "FK_reconciliation_catches_platform_connections_TenantId_Connec~"),
            new("catalog.product_media", "FileAssetId", "ops.file_assets", "RESTRICT", "FK_product_media_file_assets_FileAssetId", "FK_product_media_file_assets_TenantId_FileAssetId"),
            new("catalog.product_model_size_charts", "FileAssetId", "ops.file_assets", "SET NULL", "FK_product_model_size_charts_file_assets_FileAssetId", "FK_product_model_size_charts_file_assets_TenantId_FileAssetId"),
            new("catalog.product_size_charts", "FileAssetId", "ops.file_assets", "SET NULL", "FK_product_size_charts_file_assets_FileAssetId", "FK_product_size_charts_file_assets_TenantId_FileAssetId"),
            new("catalog.product_size_charts", "LastGeneratedAssetId", "ops.file_assets", "SET NULL", "FK_product_size_charts_file_assets_LastGeneratedAssetId", "FK_product_size_charts_file_assets_TenantId_LastGeneratedAsset~"),
            new("sales.return_evidence", "FileAssetId", "ops.file_assets", "RESTRICT", "FK_return_evidence_file_assets_FileAssetId", "FK_return_evidence_file_assets_TenantId_FileAssetId"),
            new("sales.shipment_documents", "FileAssetId", "ops.file_assets", "RESTRICT", "FK_shipment_documents_file_assets_FileAssetId", "FK_shipment_documents_file_assets_TenantId_FileAssetId"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = '5s'", suppressTransaction: true);
            foreach (var link in Links)
                Swap(migrationBuilder, link, link.Old, link.New, $"FOREIGN KEY (\"TenantId\", \"{link.Column}\") REFERENCES {link.Parent} (\"TenantId\", \"Id\") ON DELETE {OnDelete(link)}");
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = '5s'", suppressTransaction: true);
            foreach (var link in Links)
                Swap(migrationBuilder, link, link.New, link.Old, $"FOREIGN KEY (\"{link.Column}\") REFERENCES {link.Parent} (\"Id\") ON DELETE {link.OnDelete}");
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }

        private static string OnDelete(Link link) => link.OnDelete == "SET NULL" ? $"SET NULL (\"{link.Column}\")" : link.OnDelete;

        private static void Swap(MigrationBuilder migrationBuilder, Link link, string from, string to, string definition)
        {
            migrationBuilder.Sql($"""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = '{link.Table}'::regclass AND conname = '{to}') THEN
                        ALTER TABLE {link.Table} ADD CONSTRAINT "{to}" {definition} NOT VALID;
                    END IF;
                END $$
                """, suppressTransaction: true);
            migrationBuilder.Sql($"ALTER TABLE {link.Table} VALIDATE CONSTRAINT \"{to}\"", suppressTransaction: true);
            migrationBuilder.Sql($"ALTER TABLE {link.Table} DROP CONSTRAINT IF EXISTS \"{from}\"", suppressTransaction: true);
        }
    }
}
