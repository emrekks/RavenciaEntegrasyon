-- Live check (live-check.yml preset sql): did a release disturb the installation's own shop. Read before and after a release and compared:
-- stores, switches and typed figures must stay as they were; late reads, stuck or dead jobs and refused sends must not grow.
-- orders_read_on_time is the number of stores whose new orders were read in the last 15 minutes: it falls when the check itself stops seeing them.
-- price_stock_sent_3h and card_web_color_written_3h are 1 (something was) or 0. other_...: every other workspace together.
SELECT
  count(*) FILTER (WHERE kind = 'stores') AS stores,
  count(*) FILTER (WHERE kind = 'stores_not_active') AS stores_not_active,
  count(*) FILTER (WHERE kind = 'writes_on') AS writes_on,
  count(*) FILTER (WHERE kind = 'invoicing_off') AS invoicing_off,
  count(*) FILTER (WHERE kind = 'invoice_tracking_off') AS invoice_tracking_off,
  count(*) FILTER (WHERE kind = 'invoice_auto_submit') AS invoice_auto_submit,
  count(*) FILTER (WHERE kind = 'typed_cost_figures') AS typed_cost_figures,
  count(*) FILTER (WHERE kind = 'orders_read_late') AS orders_read_late,
  count(*) FILTER (WHERE kind = 'orders_read_on_time') AS orders_read_on_time,
  count(*) FILTER (WHERE kind = 'returns_read_late') AS returns_read_late,
  count(*) FILTER (WHERE kind = 'questions_read_late') AS questions_read_late,
  count(*) FILTER (WHERE kind = 'reads_failing') AS reads_failing,
  count(*) FILTER (WHERE kind = 'jobs_blocked') AS jobs_blocked,
  count(*) FILTER (WHERE kind = 'jobs_manual_review') AS jobs_manual_review,
  count(*) FILTER (WHERE kind = 'jobs_waiting_long') AS jobs_waiting_long,
  count(*) FILTER (WHERE kind = 'jobs_dead_1h') AS jobs_dead_1h,
  count(*) FILTER (WHERE kind = 'jobs_dead_24h') AS jobs_dead_24h,
  count(*) FILTER (WHERE kind = 'price_stock_refused_3h') AS price_stock_refused_3h,
  count(*) FILTER (WHERE kind = 'price_stock_sent_3h') AS price_stock_sent_3h,
  count(*) FILTER (WHERE kind = 'invoice_trouble_3h') AS invoice_trouble_3h,
  count(*) FILTER (WHERE kind = 'card_web_color_written_3h') AS card_web_color_written_3h,
  count(*) FILTER (WHERE kind = 'write_switch_changed_3h') AS write_switch_changed_3h,
  count(*) FILTER (WHERE kind = 'web_color_warnings_open') AS web_color_warnings_open,
  count(*) FILTER (WHERE kind = 'other_web_color_warnings_open') AS other_web_color_warnings_open,
  count(*) FILTER (WHERE kind = 'unmatched_listings_open') AS unmatched_listings_open
FROM (
  SELECT 'stores' AS kind FROM integration.platform_connections c WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED'
  UNION ALL
  SELECT 'stores_not_active' AS kind FROM integration.platform_connections c WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."Status" <> 'ACTIVE'
  UNION ALL
  SELECT 'writes_on' AS kind FROM integration.platform_connections c WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."SettingsJson" LIKE '%"ExternalWritesEnabled":true%'
  UNION ALL
  SELECT 'invoicing_off' AS kind FROM integration.platform_connections c WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."SettingsJson" LIKE '%"InvoiceCreationEnabled":false%'
  UNION ALL
  SELECT 'invoice_tracking_off' AS kind FROM integration.platform_connections c WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."SettingsJson" LIKE '%"InvoiceTrackingEnabled":false%'
  UNION ALL
  SELECT 'invoice_auto_submit' AS kind FROM billing.invoice_policies i WHERE i."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."AutoSubmit"
  UNION ALL
  SELECT 'typed_cost_figures' AS kind FROM integration.store_cost_figures f WHERE f."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner')
  UNION ALL
  SELECT 'orders_read_late' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND p."Enabled" AND p."ResourceType" = 'ORDERS' AND r."LastSuccessAt" < now() - interval '15 minutes'
  UNION ALL
  SELECT 'orders_read_on_time' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND p."Enabled" AND p."ResourceType" = 'ORDERS' AND r."LastSuccessAt" >= now() - interval '15 minutes'
  UNION ALL
  SELECT 'returns_read_late' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND p."Enabled" AND p."ResourceType" = 'RETURNS' AND r."LastSuccessAt" < now() - interval '60 minutes'
  UNION ALL
  SELECT 'questions_read_late' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND p."Enabled" AND p."ResourceType" = 'QUESTIONS' AND r."LastSuccessAt" < now() - interval '30 minutes'
  UNION ALL
  SELECT 'reads_failing' AS kind FROM integration.platform_connections c JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" WHERE c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND r."ConsecutiveFailureCount" >= 3
  UNION ALL
  SELECT 'jobs_blocked' AS kind FROM integration.jobs j WHERE j."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'BLOCKED'
  UNION ALL
  SELECT 'jobs_manual_review' AS kind FROM integration.jobs j WHERE j."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'MANUAL_REVIEW'
  UNION ALL
  SELECT 'jobs_waiting_long' AS kind FROM integration.jobs j WHERE j."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'PENDING' AND j."AvailableAt" < now() - interval '30 minutes'
  UNION ALL
  SELECT 'jobs_dead_1h' AS kind FROM integration.jobs j WHERE j."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'DEAD' AND j."CompletedAt" > now() - interval '1 hour'
  UNION ALL
  SELECT 'jobs_dead_24h' AS kind FROM integration.jobs j WHERE j."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'DEAD' AND j."CompletedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'price_stock_refused_3h' AS kind FROM integration.price_stock_send_log l WHERE l."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND l."CreatedAt" > now() - interval '3 hours' AND l."Result" IN ('REJECTED', 'FAILED')
  UNION ALL
  SELECT 'price_stock_sent_3h' AS kind FROM (SELECT 1 FROM integration.price_stock_send_log l WHERE l."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND l."CreatedAt" > now() - interval '3 hours' AND l."Result" IN ('SUBMITTED', 'APPLIED', 'UNCHANGED') LIMIT 1) AS once
  UNION ALL
  SELECT 'invoice_trouble_3h' AS kind FROM billing.invoices v WHERE v."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND v."UpdatedAt" > now() - interval '3 hours' AND v."Status" IN ('ValidationFailed', 'UnknownResult', 'Rejected', 'MarketplaceFailed')
  UNION ALL
  SELECT 'card_web_color_written_3h' AS kind FROM (SELECT 1 FROM catalog.products d WHERE d."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND d."TrendyolWebColorValueId" IS NOT NULL AND d."UpdatedAt" > now() - interval '3 hours' LIMIT 1) AS once
  UNION ALL
  SELECT 'write_switch_changed_3h' AS kind FROM ops.audit_logs a WHERE a."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND a."CreatedAt" > now() - interval '3 hours' AND a."Action" IN ('EXTERNAL_WRITE_POLICY_SWITCHED', 'AUTOMATIC_PRICE_STOCK_WRITES_STOPPED')
  UNION ALL
  SELECT 'web_color_warnings_open' AS kind FROM ops.operational_issues o WHERE o."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."Status" <> 'Resolved' AND o."Code" LIKE 'PRODUCT_WEBCOLOR_%'
  UNION ALL
  SELECT 'other_web_color_warnings_open' AS kind FROM ops.operational_issues o WHERE o."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."Status" <> 'Resolved' AND o."Code" LIKE 'PRODUCT_WEBCOLOR_%'
  UNION ALL
  SELECT 'unmatched_listings_open' AS kind FROM ops.operational_issues o WHERE o."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED'
) AS seen;
