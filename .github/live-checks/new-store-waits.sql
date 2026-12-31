-- Live check (live-check.yml preset sql): what the jobs of the workspaces other than the installation's own do now: which kinds run and wait, how
-- many of their long jobs run, how long the longest has run, and why a new store's first order read waits. Counts of all of them together;
-- minutes are counted one by one.
SELECT
  count(*) FILTER (WHERE kind = 'running') AS running,
  count(*) FILTER (WHERE kind = 'waiting') AS waiting,
  count(*) FILTER (WHERE kind = 'waiting_due') AS waiting_due,
  count(*) FILTER (WHERE kind = 'running_pictures') AS running_pictures,
  count(*) FILTER (WHERE kind = 'waiting_pictures') AS waiting_pictures,
  count(*) FILTER (WHERE kind = 'running_lists') AS running_lists,
  count(*) FILTER (WHERE kind = 'waiting_lists') AS waiting_lists,
  count(*) FILTER (WHERE kind = 'running_products') AS running_products,
  count(*) FILTER (WHERE kind = 'waiting_products') AS waiting_products,
  count(*) FILTER (WHERE kind = 'running_product_checks') AS running_product_checks,
  count(*) FILTER (WHERE kind = 'waiting_product_checks') AS waiting_product_checks,
  count(*) FILTER (WHERE kind = 'running_listings') AS running_listings,
  count(*) FILTER (WHERE kind = 'waiting_listings') AS waiting_listings,
  count(*) FILTER (WHERE kind = 'running_orders') AS running_orders,
  count(*) FILTER (WHERE kind = 'waiting_orders') AS waiting_orders,
  count(*) FILTER (WHERE kind = 'running_order_history') AS running_order_history,
  count(*) FILTER (WHERE kind = 'waiting_order_history') AS waiting_order_history,
  count(*) FILTER (WHERE kind = 'running_order_states') AS running_order_states,
  count(*) FILTER (WHERE kind = 'waiting_order_states') AS waiting_order_states,
  count(*) FILTER (WHERE kind = 'running_order_checks') AS running_order_checks,
  count(*) FILTER (WHERE kind = 'waiting_order_checks') AS waiting_order_checks,
  count(*) FILTER (WHERE kind = 'running_returns') AS running_returns,
  count(*) FILTER (WHERE kind = 'waiting_returns') AS waiting_returns,
  count(*) FILTER (WHERE kind = 'running_questions') AS running_questions,
  count(*) FILTER (WHERE kind = 'waiting_questions') AS waiting_questions,
  count(*) FILTER (WHERE kind = 'running_money') AS running_money,
  count(*) FILTER (WHERE kind = 'waiting_money') AS waiting_money,
  count(*) FILTER (WHERE kind = 'running_settlements') AS running_settlements,
  count(*) FILTER (WHERE kind = 'waiting_settlements') AS waiting_settlements,
  count(*) FILTER (WHERE kind = 'running_stock') AS running_stock,
  count(*) FILTER (WHERE kind = 'waiting_stock') AS waiting_stock,
  count(*) FILTER (WHERE kind = 'running_prices') AS running_prices,
  count(*) FILTER (WHERE kind = 'waiting_prices') AS waiting_prices,
  count(*) FILTER (WHERE kind = 'running_invoices') AS running_invoices,
  count(*) FILTER (WHERE kind = 'waiting_invoices') AS waiting_invoices,
  count(*) FILTER (WHERE kind = 'running_comparison') AS running_comparison,
  count(*) FILTER (WHERE kind = 'waiting_comparison') AS waiting_comparison,
  count(*) FILTER (WHERE kind = 'running_notices') AS running_notices,
  count(*) FILTER (WHERE kind = 'waiting_notices') AS waiting_notices,
  count(*) FILTER (WHERE kind = 'running_structure') AS running_structure,
  count(*) FILTER (WHERE kind = 'waiting_structure') AS waiting_structure,
  count(*) FILTER (WHERE kind = 'lane_bulk_running') AS lane_bulk_running,
  count(*) FILTER (WHERE kind = 'lane_catalog_running') AS lane_catalog_running,
  count(*) FILTER (WHERE kind = 'lane_background_running') AS lane_background_running,
  count(*) FILTER (WHERE kind = 'lane_first_reads_running') AS lane_first_reads_running,
  count(*) FILTER (WHERE kind = 'longest_running_minutes') AS longest_running_minutes,
  count(*) FILTER (WHERE kind = 'first_orders_waiting') AS first_orders_waiting,
  count(*) FILTER (WHERE kind = 'first_orders_due') AS first_orders_due,
  count(*) FILTER (WHERE kind = 'first_orders_running') AS first_orders_running,
  count(*) FILTER (WHERE kind = 'first_orders_between_days') AS first_orders_between_days,
  count(*) FILTER (WHERE kind = 'first_orders_no_error') AS first_orders_no_error,
  count(*) FILTER (WHERE kind = 'first_orders_minutes_due') AS first_orders_minutes_due,
  count(*) FILTER (WHERE kind = 'first_orders_parked') AS first_orders_parked,
  count(*) FILTER (WHERE kind = 'stores_backing_off') AS stores_backing_off,
  count(*) FILTER (WHERE kind = 'stores_backing_off_orders') AS stores_backing_off_orders
FROM (
  SELECT 'running' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED'
  UNION ALL
  SELECT 'waiting' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED')
  UNION ALL
  SELECT 'waiting_due' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."AvailableAt" <= now()
  UNION ALL
  SELECT 'running_pictures' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%MEDIA%'
  UNION ALL
  SELECT 'waiting_pictures' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%MEDIA%'
  UNION ALL
  SELECT 'running_lists' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%REFERENCE%'
  UNION ALL
  SELECT 'waiting_lists' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%REFERENCE%'
  UNION ALL
  SELECT 'running_products' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%PRODUCT_SYNC%'
  UNION ALL
  SELECT 'waiting_products' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%PRODUCT_SYNC%'
  UNION ALL
  SELECT 'running_product_checks' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%PRODUCT_A%'
  UNION ALL
  SELECT 'waiting_product_checks' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%PRODUCT_A%'
  UNION ALL
  SELECT 'running_listings' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%LISTING%'
  UNION ALL
  SELECT 'waiting_listings' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%LISTING%'
  UNION ALL
  SELECT 'running_orders' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%ORDER_SYNC'
  UNION ALL
  SELECT 'waiting_orders' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%ORDER_SYNC'
  UNION ALL
  SELECT 'running_order_history' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%ORDER_RECOVERY_SYNC'
  UNION ALL
  SELECT 'waiting_order_history' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%ORDER_RECOVERY_SYNC'
  UNION ALL
  SELECT 'running_order_states' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%ORDER_STATUS_SYNC'
  UNION ALL
  SELECT 'waiting_order_states' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%ORDER_STATUS_SYNC'
  UNION ALL
  SELECT 'running_order_checks' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%ORDER_%RECONCIL%'
  UNION ALL
  SELECT 'waiting_order_checks' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%ORDER_%RECONCIL%'
  UNION ALL
  SELECT 'running_returns' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%RETURN%'
  UNION ALL
  SELECT 'waiting_returns' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%RETURN%'
  UNION ALL
  SELECT 'running_questions' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%QUESTION%'
  UNION ALL
  SELECT 'waiting_questions' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%QUESTION%'
  UNION ALL
  SELECT 'running_money' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%FINANCE%'
  UNION ALL
  SELECT 'waiting_money' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%FINANCE%'
  UNION ALL
  SELECT 'running_settlements' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%SETTLEMENT%'
  UNION ALL
  SELECT 'waiting_settlements' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%SETTLEMENT%'
  UNION ALL
  SELECT 'running_stock' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%STOCK%'
  UNION ALL
  SELECT 'waiting_stock' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%STOCK%'
  UNION ALL
  SELECT 'running_prices' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%PRICE%'
  UNION ALL
  SELECT 'waiting_prices' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%PRICE%'
  UNION ALL
  SELECT 'running_invoices' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%INVOICE%'
  UNION ALL
  SELECT 'waiting_invoices' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%INVOICE%'
  UNION ALL
  SELECT 'running_comparison' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%COMPARISON%'
  UNION ALL
  SELECT 'waiting_comparison' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%COMPARISON%'
  UNION ALL
  SELECT 'running_notices' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%WEBHOOK%'
  UNION ALL
  SELECT 'waiting_notices' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%WEBHOOK%'
  UNION ALL
  SELECT 'running_structure' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND j."JobType" LIKE '%STRUCTURE%'
  UNION ALL
  SELECT 'waiting_structure' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%STRUCTURE%'
  UNION ALL
  SELECT 'lane_bulk_running' AS kind FROM integration.jobs j JOIN integration.job_attempts a ON a."JobId" = j."Id" AND a."AttemptNumber" = j."AttemptCount" WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND a."Lane" = 'toplu'
  UNION ALL
  SELECT 'lane_catalog_running' AS kind FROM integration.jobs j JOIN integration.job_attempts a ON a."JobId" = j."Id" AND a."AttemptNumber" = j."AttemptCount" WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND a."Lane" = 'katalog'
  UNION ALL
  SELECT 'lane_background_running' AS kind FROM integration.jobs j JOIN integration.job_attempts a ON a."JobId" = j."Id" AND a."AttemptNumber" = j."AttemptCount" WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND a."Lane" = 'arka-plan'
  UNION ALL
  SELECT 'lane_first_reads_running' AS kind FROM integration.jobs j JOIN integration.job_attempts a ON a."JobId" = j."Id" AND a."AttemptNumber" = j."AttemptCount" WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED' AND a."Lane" = 'ilk-cekim'
  UNION ALL
  SELECT 'longest_running_minutes' AS kind FROM (SELECT max(CAST(extract(epoch FROM now() - j."StartedAt") / 60 AS integer)) AS minutes FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" = 'LEASED') AS longest CROSS JOIN LATERAL generate_series(1, least(3000, coalesce(longest.minutes, 0))) AS one(n)
  UNION ALL
  SELECT 'first_orders_waiting' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."JobDedupKey" LIKE 'activation-bootstrap:%:orders' AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED')
  UNION ALL
  SELECT 'first_orders_due' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."JobDedupKey" LIKE 'activation-bootstrap:%:orders' AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."AvailableAt" <= now()
  UNION ALL
  SELECT 'first_orders_running' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."JobDedupKey" LIKE 'activation-bootstrap:%:orders' AND j."Status" = 'LEASED'
  UNION ALL
  SELECT 'first_orders_between_days' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."JobDedupKey" LIKE 'activation-bootstrap:%:orders' AND j."Status" = 'RETRY_SCHEDULED' AND j."LastErrorCode" LIKE '%CONTINUES%'
  UNION ALL
  SELECT 'first_orders_no_error' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."JobDedupKey" LIKE 'activation-bootstrap:%:orders' AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."LastErrorCode" IS NULL
  UNION ALL
  SELECT 'first_orders_minutes_due' AS kind FROM (SELECT max(CAST(extract(epoch FROM now() - j."AvailableAt") / 60 AS integer)) AS minutes FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."JobDedupKey" LIKE 'activation-bootstrap:%:orders' AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED')) AS due CROSS JOIN LATERAL generate_series(1, least(3000, coalesce(due.minutes, 0))) AS one(n)
  UNION ALL
  SELECT 'first_orders_parked' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."JobDedupKey" LIKE 'activation-bootstrap:%:orders' AND EXISTS (SELECT 1 FROM integration.job_quota_parks q WHERE q."JobId" = j."Id" AND q."ParkedUntil" > now())
  UNION ALL
  SELECT 'stores_backing_off' AS kind FROM integration.connection_backoffs f JOIN integration.platform_connections c ON c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND f."Until" > now()
  UNION ALL
  SELECT 'stores_backing_off_orders' AS kind FROM integration.connection_backoffs f JOIN integration.platform_connections c ON c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND f."Until" > now() AND f."LockGroup" = 'orders'
) AS seen;
