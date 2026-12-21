namespace MarketplaceHub.Infrastructure.Persistence;

// Every table that keeps rows of one platform connection, and what a full reset does with them
// (OperationalDataMaintenanceService.RunFullResetAsync). Removed: the connection's operational records, issued invoices
// included (30 Oct 2026 owner decision: the invoices stay in E-Faturam, the removed platform's data goes). Kept: the
// connection's settings, which a reset of its data does not touch. A table that gains a connection column must be
// placed in one of the lists (ConnectionDataInventoryTests).
public static class ConnectionDataInventory
{
    public static readonly IReadOnlyList<string> Removed =
    [
        "sales.orders", "sales.order_quarantine", "sales.shipment_packages", "sales.shipment_documents", "sales.return_claims", "sales.return_quarantine",
        "sales.marketplace_invoice_reference_history", "sales.marketplace_questions",
        "sales.marketplace_finance_transactions", "sales.marketplace_cargo_invoice_items", "sales.marketplace_payout_orders",
        "billing.invoices", "billing.marketplace_deliveries", "billing.marketplace_delivery_states",
        "billing.manual_order_invoice_documents", "billing.manual_order_invoice_delivery_states",
        "catalog.marketplace_product_links", "catalog.marketplace_model_links", "catalog.marketplace_variant_links", "catalog.marketplace_listing_states", "catalog.marketplace_known_listing_values",
        "catalog.channel_listing_profiles", "catalog.external_identifier_aliases",
        "catalog.category_mappings", "catalog.brand_mappings", "catalog.attribute_mappings", "catalog.attribute_value_mappings",
        "catalog.attribute_mapping_templates", "catalog.attribute_value_mapping_templates", "catalog.mapping_template_dismissals", "catalog.connection_attribute_defaults",
        "catalog.commission_tariffs", "catalog.promotion_offer_files", "catalog.ad_report_files",
        "catalog.import_sessions", "catalog.product_import_sessions", "catalog.product_import_staging_records", "catalog.catalog_structure_runs",
        "catalog.product_change_entries",
        "inventory.channel_offers", "inventory.channel_inventory_observations", "inventory.offer_write_states",
        "catalog.marketplace_comparison_runs",
        "integration.jobs", "integration.external_effect_records", "integration.reconciliation_catches", "integration.price_stock_send_log", "integration.full_stock_reconcile_runs", "integration.full_stock_reconcile_lines",
        "integration.sync_cursors", "integration.connection_backoffs", "integration.failure_acknowledgements",
        "integration.reference_snapshots", "integration.reference_items",
        "integration.marketplace_question_sync_states", "integration.marketplace_finance_sync_states",
        // The problem records of the connection (Kind set, ConnectionId: sorun yaşam döngüsü, 2 Dec 2026). Older issue rows
        // have no connection column value and are resolved by their key below the deletes instead.
        "ops.operational_issues",
    ];

    public static readonly IReadOnlyList<string> Kept =
    [
        "integration.platform_credentials", "integration.platform_capabilities", "integration.connection_sync_policies", "integration.full_stock_reconcile_schedules",
        "integration.webhook_subscriptions", "billing.invoice_policies",
        "inventory.connection_location_mappings", "inventory.connection_inventory_policies",
        "sales.cargo_provider_mappings",
    ];

    // ARC-001 exit (20 Dec 2026): the offer write model's measurement table, which nothing writes or reads any more; the next
    // release drops it. A reset no longer touches it, so the drop never meets a reset of this release.
    public static readonly IReadOnlyList<string> Unused = ["integration.offer_write_shadow_diffs"];
}
