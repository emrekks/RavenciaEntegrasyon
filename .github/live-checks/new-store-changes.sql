-- Live check (live-check.yml preset sql): why a Hepsiburada store of a workspace other than the installation's own stopped sending prices and
-- stock: where its first send stands, are the two switches on, the state of its links, and who or what acted in the last nine hours (log_...:
-- audit rows by a person or by the panel, jobs_...: jobs of the store). minutes_since_...: at most 3000, also when it never happened.
SELECT
  count(*) FILTER (WHERE kind = 'first_send_orders') AS first_send_orders,
  count(*) FILTER (WHERE kind = 'first_send_products') AS first_send_products,
  count(*) FILTER (WHERE kind = 'first_send_scheduled') AS first_send_scheduled,
  count(*) FILTER (WHERE kind = 'first_send_starting') AS first_send_starting,
  count(*) FILTER (WHERE kind = 'first_send_off') AS first_send_off,
  count(*) FILTER (WHERE kind = 'first_send_none') AS first_send_none,
  count(*) FILTER (WHERE kind = 'store_active') AS store_active,
  count(*) FILTER (WHERE kind = 'minutes_since_connected') AS minutes_since_connected,
  count(*) FILTER (WHERE kind = 'minutes_since_tested') AS minutes_since_tested,
  count(*) FILTER (WHERE kind = 'minutes_since_disabled') AS minutes_since_disabled,
  count(*) FILTER (WHERE kind = 'price_write_on') AS price_write_on,
  count(*) FILTER (WHERE kind = 'minutes_since_price_write_enabled') AS minutes_since_price_write_enabled,
  count(*) FILTER (WHERE kind = 'stock_write_on') AS stock_write_on,
  count(*) FILTER (WHERE kind = 'minutes_since_stock_write_enabled') AS minutes_since_stock_write_enabled,
  count(*) FILTER (WHERE kind = 'link_not_found') AS link_not_found,
  count(*) FILTER (WHERE kind = 'link_rejected') AS link_rejected,
  count(*) FILTER (WHERE kind = 'link_suspect') AS link_suspect,
  count(*) FILTER (WHERE kind = 'link_unverified') AS link_unverified,
  count(*) FILTER (WHERE kind = 'link_unlinked') AS link_unlinked,
  count(*) FILTER (WHERE kind = 'link_listing_pending') AS link_listing_pending,
  count(*) FILTER (WHERE kind = 'minutes_since_first_link_change') AS minutes_since_first_link_change,
  count(*) FILTER (WHERE kind = 'minutes_since_last_link_change') AS minutes_since_last_link_change,
  count(*) FILTER (WHERE kind = 'log_external_write_policy_switched_person') AS log_external_write_policy_switched_person,
  count(*) FILTER (WHERE kind = 'log_external_write_policy_switched_panel') AS log_external_write_policy_switched_panel,
  count(*) FILTER (WHERE kind = 'log_automatic_price_stock_writes_stopped_person') AS log_automatic_price_stock_writes_stopped_person,
  count(*) FILTER (WHERE kind = 'log_automatic_price_stock_writes_stopped_panel') AS log_automatic_price_stock_writes_stopped_panel,
  count(*) FILTER (WHERE kind = 'log_channel_offers_opened_at_panel_price_person') AS log_channel_offers_opened_at_panel_price_person,
  count(*) FILTER (WHERE kind = 'log_channel_offers_opened_at_panel_price_panel') AS log_channel_offers_opened_at_panel_price_panel,
  count(*) FILTER (WHERE kind = 'log_full_stock_reconcile_person') AS log_full_stock_reconcile_person,
  count(*) FILTER (WHERE kind = 'log_full_stock_reconcile_panel') AS log_full_stock_reconcile_panel,
  count(*) FILTER (WHERE kind = 'log_full_stock_schedule_defaulted_person') AS log_full_stock_schedule_defaulted_person,
  count(*) FILTER (WHERE kind = 'log_full_stock_schedule_defaulted_panel') AS log_full_stock_schedule_defaulted_panel,
  count(*) FILTER (WHERE kind = 'log_variant_link_removed_person') AS log_variant_link_removed_person,
  count(*) FILTER (WHERE kind = 'log_variant_link_removed_panel') AS log_variant_link_removed_panel,
  count(*) FILTER (WHERE kind = 'log_variant_link_restored_person') AS log_variant_link_restored_person,
  count(*) FILTER (WHERE kind = 'log_variant_link_restored_panel') AS log_variant_link_restored_panel,
  count(*) FILTER (WHERE kind = 'log_product_transfer_imported_person') AS log_product_transfer_imported_person,
  count(*) FILTER (WHERE kind = 'log_product_transfer_imported_panel') AS log_product_transfer_imported_panel,
  count(*) FILTER (WHERE kind = 'log_product_deleted_person') AS log_product_deleted_person,
  count(*) FILTER (WHERE kind = 'log_product_deleted_panel') AS log_product_deleted_panel,
  count(*) FILTER (WHERE kind = 'log_variant_deleted_person') AS log_variant_deleted_person,
  count(*) FILTER (WHERE kind = 'log_variant_deleted_panel') AS log_variant_deleted_panel,
  count(*) FILTER (WHERE kind = 'log_sale_status_requested_person') AS log_sale_status_requested_person,
  count(*) FILTER (WHERE kind = 'log_sale_status_requested_panel') AS log_sale_status_requested_panel,
  count(*) FILTER (WHERE kind = 'log_tenant_support_entered_person') AS log_tenant_support_entered_person,
  count(*) FILTER (WHERE kind = 'log_tenant_support_entered_panel') AS log_tenant_support_entered_panel,
  count(*) FILTER (WHERE kind = 'log_connection_full_reset_person') AS log_connection_full_reset_person,
  count(*) FILTER (WHERE kind = 'log_connection_full_reset_panel') AS log_connection_full_reset_panel,
  count(*) FILTER (WHERE kind = 'log_product_bulk_field_set_person') AS log_product_bulk_field_set_person,
  count(*) FILTER (WHERE kind = 'log_product_bulk_field_set_panel') AS log_product_bulk_field_set_panel,
  count(*) FILTER (WHERE kind = 'log_other_connection') AS log_other_connection,
  count(*) FILTER (WHERE kind = 'log_other_product') AS log_other_product,
  count(*) FILTER (WHERE kind = 'log_other_variant') AS log_other_variant,
  count(*) FILTER (WHERE kind = 'log_other_listing') AS log_other_listing,
  count(*) FILTER (WHERE kind = 'log_all') AS log_all,
  count(*) FILTER (WHERE kind = 'minutes_since_switched_by_person') AS minutes_since_switched_by_person,
  count(*) FILTER (WHERE kind = 'minutes_since_switched_by_panel') AS minutes_since_switched_by_panel,
  count(*) FILTER (WHERE kind = 'minutes_since_stop_all') AS minutes_since_stop_all,
  count(*) FILTER (WHERE kind = 'jobs_product_read') AS jobs_product_read,
  count(*) FILTER (WHERE kind = 'minutes_since_product_read') AS minutes_since_product_read,
  count(*) FILTER (WHERE kind = 'jobs_mapping') AS jobs_mapping,
  count(*) FILTER (WHERE kind = 'minutes_since_mapping') AS minutes_since_mapping,
  count(*) FILTER (WHERE kind = 'jobs_send') AS jobs_send,
  count(*) FILTER (WHERE kind = 'minutes_since_send') AS minutes_since_send,
  count(*) FILTER (WHERE kind = 'jobs_check') AS jobs_check,
  count(*) FILTER (WHERE kind = 'minutes_since_check') AS minutes_since_check,
  count(*) FILTER (WHERE kind = 'jobs_publish') AS jobs_publish,
  count(*) FILTER (WHERE kind = 'minutes_since_publish') AS minutes_since_publish,
  count(*) FILTER (WHERE kind = 'jobs_product_update') AS jobs_product_update,
  count(*) FILTER (WHERE kind = 'minutes_since_product_update') AS minutes_since_product_update,
  count(*) FILTER (WHERE kind = 'jobs_approval') AS jobs_approval,
  count(*) FILTER (WHERE kind = 'minutes_since_approval') AS minutes_since_approval,
  count(*) FILTER (WHERE kind = 'jobs_verify') AS jobs_verify,
  count(*) FILTER (WHERE kind = 'minutes_since_verify') AS minutes_since_verify,
  count(*) FILTER (WHERE kind = 'jobs_lookup') AS jobs_lookup,
  count(*) FILTER (WHERE kind = 'minutes_since_lookup') AS minutes_since_lookup,
  count(*) FILTER (WHERE kind = 'jobs_compare') AS jobs_compare,
  count(*) FILTER (WHERE kind = 'minutes_since_compare') AS minutes_since_compare,
  count(*) FILTER (WHERE kind = 'jobs_sale_state') AS jobs_sale_state,
  count(*) FILTER (WHERE kind = 'minutes_since_sale_state') AS minutes_since_sale_state,
  count(*) FILTER (WHERE kind = 'jobs_all') AS jobs_all,
  count(*) FILTER (WHERE kind = 'check_running') AS check_running,
  count(*) FILTER (WHERE kind = 'check_completed') AS check_completed,
  count(*) FILTER (WHERE kind = 'check_paused') AS check_paused,
  count(*) FILTER (WHERE kind = 'check_cancelled') AS check_cancelled,
  count(*) FILTER (WHERE kind = 'check_failed') AS check_failed,
  count(*) FILTER (WHERE kind = 'offers_never_sent_mark') AS offers_never_sent_mark,
  count(*) FILTER (WHERE kind = 'offers_price_known') AS offers_price_known,
  count(*) FILTER (WHERE kind = 'offers_no_price_link_changed') AS offers_no_price_link_changed,
  count(*) FILTER (WHERE kind = 'unverified_code_hb') AS unverified_code_hb,
  count(*) FILTER (WHERE kind = 'unverified_code_barcode') AS unverified_code_barcode,
  count(*) FILTER (WHERE kind = 'unverified_code_stock_code') AS unverified_code_stock_code,
  count(*) FILTER (WHERE kind = 'unverified_code_other') AS unverified_code_other,
  count(*) FILTER (WHERE kind = 'unverified_products') AS unverified_products,
  count(*) FILTER (WHERE kind = 'unverified_seen_before') AS unverified_seen_before,
  count(*) FILTER (WHERE kind = 'unverified_minutes_apart') AS unverified_minutes_apart,
  count(*) FILTER (WHERE kind = 'store_writes_closed') AS store_writes_closed,
  count(*) FILTER (WHERE kind = 'store_writes_opened') AS store_writes_opened,
  count(*) FILTER (WHERE kind = 'store_settings_changed') AS store_settings_changed,
  count(*) FILTER (WHERE kind = 'store_credential_changed') AS store_credential_changed,
  count(*) FILTER (WHERE kind = 'store_activated') AS store_activated,
  count(*) FILTER (WHERE kind = 'store_deactivated') AS store_deactivated,
  count(*) FILTER (WHERE kind = 'minutes_since_writes_closed') AS minutes_since_writes_closed,
  count(*) FILTER (WHERE kind = 'minutes_since_writes_opened') AS minutes_since_writes_opened,
  count(*) FILTER (WHERE kind = 'minutes_since_bulk_field') AS minutes_since_bulk_field,
  count(*) FILTER (WHERE kind = 'sessions_seen') AS sessions_seen,
  count(*) FILTER (WHERE kind = 'sessions_people') AS sessions_people,
  count(*) FILTER (WHERE kind = 'sessions_by_owner_workspace_member') AS sessions_by_owner_workspace_member
FROM (
  SELECT 'first_send_orders' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."FirstSendState" = 'ORDERS'
  UNION ALL
  SELECT 'first_send_products' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."FirstSendState" = 'PRODUCTS'
  UNION ALL
  SELECT 'first_send_scheduled' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."FirstSendState" = 'SCHEDULED'
  UNION ALL
  SELECT 'first_send_starting' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."FirstSendState" = 'STARTING'
  UNION ALL
  SELECT 'first_send_off' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."FirstSendState" = 'OFF'
  UNION ALL
  SELECT 'first_send_none' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."FirstSendState" IS NULL
  UNION ALL
  SELECT 'store_active' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."Status" = 'ACTIVE'
  UNION ALL
  SELECT 'minutes_since_connected' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - c."ConnectedAt") / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'minutes_since_tested' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - c."LastTestedAt") / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'minutes_since_disabled' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - c."DisabledAt") / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'price_write_on' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."ResourceType" = 'PRICE_WRITE' AND p."Enabled"
  UNION ALL
  SELECT 'minutes_since_price_write_enabled' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(p."EnabledAt") FROM integration.connection_sync_policies p WHERE p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" AND p."ResourceType" = 'PRICE_WRITE')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'stock_write_on' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."ResourceType" = 'STOCK_WRITE' AND p."Enabled"
  UNION ALL
  SELECT 'minutes_since_stock_write_enabled' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(p."EnabledAt") FROM integration.connection_sync_policies p WHERE p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" AND p."ResourceType" = 'STOCK_WRITE')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'link_not_found' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'NOT_FOUND'
  UNION ALL
  SELECT 'link_rejected' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'REJECTED'
  UNION ALL
  SELECT 'link_suspect' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'SUSPECT'
  UNION ALL
  SELECT 'link_unverified' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNVERIFIED'
  UNION ALL
  SELECT 'link_unlinked' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNLINKED'
  UNION ALL
  SELECT 'link_listing_pending' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'LISTING_PENDING'
  UNION ALL
  SELECT 'minutes_since_first_link_change' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT min(k."HealthChangedAt") FROM catalog.marketplace_variant_links k WHERE k."TenantId" = c."TenantId" AND k."ConnectionId" = c."Id" AND k."HealthStatus" IS NOT NULL)) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'minutes_since_last_link_change' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(k."HealthChangedAt") FROM catalog.marketplace_variant_links k WHERE k."TenantId" = c."TenantId" AND k."ConnectionId" = c."Id" AND k."HealthStatus" IS NOT NULL)) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'log_external_write_policy_switched_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'EXTERNAL_WRITE_POLICY_SWITCHED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_external_write_policy_switched_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'EXTERNAL_WRITE_POLICY_SWITCHED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_automatic_price_stock_writes_stopped_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'AUTOMATIC_PRICE_STOCK_WRITES_STOPPED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_automatic_price_stock_writes_stopped_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'AUTOMATIC_PRICE_STOCK_WRITES_STOPPED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_channel_offers_opened_at_panel_price_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_channel_offers_opened_at_panel_price_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_full_stock_reconcile_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'FULL_STOCK_RECONCILE' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_full_stock_reconcile_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'FULL_STOCK_RECONCILE' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_full_stock_schedule_defaulted_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'FULL_STOCK_SCHEDULE_DEFAULTED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_full_stock_schedule_defaulted_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'FULL_STOCK_SCHEDULE_DEFAULTED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_variant_link_removed_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'VARIANT_LINK_REMOVED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_variant_link_removed_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'VARIANT_LINK_REMOVED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_variant_link_restored_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'VARIANT_LINK_RESTORED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_variant_link_restored_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'VARIANT_LINK_RESTORED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_product_transfer_imported_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'PRODUCT_TRANSFER_IMPORTED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_product_transfer_imported_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'PRODUCT_TRANSFER_IMPORTED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_product_deleted_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'PRODUCT_DELETED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_product_deleted_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'PRODUCT_DELETED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_variant_deleted_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'VARIANT_DELETED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_variant_deleted_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'VARIANT_DELETED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_sale_status_requested_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'SALE_STATUS_REQUESTED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_sale_status_requested_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'SALE_STATUS_REQUESTED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_tenant_support_entered_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'TENANT_SUPPORT_ENTERED' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_tenant_support_entered_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'TENANT_SUPPORT_ENTERED' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_connection_full_reset_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'CONNECTION_FULL_RESET' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_connection_full_reset_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'CONNECTION_FULL_RESET' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_product_bulk_field_set_person' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'PRODUCT_BULK_FIELD_SET' AND a."ActorUserId" IS NOT NULL
  UNION ALL
  SELECT 'log_product_bulk_field_set_panel' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" = 'PRODUCT_BULK_FIELD_SET' AND a."ActorUserId" IS NULL
  UNION ALL
  SELECT 'log_other_connection' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" LIKE 'CONNECTION%' AND a."Action" NOT IN ('EXTERNAL_WRITE_POLICY_SWITCHED', 'AUTOMATIC_PRICE_STOCK_WRITES_STOPPED', 'CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE', 'FULL_STOCK_RECONCILE', 'FULL_STOCK_SCHEDULE_DEFAULTED', 'VARIANT_LINK_REMOVED', 'VARIANT_LINK_RESTORED', 'PRODUCT_TRANSFER_IMPORTED', 'PRODUCT_DELETED', 'VARIANT_DELETED', 'SALE_STATUS_REQUESTED', 'TENANT_SUPPORT_ENTERED', 'CONNECTION_FULL_RESET', 'PRODUCT_BULK_FIELD_SET')
  UNION ALL
  SELECT 'log_other_product' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" LIKE 'PRODUCT%' AND a."Action" NOT IN ('EXTERNAL_WRITE_POLICY_SWITCHED', 'AUTOMATIC_PRICE_STOCK_WRITES_STOPPED', 'CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE', 'FULL_STOCK_RECONCILE', 'FULL_STOCK_SCHEDULE_DEFAULTED', 'VARIANT_LINK_REMOVED', 'VARIANT_LINK_RESTORED', 'PRODUCT_TRANSFER_IMPORTED', 'PRODUCT_DELETED', 'VARIANT_DELETED', 'SALE_STATUS_REQUESTED', 'TENANT_SUPPORT_ENTERED', 'CONNECTION_FULL_RESET', 'PRODUCT_BULK_FIELD_SET')
  UNION ALL
  SELECT 'log_other_variant' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" LIKE 'VARIANT%' AND a."Action" NOT IN ('EXTERNAL_WRITE_POLICY_SWITCHED', 'AUTOMATIC_PRICE_STOCK_WRITES_STOPPED', 'CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE', 'FULL_STOCK_RECONCILE', 'FULL_STOCK_SCHEDULE_DEFAULTED', 'VARIANT_LINK_REMOVED', 'VARIANT_LINK_RESTORED', 'PRODUCT_TRANSFER_IMPORTED', 'PRODUCT_DELETED', 'VARIANT_DELETED', 'SALE_STATUS_REQUESTED', 'TENANT_SUPPORT_ENTERED', 'CONNECTION_FULL_RESET', 'PRODUCT_BULK_FIELD_SET')
  UNION ALL
  SELECT 'log_other_listing' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a WHERE a."Action" LIKE '%LISTING%' AND a."Action" NOT IN ('EXTERNAL_WRITE_POLICY_SWITCHED', 'AUTOMATIC_PRICE_STOCK_WRITES_STOPPED', 'CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE', 'FULL_STOCK_RECONCILE', 'FULL_STOCK_SCHEDULE_DEFAULTED', 'VARIANT_LINK_REMOVED', 'VARIANT_LINK_RESTORED', 'PRODUCT_TRANSFER_IMPORTED', 'PRODUCT_DELETED', 'VARIANT_DELETED', 'SALE_STATUS_REQUESTED', 'TENANT_SUPPORT_ENTERED', 'CONNECTION_FULL_RESET', 'PRODUCT_BULK_FIELD_SET')
  UNION ALL
  SELECT 'log_all' AS kind FROM (SELECT a."Action", a."ActorUserId", a."TargetId", a."CreatedAt" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '9 hours') AS a
  UNION ALL
  SELECT 'minutes_since_switched_by_person' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(a."CreatedAt") FROM ops.audit_logs a WHERE a."TenantId" = c."TenantId" AND a."Action" = 'EXTERNAL_WRITE_POLICY_SWITCHED' AND a."TargetId" = CAST(c."Id" AS text) AND a."ActorUserId" IS NOT NULL)) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'minutes_since_switched_by_panel' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(a."CreatedAt") FROM ops.audit_logs a WHERE a."TenantId" = c."TenantId" AND a."Action" = 'EXTERNAL_WRITE_POLICY_SWITCHED' AND a."TargetId" = CAST(c."Id" AS text) AND a."ActorUserId" IS NULL)) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'minutes_since_stop_all' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(a."CreatedAt") FROM ops.audit_logs a WHERE a."TenantId" = c."TenantId" AND a."Action" = 'AUTOMATIC_PRICE_STOCK_WRITES_STOPPED')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_product_read' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%PRODUCT_SYNC'
  UNION ALL
  SELECT 'minutes_since_product_read' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%PRODUCT_SYNC')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_mapping' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%CATALOG_STRUCTURE_IMPORT'
  UNION ALL
  SELECT 'minutes_since_mapping' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%CATALOG_STRUCTURE_IMPORT')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_send' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%PRICE_INVENTORY_SYNC'
  UNION ALL
  SELECT 'minutes_since_send' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%PRICE_INVENTORY_SYNC')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_check' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%STOCK_RECONCIL%'
  UNION ALL
  SELECT 'minutes_since_check' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%STOCK_RECONCIL%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_publish' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%PRODUCT_CREATE%'
  UNION ALL
  SELECT 'minutes_since_publish' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%PRODUCT_CREATE%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_product_update' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%PRODUCT_UPDATE%'
  UNION ALL
  SELECT 'minutes_since_product_update' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%PRODUCT_UPDATE%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_approval' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%PRODUCT_APPROVAL%'
  UNION ALL
  SELECT 'minutes_since_approval' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%PRODUCT_APPROVAL%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_verify' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE 'LISTING_VERIFY%'
  UNION ALL
  SELECT 'minutes_since_verify' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE 'LISTING_VERIFY%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_lookup' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE 'LISTING_LOOKUP%'
  UNION ALL
  SELECT 'minutes_since_lookup' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE 'LISTING_LOOKUP%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_compare' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%COMPARISON%'
  UNION ALL
  SELECT 'minutes_since_compare' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%COMPARISON%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_sale_state' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours' AND j."JobType" LIKE '%SALE%'
  UNION ALL
  SELECT 'minutes_since_sale_state' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(j."CreatedAt") FROM integration.jobs j WHERE j."TenantId" = c."TenantId" AND j."ConnectionId" = c."Id" AND j."JobType" LIKE '%SALE%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'jobs_all' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."CreatedAt" > now() - interval '9 hours'
  UNION ALL
  SELECT 'check_running' AS kind FROM integration.full_stock_reconcile_runs r JOIN integration.platform_connections c ON c."TenantId" = r."TenantId" AND c."Id" = r."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND r."Status" = 'RUNNING' AND r."CreatedAt" > now() - interval '9 hours'
  UNION ALL
  SELECT 'check_completed' AS kind FROM integration.full_stock_reconcile_runs r JOIN integration.platform_connections c ON c."TenantId" = r."TenantId" AND c."Id" = r."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND r."Status" = 'COMPLETED' AND r."CreatedAt" > now() - interval '9 hours'
  UNION ALL
  SELECT 'check_paused' AS kind FROM integration.full_stock_reconcile_runs r JOIN integration.platform_connections c ON c."TenantId" = r."TenantId" AND c."Id" = r."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND r."Status" = 'PAUSED' AND r."CreatedAt" > now() - interval '9 hours'
  UNION ALL
  SELECT 'check_cancelled' AS kind FROM integration.full_stock_reconcile_runs r JOIN integration.platform_connections c ON c."TenantId" = r."TenantId" AND c."Id" = r."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND r."Status" = 'CANCELLED' AND r."CreatedAt" > now() - interval '9 hours'
  UNION ALL
  SELECT 'check_failed' AS kind FROM integration.full_stock_reconcile_runs r JOIN integration.platform_connections c ON c."TenantId" = r."TenantId" AND c."Id" = r."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND r."Status" = 'FAILED' AND r."CreatedAt" > now() - interval '9 hours'
  UNION ALL
  SELECT 'offers_never_sent_mark' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."LastPriceHash" IS NULL
  UNION ALL
  SELECT 'offers_price_known' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."LastSentSalePrice" IS NOT NULL
  UNION ALL
  SELECT 'offers_no_price_link_changed' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" JOIN catalog.marketplace_variant_links k ON k."TenantId" = f."TenantId" AND k."ConnectionId" = f."ConnectionId" AND k."VariantId" = f."VariantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."LastSentSalePrice" IS NULL AND k."HealthStatus" IS NOT NULL
  UNION ALL
  SELECT 'unverified_code_hb' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNVERIFIED' AND k."ExternalId" LIKE 'HB%'
  UNION ALL
  SELECT 'unverified_code_barcode' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNVERIFIED' AND k."ExternalId" = v."Barcode"
  UNION ALL
  SELECT 'unverified_code_stock_code' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNVERIFIED' AND k."ExternalId" = v."Sku"
  UNION ALL
  SELECT 'unverified_code_other' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNVERIFIED' AND k."ExternalId" NOT LIKE 'HB%' AND k."ExternalId" IS DISTINCT FROM v."Barcode" AND k."ExternalId" IS DISTINCT FROM v."Sku"
  UNION ALL
  SELECT 'unverified_products' AS kind FROM (SELECT DISTINCT v."ProductId" FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNVERIFIED') AS once
  UNION ALL
  SELECT 'unverified_seen_before' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNVERIFIED' AND k."LastSeenAt" IS NOT NULL
  UNION ALL
  SELECT 'unverified_minutes_apart' AS kind FROM (SELECT DISTINCT date_trunc('minute', k."HealthChangedAt") FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" = 'UNVERIFIED') AS once
  UNION ALL
  SELECT 'store_writes_closed' AS kind FROM (SELECT a."Action", a."ActorUserId", a."Reason", a."TenantId" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" AND a."TargetId" = CAST(c."Id" AS text) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '12 hours') AS a WHERE a."Reason" LIKE '%dış yazma açık → kapalı%'
  UNION ALL
  SELECT 'store_writes_opened' AS kind FROM (SELECT a."Action", a."ActorUserId", a."Reason", a."TenantId" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" AND a."TargetId" = CAST(c."Id" AS text) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '12 hours') AS a WHERE a."Reason" LIKE '%dış yazma kapalı → açık%'
  UNION ALL
  SELECT 'store_settings_changed' AS kind FROM (SELECT a."Action", a."ActorUserId", a."Reason", a."TenantId" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" AND a."TargetId" = CAST(c."Id" AS text) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '12 hours') AS a WHERE a."Action" = 'CONNECTION_SETTINGS_CHANGED'
  UNION ALL
  SELECT 'store_credential_changed' AS kind FROM (SELECT a."Action", a."ActorUserId", a."Reason", a."TenantId" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" AND a."TargetId" = CAST(c."Id" AS text) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '12 hours') AS a WHERE a."Action" = 'CONNECTION_CREDENTIAL_CHANGED'
  UNION ALL
  SELECT 'store_activated' AS kind FROM (SELECT a."Action", a."ActorUserId", a."Reason", a."TenantId" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" AND a."TargetId" = CAST(c."Id" AS text) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '12 hours') AS a WHERE a."Action" = 'CONNECTION_ACTIVATED'
  UNION ALL
  SELECT 'store_deactivated' AS kind FROM (SELECT a."Action", a."ActorUserId", a."Reason", a."TenantId" FROM ops.audit_logs a JOIN integration.platform_connections c ON c."TenantId" = a."TenantId" AND a."TargetId" = CAST(c."Id" AS text) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND a."CreatedAt" > now() - interval '12 hours') AS a WHERE a."Action" = 'CONNECTION_DEACTIVATED'
  UNION ALL
  SELECT 'minutes_since_writes_closed' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(a."CreatedAt") FROM ops.audit_logs a WHERE a."TenantId" = c."TenantId" AND a."TargetId" = CAST(c."Id" AS text) AND a."Reason" LIKE '%dış yazma açık → kapalı%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'minutes_since_writes_opened' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(a."CreatedAt") FROM ops.audit_logs a WHERE a."TenantId" = c."TenantId" AND a."TargetId" = CAST(c."Id" AS text) AND a."Reason" LIKE '%dış yazma kapalı → açık%')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'minutes_since_bulk_field' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - (SELECT max(a."CreatedAt") FROM ops.audit_logs a WHERE a."TenantId" = c."TenantId" AND a."Action" = 'PRODUCT_BULK_FIELD_SET')) / 60 AS integer)))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'sessions_seen' AS kind FROM (SELECT x."UserId" FROM iam.user_sessions x JOIN integration.platform_connections c ON c."TenantId" = x."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND x."LastSeenAt" > now() - interval '9 hours') AS x
  UNION ALL
  SELECT 'sessions_people' AS kind FROM (SELECT DISTINCT x."UserId" FROM (SELECT x."UserId" FROM iam.user_sessions x JOIN integration.platform_connections c ON c."TenantId" = x."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND x."LastSeenAt" > now() - interval '9 hours') AS x) AS once
  UNION ALL
  SELECT 'sessions_by_owner_workspace_member' AS kind FROM (SELECT x."UserId" FROM iam.user_sessions x JOIN integration.platform_connections c ON c."TenantId" = x."TenantId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND x."LastSeenAt" > now() - interval '9 hours') AS x JOIN iam.tenant_memberships m ON m."UserId" = x."UserId" AND m."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner')
) AS found;
