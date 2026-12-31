-- Live check (live-check.yml preset sql): do the orders of a store that a workspace other than the installation's own connected carry their
-- cargo firm and tracking number, and are the newest orders there. ..._waiting_no_number: not handed to the cargo firm yet, where Hepsiburada
-- gives a barcode first; ..._sent_no_firm and ..._sent_no_number (shipped or delivered) are the ones that miss something. Counts of every such
-- workspace together; minutes are counted one by one, 3000 at most, 0 also when it never happened.
SELECT
  count(*) FILTER (WHERE kind = 'trendyol_minutes_since_order_read') AS trendyol_minutes_since_order_read,
  count(*) FILTER (WHERE kind = 'trendyol_minutes_since_newest_order') AS trendyol_minutes_since_newest_order,
  count(*) FILTER (WHERE kind = 'trendyol_orders') AS trendyol_orders,
  count(*) FILTER (WHERE kind = 'trendyol_ordered_today') AS trendyol_ordered_today,
  count(*) FILTER (WHERE kind = 'trendyol_ordered_24h') AS trendyol_ordered_24h,
  count(*) FILTER (WHERE kind = 'trendyol_waiting') AS trendyol_waiting,
  count(*) FILTER (WHERE kind = 'trendyol_waiting_no_firm') AS trendyol_waiting_no_firm,
  count(*) FILTER (WHERE kind = 'trendyol_waiting_no_number') AS trendyol_waiting_no_number,
  count(*) FILTER (WHERE kind = 'trendyol_waiting_no_number_no_barcode') AS trendyol_waiting_no_number_no_barcode,
  count(*) FILTER (WHERE kind = 'trendyol_shipped') AS trendyol_shipped,
  count(*) FILTER (WHERE kind = 'trendyol_delivered') AS trendyol_delivered,
  count(*) FILTER (WHERE kind = 'trendyol_ended_otherwise') AS trendyol_ended_otherwise,
  count(*) FILTER (WHERE kind = 'trendyol_sent_no_firm') AS trendyol_sent_no_firm,
  count(*) FILTER (WHERE kind = 'trendyol_sent_no_number') AS trendyol_sent_no_number,
  count(*) FILTER (WHERE kind = 'trendyol_order_reads_failed_24h') AS trendyol_order_reads_failed_24h,
  count(*) FILTER (WHERE kind = 'trendyol_other_runs_failed_24h') AS trendyol_other_runs_failed_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_minutes_since_order_read') AS hepsiburada_minutes_since_order_read,
  count(*) FILTER (WHERE kind = 'hepsiburada_minutes_since_package_read') AS hepsiburada_minutes_since_package_read,
  count(*) FILTER (WHERE kind = 'hepsiburada_minutes_since_newest_order') AS hepsiburada_minutes_since_newest_order,
  count(*) FILTER (WHERE kind = 'hepsiburada_orders') AS hepsiburada_orders,
  count(*) FILTER (WHERE kind = 'hepsiburada_ordered_today') AS hepsiburada_ordered_today,
  count(*) FILTER (WHERE kind = 'hepsiburada_ordered_24h') AS hepsiburada_ordered_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_waiting') AS hepsiburada_waiting,
  count(*) FILTER (WHERE kind = 'hepsiburada_waiting_no_firm') AS hepsiburada_waiting_no_firm,
  count(*) FILTER (WHERE kind = 'hepsiburada_waiting_no_number') AS hepsiburada_waiting_no_number,
  count(*) FILTER (WHERE kind = 'hepsiburada_waiting_no_number_no_barcode') AS hepsiburada_waiting_no_number_no_barcode,
  count(*) FILTER (WHERE kind = 'hepsiburada_shipped') AS hepsiburada_shipped,
  count(*) FILTER (WHERE kind = 'hepsiburada_delivered') AS hepsiburada_delivered,
  count(*) FILTER (WHERE kind = 'hepsiburada_ended_otherwise') AS hepsiburada_ended_otherwise,
  count(*) FILTER (WHERE kind = 'hepsiburada_sent_no_firm') AS hepsiburada_sent_no_firm,
  count(*) FILTER (WHERE kind = 'hepsiburada_sent_no_number') AS hepsiburada_sent_no_number,
  count(*) FILTER (WHERE kind = 'hepsiburada_order_reads_failed_24h') AS hepsiburada_order_reads_failed_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_other_runs_failed_24h') AS hepsiburada_other_runs_failed_24h,
  count(*) FILTER (WHERE kind = 'n11_minutes_since_order_read') AS n11_minutes_since_order_read,
  count(*) FILTER (WHERE kind = 'n11_minutes_since_newest_order') AS n11_minutes_since_newest_order,
  count(*) FILTER (WHERE kind = 'n11_orders') AS n11_orders,
  count(*) FILTER (WHERE kind = 'n11_ordered_today') AS n11_ordered_today,
  count(*) FILTER (WHERE kind = 'n11_ordered_24h') AS n11_ordered_24h,
  count(*) FILTER (WHERE kind = 'n11_waiting') AS n11_waiting,
  count(*) FILTER (WHERE kind = 'n11_waiting_no_firm') AS n11_waiting_no_firm,
  count(*) FILTER (WHERE kind = 'n11_waiting_no_number') AS n11_waiting_no_number,
  count(*) FILTER (WHERE kind = 'n11_waiting_no_number_no_barcode') AS n11_waiting_no_number_no_barcode,
  count(*) FILTER (WHERE kind = 'n11_shipped') AS n11_shipped,
  count(*) FILTER (WHERE kind = 'n11_delivered') AS n11_delivered,
  count(*) FILTER (WHERE kind = 'n11_ended_otherwise') AS n11_ended_otherwise,
  count(*) FILTER (WHERE kind = 'n11_sent_no_firm') AS n11_sent_no_firm,
  count(*) FILTER (WHERE kind = 'n11_sent_no_number') AS n11_sent_no_number,
  count(*) FILTER (WHERE kind = 'n11_order_reads_failed_24h') AS n11_order_reads_failed_24h,
  count(*) FILTER (WHERE kind = 'n11_other_runs_failed_24h') AS n11_other_runs_failed_24h
FROM (
  SELECT lower(c."PlatformCode") || k.kind
  FROM sales.orders o JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId"
  CROSS JOIN LATERAL (SELECT COALESCE(bool_or(COALESCE(p."CargoProviderExternalId", '') <> ''), false) AS firm, COALESCE(bool_or(COALESCE(p."CargoTrackingNumber", '') <> ''), false) AS numbered,
    COALESCE(bool_or(COALESCE(p."CargoBarcode", '') <> ''), false) AS barcoded FROM sales.shipment_packages p WHERE p."TenantId" = o."TenantId" AND p."OrderId" = o."Id") AS s
  CROSS JOIN LATERAL (VALUES ('_orders', true), ('_ordered_24h', o."OrderedAt" > now() - interval '24 hours'),
    ('_ordered_today', o."OrderedAt" >= date_trunc('day', now() AT TIME ZONE 'Europe/Istanbul') AT TIME ZONE 'Europe/Istanbul'),
    ('_waiting', o."DerivedStatus" IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW')),
    ('_shipped', o."DerivedStatus" = 'SHIPPED'), ('_delivered', o."DerivedStatus" = 'DELIVERED'),
    ('_ended_otherwise', o."DerivedStatus" NOT IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW', 'SHIPPED', 'DELIVERED')),
    ('_waiting_no_number', o."DerivedStatus" IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW') AND NOT s.numbered),
    ('_sent_no_firm', o."DerivedStatus" IN ('SHIPPED', 'DELIVERED') AND NOT s.firm),
    ('_sent_no_number', o."DerivedStatus" IN ('SHIPPED', 'DELIVERED') AND NOT s.numbered),
    ('_waiting_no_firm', o."DerivedStatus" IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW') AND NOT s.firm),
    ('_waiting_no_number_no_barcode', o."DerivedStatus" IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW') AND NOT s.numbered AND NOT s.barcoded)) AS k(kind, hit)
  WHERE k.hit AND c."PlatformCode" IN ('TRENDYOL', 'HEPSIBURADA', 'N11') AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner')
  UNION ALL
  SELECT lower(m.code) || '_minutes_since_newest_order'
  FROM (SELECT c."PlatformCode" AS code, max(o."OrderedAt") AS at FROM sales.orders o JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId" WHERE c."PlatformCode" IN ('TRENDYOL', 'HEPSIBURADA', 'N11') AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') GROUP BY c."PlatformCode") AS m
  CROSS JOIN LATERAL generate_series(1, LEAST(3000, floor(extract(epoch FROM now() - m.at) / 60))::int)
  UNION ALL
  SELECT lower(m.code) || m.name
  FROM (SELECT c."PlatformCode" AS code, n.name, min(r."LastSuccessAt") AS at FROM integration.sync_cursors r JOIN integration.platform_connections c ON c."Id" = r."ConnectionId" AND c."TenantId" = r."TenantId"
    JOIN (VALUES ('_minutes_since_order_read', 'ORDERS_HOT'), ('_minutes_since_package_read', 'PACKAGES')) AS n(name, resource) ON n.resource = r."ResourceType" WHERE c."PlatformCode" IN ('TRENDYOL', 'HEPSIBURADA', 'N11') AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') GROUP BY c."PlatformCode", n.name) AS m
  CROSS JOIN LATERAL generate_series(1, LEAST(3000, floor(extract(epoch FROM now() - m.at) / 60))::int)
  UNION ALL
  SELECT lower(c."PlatformCode") || k.kind
  FROM integration.job_attempts a JOIN integration.jobs j ON j."Id" = a."JobId" JOIN integration.platform_connections c ON c."Id" = j."ConnectionId" AND c."TenantId" = j."TenantId"
  CROSS JOIN LATERAL (VALUES ('_order_reads_failed_24h', j."JobType" LIKE '%ORDER%'), ('_other_runs_failed_24h', j."JobType" NOT LIKE '%ORDER%')) AS k(kind, hit)
  WHERE k.hit AND NOT a."Succeeded" AND a."CompletedAt" > now() - interval '24 hours' AND c."PlatformCode" IN ('TRENDYOL', 'HEPSIBURADA', 'N11') AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner')
) AS r(kind);
