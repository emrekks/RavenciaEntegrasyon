-- Live check (live-check.yml preset sql): do Trendyol's orders keep coming in on the installation's own stores, for a look after a release that
-- touches the order reads. reads: runs of the order read, checks: runs of the order check that looks for missed orders; before: the 24 hours
-- before the last one. limited: Trendyol's or the panel's own request limit stopped the run. order_... and notice_... are 1 (there is one) or
-- 0, never how many. order_only_by_check_24h: the check had to add an order that neither a notification nor a read had brought.
SELECT
  count(*) FILTER (WHERE kind = 'READ' AND ok AND ended > now() - interval '20 minutes') AS reads_done_last_20_minutes,
  count(*) FILTER (WHERE kind = 'READ' AND recent) AS reads_1h,
  count(*) FILTER (WHERE kind = 'READ' AND recent AND took < interval '5 seconds') AS reads_1h_under_5s,
  count(*) FILTER (WHERE kind = 'READ' AND recent AND took > interval '15 seconds') AS reads_1h_over_15s,
  count(*) FILTER (WHERE kind = 'READ' AND NOT recent) AS reads_before,
  count(*) FILTER (WHERE kind = 'READ' AND NOT recent AND took < interval '5 seconds') AS reads_before_under_5s,
  count(*) FILTER (WHERE kind = 'READ' AND NOT recent AND took > interval '15 seconds') AS reads_before_over_15s,
  count(*) FILTER (WHERE kind = 'CHECK' AND recent) AS checks_1h,
  count(*) FILTER (WHERE kind = 'CHECK' AND recent AND took > interval '15 seconds') AS checks_1h_over_15s,
  count(*) FILTER (WHERE recent AND NOT ok) AS failed_1h,
  count(*) FILTER (WHERE NOT recent AND NOT ok) AS failed_before,
  count(*) FILTER (WHERE recent AND limited) AS limited_1h,
  count(*) FILTER (WHERE NOT recent AND limited) AS limited_before,
  count(*) FILTER (WHERE kind = 'NOTICE_1H') AS notice_1h,
  count(*) FILTER (WHERE kind = 'NOTICE_LATE_1H') AS notice_over_5s_1h,
  count(*) FILTER (WHERE kind = 'NOTICE_WAITING') AS notice_waiting_over_2_minutes,
  count(*) FILTER (WHERE kind = 'ORDER_6H') AS order_new_6h,
  count(*) FILTER (WHERE kind = 'ORDER_24H') AS order_new_24h,
  count(*) FILTER (WHERE kind = 'ORDER_BY_CHECK_24H') AS order_only_by_check_24h
FROM (
  SELECT CASE j."JobType" WHEN 'TRENDYOL_ORDER_SYNC' THEN 'READ' WHEN 'ORDER_RECONCILIATION' THEN 'CHECK' ELSE 'OTHER' END AS kind, a."StartedAt" > now() - interval '1 hour' AS recent, a."Succeeded" AS ok, a."CompletedAt" AS ended, a."CompletedAt" - a."StartedAt" AS took, COALESCE(a."ErrorCode" LIKE '%RATE_LIMITED' OR a."ErrorCode" LIKE '%LOCAL_QUOTA%', false) AS limited
  FROM integration.job_attempts a JOIN integration.jobs j ON j."Id" = a."JobId" JOIN integration.platform_connections c ON c."Id" = j."ConnectionId" AND c."TenantId" = j."TenantId"
  WHERE c."PlatformCode" = 'TRENDYOL' AND a."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND a."StartedAt" > now() - interval '25 hours' AND a."CompletedAt" IS NOT NULL
    AND j."JobType" IN ('TRENDYOL_ORDER_SYNC', 'ORDER_RECONCILIATION', 'ORDER_STATUS_SYNC', 'TRENDYOL_WEBHOOK_INGEST')
  UNION ALL
  SELECT DISTINCT k.kind, NULL::boolean, NULL::boolean, NULL::timestamptz, NULL::interval, NULL::boolean
  FROM integration.inbox_messages i CROSS JOIN LATERAL (VALUES ('NOTICE_1H', i."ReceivedAt" > now() - interval '1 hour'), ('NOTICE_LATE_1H', i."ReceivedAt" > now() - interval '1 hour' AND COALESCE(i."ProcessedAt", now()) - i."ReceivedAt" > interval '5 seconds'), ('NOTICE_WAITING', i."ProcessedAt" IS NULL AND i."ReceivedAt" < now() - interval '2 minutes')) AS k(kind, hit)
  WHERE k.hit AND i."Source" = 'TRENDYOL_WEBHOOK' AND i."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."ReceivedAt" > now() - interval '25 hours'
  UNION ALL
  SELECT DISTINCT k.kind, NULL::boolean, NULL::boolean, NULL::timestamptz, NULL::interval, NULL::boolean
  FROM sales.orders o JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId" LEFT JOIN integration.jobs j ON j."Id" = o."CreatedByJobId" AND j."TenantId" = o."TenantId" CROSS JOIN LATERAL (VALUES ('ORDER_6H', o."CreatedAt" > now() - interval '6 hours'), ('ORDER_24H', true), ('ORDER_BY_CHECK_24H', j."JobType" = 'ORDER_RECONCILIATION')) AS k(kind, hit)
  WHERE k.hit AND c."PlatformCode" = 'TRENDYOL' AND o."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."CreatedAt" > now() - interval '24 hours'
) AS r;
