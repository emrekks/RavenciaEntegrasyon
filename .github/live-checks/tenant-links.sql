-- Live check (live-check.yml preset sql): rows whose job, notice, phone, tariff row, store or file belongs to another tenant, counts only.
-- Every number must be 0 before the foreign keys carry the tenant.
SELECT
  count(*) FILTER (WHERE link = 'job_attempts_job_id') AS job_attempts_job_id,
  count(*) FILTER (WHERE link = 'job_variant_results_job_id') AS job_variant_results_job_id,
  count(*) FILTER (WHERE link = 'job_read_summaries_job_id') AS job_read_summaries_job_id,
  count(*) FILTER (WHERE link = 'job_acknowledgements_job_id') AS job_acknowledgements_job_id,
  count(*) FILTER (WHERE link = 'panel_notification_user_states_notification_id') AS panel_notification_user_states_notification_id,
  count(*) FILTER (WHERE link = 'push_claims_notification_id') AS push_claims_notification_id,
  count(*) FILTER (WHERE link = 'push_deliveries_notification_id') AS push_deliveries_notification_id,
  count(*) FILTER (WHERE link = 'push_deliveries_device_id') AS push_deliveries_device_id,
  count(*) FILTER (WHERE link = 'commission_tariff_picks_row_id') AS commission_tariff_picks_row_id,
  count(*) FILTER (WHERE link = 'reconciliation_catches_connection_id') AS reconciliation_catches_connection_id,
  count(*) FILTER (WHERE link = 'product_media_file_asset_id') AS product_media_file_asset_id,
  count(*) FILTER (WHERE link = 'product_size_charts_file_asset_id') AS product_size_charts_file_asset_id,
  count(*) FILTER (WHERE link = 'product_size_charts_last_generated_asset_id') AS product_size_charts_last_generated_asset_id,
  count(*) FILTER (WHERE link = 'product_model_size_charts_file_asset_id') AS product_model_size_charts_file_asset_id,
  count(*) FILTER (WHERE link = 'shipment_documents_file_asset_id') AS shipment_documents_file_asset_id,
  count(*) FILTER (WHERE link = 'return_evidence_file_asset_id') AS return_evidence_file_asset_id
FROM (
  SELECT 'job_attempts_job_id' AS link FROM integration.job_attempts child JOIN integration.jobs parent ON parent."Id" = child."JobId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'job_variant_results_job_id' AS link FROM integration.job_variant_results child JOIN integration.jobs parent ON parent."Id" = child."JobId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'job_read_summaries_job_id' AS link FROM integration.job_read_summaries child JOIN integration.jobs parent ON parent."Id" = child."JobId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'job_acknowledgements_job_id' AS link FROM integration.job_acknowledgements child JOIN integration.jobs parent ON parent."Id" = child."JobId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'panel_notification_user_states_notification_id' AS link FROM ops.panel_notification_user_states child JOIN ops.panel_notifications parent ON parent."Id" = child."NotificationId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'push_claims_notification_id' AS link FROM ops.push_claims child JOIN ops.panel_notifications parent ON parent."Id" = child."NotificationId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'push_deliveries_notification_id' AS link FROM ops.push_deliveries child JOIN ops.panel_notifications parent ON parent."Id" = child."NotificationId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'push_deliveries_device_id' AS link FROM ops.push_deliveries child JOIN ops.push_devices parent ON parent."Id" = child."DeviceId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'commission_tariff_picks_row_id' AS link FROM catalog.commission_tariff_picks child JOIN catalog.commission_tariff_rows parent ON parent."Id" = child."RowId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'reconciliation_catches_connection_id' AS link FROM integration.reconciliation_catches child JOIN integration.platform_connections parent ON parent."Id" = child."ConnectionId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'product_media_file_asset_id' AS link FROM catalog.product_media child JOIN ops.file_assets parent ON parent."Id" = child."FileAssetId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'product_size_charts_file_asset_id' AS link FROM catalog.product_size_charts child JOIN ops.file_assets parent ON parent."Id" = child."FileAssetId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'product_size_charts_last_generated_asset_id' AS link FROM catalog.product_size_charts child JOIN ops.file_assets parent ON parent."Id" = child."LastGeneratedAssetId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'product_model_size_charts_file_asset_id' AS link FROM catalog.product_model_size_charts child JOIN ops.file_assets parent ON parent."Id" = child."FileAssetId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'shipment_documents_file_asset_id' AS link FROM sales.shipment_documents child JOIN ops.file_assets parent ON parent."Id" = child."FileAssetId" WHERE parent."TenantId" <> child."TenantId"
  UNION ALL
  SELECT 'return_evidence_file_asset_id' AS link FROM sales.return_evidence child JOIN ops.file_assets parent ON parent."Id" = child."FileAssetId" WHERE parent."TenantId" <> child."TenantId"
) other_tenant;
