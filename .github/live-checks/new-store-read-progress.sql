-- Live check (live-check.yml preset sql): where the first reads of a Hepsiburada or n11 store that a workspace other than the installation's
-- own connected stand: the reads that opened with it, what waits for them, how many of its days are read, and its orders and packages with
-- and without a cargo firm, tracking number or barcode. Counts of every such workspace together; minutes and days are counted one by one.
SELECT
  count(*) FILTER (WHERE kind = 'hepsiburada_activated') AS hepsiburada_activated,
  count(*) FILTER (WHERE kind = 'hepsiburada_tested_only') AS hepsiburada_tested_only,
  count(*) FILTER (WHERE kind = 'hepsiburada_minutes_since_first_job') AS hepsiburada_minutes_since_first_job,
  count(*) FILTER (WHERE kind = 'hepsiburada_minutes_since_last_job_end') AS hepsiburada_minutes_since_last_job_end,
  count(*) FILTER (WHERE kind = 'hepsiburada_first_orders_open') AS hepsiburada_first_orders_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_first_orders_done') AS hepsiburada_first_orders_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_first_categories_open') AS hepsiburada_first_categories_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_first_categories_done') AS hepsiburada_first_categories_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_first_returns_open') AS hepsiburada_first_returns_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_first_returns_done') AS hepsiburada_first_returns_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_orders_open') AS hepsiburada_orders_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_orders_done') AS hepsiburada_orders_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_order_history_open') AS hepsiburada_order_history_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_order_history_done') AS hepsiburada_order_history_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_lists_open') AS hepsiburada_lists_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_lists_done') AS hepsiburada_lists_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_returns_open') AS hepsiburada_returns_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_returns_done') AS hepsiburada_returns_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_products_open') AS hepsiburada_products_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_products_done') AS hepsiburada_products_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_open_waits_for_first_read') AS hepsiburada_open_waits_for_first_read,
  count(*) FILTER (WHERE kind = 'hepsiburada_open_waits_for_requests') AS hepsiburada_open_waits_for_requests,
  count(*) FILTER (WHERE kind = 'hepsiburada_orders_read_once') AS hepsiburada_orders_read_once,
  count(*) FILTER (WHERE kind = 'hepsiburada_orders_days_read') AS hepsiburada_orders_days_read,
  count(*) FILTER (WHERE kind = 'hepsiburada_order_history_read_once') AS hepsiburada_order_history_read_once,
  count(*) FILTER (WHERE kind = 'hepsiburada_order_history_days_read') AS hepsiburada_order_history_days_read,
  count(*) FILTER (WHERE kind = 'hepsiburada_packages_read_once') AS hepsiburada_packages_read_once,
  count(*) FILTER (WHERE kind = 'hepsiburada_packages_days_read') AS hepsiburada_packages_days_read,
  count(*) FILTER (WHERE kind = 'hepsiburada_returns_read_once') AS hepsiburada_returns_read_once,
  count(*) FILTER (WHERE kind = 'hepsiburada_all_orders') AS hepsiburada_all_orders,
  count(*) FILTER (WHERE kind = 'hepsiburada_ordered_24h') AS hepsiburada_ordered_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_ordered_3d') AS hepsiburada_ordered_3d,
  count(*) FILTER (WHERE kind = 'hepsiburada_state_new') AS hepsiburada_state_new,
  count(*) FILTER (WHERE kind = 'hepsiburada_state_created') AS hepsiburada_state_created,
  count(*) FILTER (WHERE kind = 'hepsiburada_state_processing') AS hepsiburada_state_processing,
  count(*) FILTER (WHERE kind = 'hepsiburada_state_shipped') AS hepsiburada_state_shipped,
  count(*) FILTER (WHERE kind = 'hepsiburada_state_delivered') AS hepsiburada_state_delivered,
  count(*) FILTER (WHERE kind = 'hepsiburada_state_manual_review') AS hepsiburada_state_manual_review,
  count(*) FILTER (WHERE kind = 'hepsiburada_state_cancelled') AS hepsiburada_state_cancelled,
  count(*) FILTER (WHERE kind = 'hepsiburada_no_package') AS hepsiburada_no_package,
  count(*) FILTER (WHERE kind = 'hepsiburada_packages') AS hepsiburada_packages,
  count(*) FILTER (WHERE kind = 'hepsiburada_packages_open') AS hepsiburada_packages_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_packages_no_cargo_firm') AS hepsiburada_packages_no_cargo_firm,
  count(*) FILTER (WHERE kind = 'hepsiburada_packages_no_tracking') AS hepsiburada_packages_no_tracking,
  count(*) FILTER (WHERE kind = 'hepsiburada_packages_no_barcode') AS hepsiburada_packages_no_barcode,
  count(*) FILTER (WHERE kind = 'n11_activated') AS n11_activated,
  count(*) FILTER (WHERE kind = 'n11_tested_only') AS n11_tested_only,
  count(*) FILTER (WHERE kind = 'n11_minutes_since_first_job') AS n11_minutes_since_first_job,
  count(*) FILTER (WHERE kind = 'n11_minutes_since_last_job_end') AS n11_minutes_since_last_job_end,
  count(*) FILTER (WHERE kind = 'n11_first_orders_open') AS n11_first_orders_open,
  count(*) FILTER (WHERE kind = 'n11_first_orders_done') AS n11_first_orders_done,
  count(*) FILTER (WHERE kind = 'n11_first_categories_open') AS n11_first_categories_open,
  count(*) FILTER (WHERE kind = 'n11_first_categories_done') AS n11_first_categories_done,
  count(*) FILTER (WHERE kind = 'n11_first_returns_open') AS n11_first_returns_open,
  count(*) FILTER (WHERE kind = 'n11_first_returns_done') AS n11_first_returns_done,
  count(*) FILTER (WHERE kind = 'n11_orders_open') AS n11_orders_open,
  count(*) FILTER (WHERE kind = 'n11_orders_done') AS n11_orders_done,
  count(*) FILTER (WHERE kind = 'n11_order_history_open') AS n11_order_history_open,
  count(*) FILTER (WHERE kind = 'n11_order_history_done') AS n11_order_history_done,
  count(*) FILTER (WHERE kind = 'n11_lists_open') AS n11_lists_open,
  count(*) FILTER (WHERE kind = 'n11_lists_done') AS n11_lists_done,
  count(*) FILTER (WHERE kind = 'n11_returns_open') AS n11_returns_open,
  count(*) FILTER (WHERE kind = 'n11_returns_done') AS n11_returns_done,
  count(*) FILTER (WHERE kind = 'n11_products_open') AS n11_products_open,
  count(*) FILTER (WHERE kind = 'n11_products_done') AS n11_products_done,
  count(*) FILTER (WHERE kind = 'n11_open_waits_for_first_read') AS n11_open_waits_for_first_read,
  count(*) FILTER (WHERE kind = 'n11_open_waits_for_requests') AS n11_open_waits_for_requests,
  count(*) FILTER (WHERE kind = 'n11_orders_read_once') AS n11_orders_read_once,
  count(*) FILTER (WHERE kind = 'n11_order_history_read_once') AS n11_order_history_read_once,
  count(*) FILTER (WHERE kind = 'n11_packages_read_once') AS n11_packages_read_once,
  count(*) FILTER (WHERE kind = 'n11_returns_read_once') AS n11_returns_read_once,
  count(*) FILTER (WHERE kind = 'n11_all_orders') AS n11_all_orders,
  count(*) FILTER (WHERE kind = 'n11_ordered_24h') AS n11_ordered_24h,
  count(*) FILTER (WHERE kind = 'n11_ordered_3d') AS n11_ordered_3d,
  count(*) FILTER (WHERE kind = 'n11_state_new') AS n11_state_new,
  count(*) FILTER (WHERE kind = 'n11_state_created') AS n11_state_created,
  count(*) FILTER (WHERE kind = 'n11_state_processing') AS n11_state_processing,
  count(*) FILTER (WHERE kind = 'n11_state_shipped') AS n11_state_shipped,
  count(*) FILTER (WHERE kind = 'n11_state_delivered') AS n11_state_delivered,
  count(*) FILTER (WHERE kind = 'n11_state_manual_review') AS n11_state_manual_review,
  count(*) FILTER (WHERE kind = 'n11_state_cancelled') AS n11_state_cancelled,
  count(*) FILTER (WHERE kind = 'n11_no_package') AS n11_no_package,
  count(*) FILTER (WHERE kind = 'n11_packages') AS n11_packages,
  count(*) FILTER (WHERE kind = 'n11_packages_open') AS n11_packages_open,
  count(*) FILTER (WHERE kind = 'n11_packages_no_cargo_firm') AS n11_packages_no_cargo_firm,
  count(*) FILTER (WHERE kind = 'n11_packages_no_tracking') AS n11_packages_no_tracking,
  count(*) FILTER (WHERE kind = 'n11_packages_no_barcode') AS n11_packages_no_barcode
FROM (
  SELECT 'hepsiburada_activated' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."Status" = 'ACTIVE'
  UNION ALL
  SELECT 'hepsiburada_tested_only' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND c."Status" = 'VERIFIED'
  UNION ALL
  SELECT 'hepsiburada_minutes_since_first_job' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - min(j."CreatedAt")) / 60 AS integer) FROM integration.jobs j WHERE j."ConnectionId" = c."Id"))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'hepsiburada_minutes_since_last_job_end' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - max(j."CompletedAt")) / 60 AS integer) FROM integration.jobs j WHERE j."ConnectionId" = c."Id"))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'hepsiburada_first_orders_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:orders' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_first_orders_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:orders' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_first_categories_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:categories' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_first_categories_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:categories' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_first_returns_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:returns' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_first_returns_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:returns' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_orders_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%ORDER_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_orders_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%ORDER_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_order_history_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%ORDER_RECOVERY_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_order_history_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%ORDER_RECOVERY_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_lists_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%REFERENCE_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_lists_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%REFERENCE_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_returns_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%RETURN_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_returns_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%RETURN_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_products_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_products_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_open_waits_for_first_read' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED') AND j."LastErrorCode" = 'INITIAL_SYNC_PENDING'
  UNION ALL
  SELECT 'hepsiburada_open_waits_for_requests' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED') AND j."LastErrorCode" LIKE '%QUOTA%'
  UNION ALL
  SELECT 'hepsiburada_orders_read_once' AS kind FROM integration.sync_cursors s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND s."ResourceType" = 'ORDERS_HOT' AND s."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'hepsiburada_orders_days_read' AS kind FROM integration.sync_cursors s CROSS JOIN LATERAL generate_series(1, CAST(substring(s."OpaqueCursor" from '"WindowIndex":([0-9]+)') AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND s."ResourceType" = 'ORDERS_HOT'
  UNION ALL
  SELECT 'hepsiburada_order_history_read_once' AS kind FROM integration.sync_cursors s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND s."ResourceType" = 'ORDERS_RECOVERY' AND s."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'hepsiburada_order_history_days_read' AS kind FROM integration.sync_cursors s CROSS JOIN LATERAL generate_series(1, CAST(substring(s."OpaqueCursor" from '"WindowIndex":([0-9]+)') AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND s."ResourceType" = 'ORDERS_RECOVERY'
  UNION ALL
  SELECT 'hepsiburada_packages_read_once' AS kind FROM integration.sync_cursors s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND s."ResourceType" = 'PACKAGES' AND s."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'hepsiburada_packages_days_read' AS kind FROM integration.sync_cursors s CROSS JOIN LATERAL generate_series(1, CAST(substring(s."OpaqueCursor" from '"WindowIndex":([0-9]+)') AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND s."ResourceType" = 'PACKAGES'
  UNION ALL
  SELECT 'hepsiburada_returns_read_once' AS kind FROM integration.sync_cursors s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND s."ResourceType" = 'RETURNS' AND s."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'hepsiburada_all_orders' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'hepsiburada_ordered_24h' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."OrderedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'hepsiburada_ordered_3d' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."OrderedAt" > now() - interval '3 days'
  UNION ALL
  SELECT 'hepsiburada_state_new' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."DerivedStatus" = 'NEW'
  UNION ALL
  SELECT 'hepsiburada_state_created' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."DerivedStatus" = 'CREATED'
  UNION ALL
  SELECT 'hepsiburada_state_processing' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."DerivedStatus" = 'PROCESSING'
  UNION ALL
  SELECT 'hepsiburada_state_shipped' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."DerivedStatus" = 'SHIPPED'
  UNION ALL
  SELECT 'hepsiburada_state_delivered' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."DerivedStatus" = 'DELIVERED'
  UNION ALL
  SELECT 'hepsiburada_state_manual_review' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."DerivedStatus" = 'MANUAL_REVIEW'
  UNION ALL
  SELECT 'hepsiburada_state_cancelled' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."DerivedStatus" = 'CANCELLED'
  UNION ALL
  SELECT 'hepsiburada_no_package' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND NOT EXISTS (SELECT 1 FROM sales.shipment_packages p WHERE p."TenantId" = o."TenantId" AND p."OrderId" = o."Id")
  UNION ALL
  SELECT 'hepsiburada_packages' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'hepsiburada_packages_open' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."Status" NOT IN ('Shipped', 'Delivered', 'Cancelled', 'Returned', 'Undelivered')
  UNION ALL
  SELECT 'hepsiburada_packages_no_cargo_firm' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND coalesce(p."CargoProviderExternalId", '') = ''
  UNION ALL
  SELECT 'hepsiburada_packages_no_tracking' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND coalesce(p."CargoTrackingNumber", '') = ''
  UNION ALL
  SELECT 'hepsiburada_packages_no_barcode' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND coalesce(p."CargoBarcode", '') = ''
  UNION ALL
  SELECT 'n11_activated' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND c."Status" = 'ACTIVE'
  UNION ALL
  SELECT 'n11_tested_only' AS kind FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND c."Status" = 'VERIFIED'
  UNION ALL
  SELECT 'n11_minutes_since_first_job' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - min(j."CreatedAt")) / 60 AS integer) FROM integration.jobs j WHERE j."ConnectionId" = c."Id"))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11'
  UNION ALL
  SELECT 'n11_minutes_since_last_job_end' AS kind FROM integration.platform_connections c CROSS JOIN LATERAL generate_series(1, least(3000, (SELECT CAST(extract(epoch FROM now() - max(j."CompletedAt")) / 60 AS integer) FROM integration.jobs j WHERE j."ConnectionId" = c."Id"))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11'
  UNION ALL
  SELECT 'n11_first_orders_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:orders' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_first_orders_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:orders' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_first_categories_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:categories' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_first_categories_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:categories' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_first_returns_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:returns' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_first_returns_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND (j."JobDedupKey" LIKE 'activation-bootstrap:%' OR j."JobDedupKey" LIKE 'manual-initial-sync:%') AND j."JobDedupKey" LIKE '%:returns' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_orders_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%ORDER_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_orders_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%ORDER_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_order_history_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%ORDER_RECOVERY_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_order_history_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%ORDER_RECOVERY_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_lists_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%REFERENCE_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_lists_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%REFERENCE_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_returns_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%RETURN_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_returns_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%RETURN_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_products_open' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_products_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_open_waits_for_first_read' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED') AND j."LastErrorCode" = 'INITIAL_SYNC_PENDING'
  UNION ALL
  SELECT 'n11_open_waits_for_requests' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED') AND j."LastErrorCode" LIKE '%QUOTA%'
  UNION ALL
  SELECT 'n11_orders_read_once' AS kind FROM integration.sync_cursors s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND s."ResourceType" = 'ORDERS_HOT' AND s."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'n11_order_history_read_once' AS kind FROM integration.sync_cursors s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND s."ResourceType" = 'ORDERS_RECOVERY' AND s."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'n11_packages_read_once' AS kind FROM integration.sync_cursors s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND s."ResourceType" = 'PACKAGES' AND s."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'n11_returns_read_once' AS kind FROM integration.sync_cursors s JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND s."ResourceType" = 'RETURNS' AND s."LastSuccessAt" IS NOT NULL
  UNION ALL
  SELECT 'n11_all_orders' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11'
  UNION ALL
  SELECT 'n11_ordered_24h' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."OrderedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'n11_ordered_3d' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."OrderedAt" > now() - interval '3 days'
  UNION ALL
  SELECT 'n11_state_new' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."DerivedStatus" = 'NEW'
  UNION ALL
  SELECT 'n11_state_created' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."DerivedStatus" = 'CREATED'
  UNION ALL
  SELECT 'n11_state_processing' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."DerivedStatus" = 'PROCESSING'
  UNION ALL
  SELECT 'n11_state_shipped' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."DerivedStatus" = 'SHIPPED'
  UNION ALL
  SELECT 'n11_state_delivered' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."DerivedStatus" = 'DELIVERED'
  UNION ALL
  SELECT 'n11_state_manual_review' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."DerivedStatus" = 'MANUAL_REVIEW'
  UNION ALL
  SELECT 'n11_state_cancelled' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."DerivedStatus" = 'CANCELLED'
  UNION ALL
  SELECT 'n11_no_package' AS kind FROM sales.orders o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND NOT EXISTS (SELECT 1 FROM sales.shipment_packages p WHERE p."TenantId" = o."TenantId" AND p."OrderId" = o."Id")
  UNION ALL
  SELECT 'n11_packages' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11'
  UNION ALL
  SELECT 'n11_packages_open' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."Status" NOT IN ('Shipped', 'Delivered', 'Cancelled', 'Returned', 'Undelivered')
  UNION ALL
  SELECT 'n11_packages_no_cargo_firm' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND coalesce(p."CargoProviderExternalId", '') = ''
  UNION ALL
  SELECT 'n11_packages_no_tracking' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND coalesce(p."CargoTrackingNumber", '') = ''
  UNION ALL
  SELECT 'n11_packages_no_barcode' AS kind FROM sales.shipment_packages p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND coalesce(p."CargoBarcode", '') = ''
) AS seen;
