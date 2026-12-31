-- Live check (live-check.yml preset sql): a store that a workspace other than the installation's own has just connected: is it connected, do
-- its first reads run, did orders from before the stock was taken in take stock a second time (old_order_lines_deducted_24h stays 0).
-- Every such workspace together. ..._connected, ..._refused_sign_in, ..._other_error, ..._writes_on, ..._products_linked, ..._orders_read,
-- price_stock_sent_24h, unmatched_listings_open and unmatched_sales_open are 1 (there is one) or 0, never how many.
SELECT
  count(*) FILTER (WHERE kind = 'trendyol_connected') AS trendyol_connected,
  count(*) FILTER (WHERE kind = 'trendyol_refused_sign_in') AS trendyol_refused_sign_in,
  count(*) FILTER (WHERE kind = 'trendyol_other_error') AS trendyol_other_error,
  count(*) FILTER (WHERE kind = 'trendyol_writes_on') AS trendyol_writes_on,
  count(*) FILTER (WHERE kind = 'trendyol_reads_done') AS trendyol_reads_done,
  count(*) FILTER (WHERE kind = 'trendyol_reads_never_done') AS trendyol_reads_never_done,
  count(*) FILTER (WHERE kind = 'trendyol_reads_failing') AS trendyol_reads_failing,
  count(*) FILTER (WHERE kind = 'trendyol_products_linked') AS trendyol_products_linked,
  count(*) FILTER (WHERE kind = 'trendyol_orders_read') AS trendyol_orders_read,
  count(*) FILTER (WHERE kind = 'trendyol_failed_runs_24h') AS trendyol_failed_runs_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_connected') AS hepsiburada_connected,
  count(*) FILTER (WHERE kind = 'hepsiburada_refused_sign_in') AS hepsiburada_refused_sign_in,
  count(*) FILTER (WHERE kind = 'hepsiburada_other_error') AS hepsiburada_other_error,
  count(*) FILTER (WHERE kind = 'hepsiburada_writes_on') AS hepsiburada_writes_on,
  count(*) FILTER (WHERE kind = 'hepsiburada_reads_done') AS hepsiburada_reads_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_reads_never_done') AS hepsiburada_reads_never_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_reads_failing') AS hepsiburada_reads_failing,
  count(*) FILTER (WHERE kind = 'hepsiburada_products_linked') AS hepsiburada_products_linked,
  count(*) FILTER (WHERE kind = 'hepsiburada_orders_read') AS hepsiburada_orders_read,
  count(*) FILTER (WHERE kind = 'hepsiburada_failed_runs_24h') AS hepsiburada_failed_runs_24h,
  count(*) FILTER (WHERE kind = 'n11_connected') AS n11_connected,
  count(*) FILTER (WHERE kind = 'n11_refused_sign_in') AS n11_refused_sign_in,
  count(*) FILTER (WHERE kind = 'n11_other_error') AS n11_other_error,
  count(*) FILTER (WHERE kind = 'n11_writes_on') AS n11_writes_on,
  count(*) FILTER (WHERE kind = 'n11_reads_done') AS n11_reads_done,
  count(*) FILTER (WHERE kind = 'n11_reads_never_done') AS n11_reads_never_done,
  count(*) FILTER (WHERE kind = 'n11_reads_failing') AS n11_reads_failing,
  count(*) FILTER (WHERE kind = 'n11_products_linked') AS n11_products_linked,
  count(*) FILTER (WHERE kind = 'n11_orders_read') AS n11_orders_read,
  count(*) FILTER (WHERE kind = 'n11_failed_runs_24h') AS n11_failed_runs_24h,
  count(*) FILTER (WHERE kind = 'jobs_dead_24h') AS jobs_dead_24h,
  count(*) FILTER (WHERE kind = 'jobs_blocked') AS jobs_blocked,
  count(*) FILTER (WHERE kind = 'jobs_manual_review') AS jobs_manual_review,
  count(*) FILTER (WHERE kind = 'jobs_waiting_long') AS jobs_waiting_long,
  count(*) FILTER (WHERE kind = 'stock_below_zero') AS stock_below_zero,
  count(*) FILTER (WHERE kind = 'stock_below_marketplace') AS stock_below_marketplace,
  count(*) FILTER (WHERE kind = 'stock_above_marketplace') AS stock_above_marketplace,
  count(*) FILTER (WHERE kind = 'old_order_lines_deducted_24h') AS old_order_lines_deducted_24h,
  count(*) FILTER (WHERE kind = 'price_stock_refused_24h') AS price_stock_refused_24h,
  count(*) FILTER (WHERE kind = 'price_stock_sent_24h') AS price_stock_sent_24h,
  count(*) FILTER (WHERE kind = 'import_failures_open') AS import_failures_open,
  count(*) FILTER (WHERE kind = 'unmatched_listings_open') AS unmatched_listings_open,
  count(*) FILTER (WHERE kind = 'unmatched_sales_open') AS unmatched_sales_open
FROM (
  SELECT 'trendyol_connected' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND c."Status" IN ('VERIFIED', 'ACTIVE') LIMIT 1) AS once
  UNION ALL
  SELECT 'trendyol_refused_sign_in' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND c."LastErrorClass" = 'Authentication' LIMIT 1) AS once
  UNION ALL
  SELECT 'trendyol_other_error' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND c."LastErrorCode" IS NOT NULL AND c."LastErrorClass" IS DISTINCT FROM 'Authentication' LIMIT 1) AS once
  UNION ALL
  SELECT 'trendyol_writes_on' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND c."SettingsJson" LIKE '%"ExternalWritesEnabled":true%' LIMIT 1) AS once
  UNION ALL
  SELECT 'trendyol_reads_done' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."Enabled" AND r."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'trendyol_reads_never_done' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."Enabled" AND r."LastSuccessAt" IS NULL
  UNION ALL
  SELECT 'trendyol_reads_failing' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."Enabled" AND r."ConsecutiveFailureCount" > 0
  UNION ALL
  SELECT 'trendyol_products_linked' AS kind FROM (SELECT 1 FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' LIMIT 1) AS once
  UNION ALL
  SELECT 'trendyol_orders_read' AS kind FROM (SELECT 1 FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' LIMIT 1) AS once
  UNION ALL
  SELECT 'trendyol_failed_runs_24h' AS kind FROM integration.job_attempts a JOIN integration.jobs j ON j."Id" = a."JobId" JOIN integration.platform_connections c ON c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."PlatformCode" = 'TRENDYOL' AND a."StartedAt" > now() - interval '24 hours' AND a."Succeeded" IS FALSE
  UNION ALL
  SELECT 'hepsiburada_connected' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."Status" IN ('VERIFIED', 'ACTIVE') LIMIT 1) AS once
  UNION ALL
  SELECT 'hepsiburada_refused_sign_in' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."LastErrorClass" = 'Authentication' LIMIT 1) AS once
  UNION ALL
  SELECT 'hepsiburada_other_error' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."LastErrorCode" IS NOT NULL AND c."LastErrorClass" IS DISTINCT FROM 'Authentication' LIMIT 1) AS once
  UNION ALL
  SELECT 'hepsiburada_writes_on' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."SettingsJson" LIKE '%"ExternalWritesEnabled":true%' LIMIT 1) AS once
  UNION ALL
  SELECT 'hepsiburada_reads_done' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."Enabled" AND r."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'hepsiburada_reads_never_done' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."Enabled" AND r."LastSuccessAt" IS NULL
  UNION ALL
  SELECT 'hepsiburada_reads_failing' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."Enabled" AND r."ConsecutiveFailureCount" > 0
  UNION ALL
  SELECT 'hepsiburada_products_linked' AS kind FROM (SELECT 1 FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' LIMIT 1) AS once
  UNION ALL
  SELECT 'hepsiburada_orders_read' AS kind FROM (SELECT 1 FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' LIMIT 1) AS once
  UNION ALL
  SELECT 'hepsiburada_failed_runs_24h' AS kind FROM integration.job_attempts a JOIN integration.jobs j ON j."Id" = a."JobId" JOIN integration.platform_connections c ON c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."PlatformCode" = 'HEPSIBURADA' AND a."StartedAt" > now() - interval '24 hours' AND a."Succeeded" IS FALSE
  UNION ALL
  SELECT 'n11_connected' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND c."Status" IN ('VERIFIED', 'ACTIVE') LIMIT 1) AS once
  UNION ALL
  SELECT 'n11_refused_sign_in' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND c."LastErrorClass" = 'Authentication' LIMIT 1) AS once
  UNION ALL
  SELECT 'n11_other_error' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND c."LastErrorCode" IS NOT NULL AND c."LastErrorClass" IS DISTINCT FROM 'Authentication' LIMIT 1) AS once
  UNION ALL
  SELECT 'n11_writes_on' AS kind FROM (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND c."SettingsJson" LIKE '%"ExternalWritesEnabled":true%' LIMIT 1) AS once
  UNION ALL
  SELECT 'n11_reads_done' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."Enabled" AND r."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'n11_reads_never_done' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."Enabled" AND r."LastSuccessAt" IS NULL
  UNION ALL
  SELECT 'n11_reads_failing' AS kind FROM integration.platform_connections c JOIN integration.connection_sync_policies p ON p."TenantId" = c."TenantId" AND p."ConnectionId" = c."Id" LEFT JOIN integration.sync_cursors r ON r."TenantId" = c."TenantId" AND r."ConnectionId" = c."Id" AND r."ResourceType" = CASE p."ResourceType" WHEN 'ORDERS' THEN 'ORDERS_HOT' WHEN 'ORDER_RECOVERY' THEN 'ORDERS_RECOVERY' WHEN 'STOCK_RECONCILE_SHORT' THEN 'STOCK_RECONCILIATION' ELSE p."ResourceType" END WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."Enabled" AND r."ConsecutiveFailureCount" > 0
  UNION ALL
  SELECT 'n11_products_linked' AS kind FROM (SELECT 1 FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' LIMIT 1) AS once
  UNION ALL
  SELECT 'n11_orders_read' AS kind FROM (SELECT 1 FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' LIMIT 1) AS once
  UNION ALL
  SELECT 'n11_failed_runs_24h' AS kind FROM integration.job_attempts a JOIN integration.jobs j ON j."Id" = a."JobId" JOIN integration.platform_connections c ON c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."PlatformCode" = 'N11' AND a."StartedAt" > now() - interval '24 hours' AND a."Succeeded" IS FALSE
  UNION ALL
  SELECT 'jobs_dead_24h' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'DEAD' AND j."CompletedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'jobs_blocked' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'BLOCKED'
  UNION ALL
  SELECT 'jobs_manual_review' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'MANUAL_REVIEW'
  UNION ALL
  SELECT 'jobs_waiting_long' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'PENDING' AND j."AvailableAt" < now() - interval '60 minutes'
  UNION ALL
  SELECT 'stock_below_zero' AS kind FROM inventory.inventory_items i WHERE i."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."OnHand" < 0
  UNION ALL
  SELECT 'stock_below_marketplace' AS kind FROM inventory.inventory_items i WHERE i."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."OnHand" < i."ObservedRemoteQuantity"
  UNION ALL
  SELECT 'stock_above_marketplace' AS kind FROM inventory.inventory_items i WHERE i."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."OnHand" > i."ObservedRemoteQuantity"
  UNION ALL
  SELECT 'old_order_lines_deducted_24h' AS kind FROM inventory.stock_ledger_entries e JOIN sales.order_lines l ON l."TenantId" = e."TenantId" AND CAST(l."Id" AS text) = e."SourceId" JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" WHERE e."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND e."MovementType" = 'ORDER_RECEIVED' AND e."QuantityDelta" < 0 AND e."RecordedAt" > now() - interval '24 hours' AND o."OrderedAt" < (SELECT min(f."RecordedAt") FROM inventory.stock_ledger_entries f WHERE f."TenantId" = e."TenantId" AND f."InventoryItemId" = e."InventoryItemId" AND f."MovementType" IN ('IMPORT_OPENING', 'IMPORT_OPENING_EMPTY'))
  UNION ALL
  SELECT 'price_stock_refused_24h' AS kind FROM integration.price_stock_send_log l WHERE l."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND l."CreatedAt" > now() - interval '24 hours' AND l."Result" IN ('REJECTED', 'FAILED')
  UNION ALL
  SELECT 'price_stock_sent_24h' AS kind FROM (SELECT 1 FROM integration.price_stock_send_log l WHERE l."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND l."CreatedAt" > now() - interval '24 hours' AND l."Result" IN ('SUBMITTED', 'APPLIED', 'UNCHANGED') LIMIT 1) AS once
  UNION ALL
  SELECT 'import_failures_open' AS kind FROM ops.operational_issues o WHERE o."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_IMPORT_FAILED'
  UNION ALL
  SELECT 'unmatched_listings_open' AS kind FROM (SELECT 1 FROM ops.operational_issues o WHERE o."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' LIMIT 1) AS once
  UNION ALL
  SELECT 'unmatched_sales_open' AS kind FROM (SELECT 1 FROM ops.operational_issues o WHERE o."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."Status" <> 'Resolved' AND o."Code" = 'ORDER_LINE_UNMATCHED' LIMIT 1) AS once
) AS seen;
