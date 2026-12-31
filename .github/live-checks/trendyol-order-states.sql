-- Live check (live-check.yml preset sql): the panel still counts a Trendyol order in Bekleyen İşler that Trendyol shows as shipped: which kind of
-- order waits, whether one of its packages is already shipped, when the open orders were last read again, and how late a shipped status, a
-- notification and a new order reach the panel. own_... is the installation's own shop, other_... the other workspaces together. Every value is
-- 1 (there is one) or 0, never how many.
SELECT
  count(*) FILTER (WHERE kind = 'own_waiting') AS own_waiting,
  count(*) FILTER (WHERE kind = 'own_waiting_elsewhere') AS own_waiting_on_other_marketplaces,
  count(*) FILTER (WHERE kind = 'other_waiting') AS other_waiting,
  count(*) FILTER (WHERE kind = 'own_new') AS own_new,
  count(*) FILTER (WHERE kind = 'own_processing') AS own_processing,
  count(*) FILTER (WHERE kind = 'own_ready') AS own_ready_to_ship,
  count(*) FILTER (WHERE kind = 'own_partly_cancelled') AS own_partly_cancelled,
  count(*) FILTER (WHERE kind = 'own_review') AS own_manual_review,
  count(*) FILTER (WHERE kind = 'own_ordered_24h') AS own_ordered_last_24_hours,
  count(*) FILTER (WHERE kind = 'own_ordered_before') AS own_ordered_before,
  count(*) FILTER (WHERE kind = 'own_changed_1h') AS own_changed_last_hour,
  count(*) FILTER (WHERE kind = 'own_changed_before') AS own_changed_before,
  count(*) FILTER (WHERE kind = 'own_no_package') AS own_without_package,
  count(*) FILTER (WHERE kind = 'own_several') AS own_with_several_packages,
  count(*) FILTER (WHERE kind = 'own_one_left') AS own_with_a_package_already_shipped,
  count(*) FILTER (WHERE kind = 'own_refused') AS own_with_a_refused_status,
  count(*) FILTER (WHERE kind = 'other_one_left') AS other_with_a_package_already_shipped,
  count(*) FILTER (WHERE kind = 'left_1h') AS shipped_seen_last_hour,
  count(*) FILTER (WHERE kind = 'left_24h_3m') AS shipped_24h_seen_within_3_minutes,
  count(*) FILTER (WHERE kind = 'left_24h_10m') AS shipped_24h_seen_in_3_to_10_minutes,
  count(*) FILTER (WHERE kind = 'left_24h_late') AS shipped_24h_seen_after_10_minutes,
  count(*) FILTER (WHERE kind = 'left_24h_1h') AS shipped_24h_seen_after_1_hour,
  count(*) FILTER (WHERE kind = 'open_read_30m') AS open_orders_read_last_30_minutes,
  count(*) FILTER (WHERE kind = 'open_read_1h') AS open_orders_read_last_hour,
  count(*) FILTER (WHERE kind = 'open_read_2h') AS open_orders_read_last_2_hours,
  count(*) FILTER (WHERE kind = 'notice_1m') AS notice_12h_sent_within_1_minute,
  count(*) FILTER (WHERE kind = 'notice_3m') AS notice_12h_sent_in_1_to_3_minutes,
  count(*) FILTER (WHERE kind = 'notice_late') AS notice_12h_sent_after_3_minutes,
  count(*) FILTER (WHERE kind = 'notice_slow') AS notice_12h_handled_after_1_second,
  count(*) FILTER (WHERE kind = 'order_1m') AS order_12h_seen_within_1_minute,
  count(*) FILTER (WHERE kind = 'order_3m') AS order_12h_seen_in_1_to_3_minutes,
  count(*) FILTER (WHERE kind = 'order_late') AS order_12h_seen_after_3_minutes
FROM (
  SELECT DISTINCT k.kind
  FROM sales.orders o JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId"
  CROSS JOIN LATERAL (SELECT o."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AS own, c."PlatformCode" = 'TRENDYOL' AS trendyol) AS w
  CROSS JOIN LATERAL (SELECT count(*) AS packages, count(*) FILTER (WHERE p."Status" IN ('Shipped', 'Delivered', 'Undelivered')) AS shipped FROM sales.shipment_packages p WHERE p."TenantId" = o."TenantId" AND p."OrderId" = o."Id") AS s
  CROSS JOIN LATERAL (VALUES
    ('own_waiting', w.own AND w.trendyol), ('own_waiting_elsewhere', w.own AND NOT w.trendyol), ('other_waiting', NOT w.own AND w.trendyol),
    ('own_new', w.own AND w.trendyol AND o."DerivedStatus" = 'NEW'), ('own_processing', w.own AND w.trendyol AND o."DerivedStatus" = 'PROCESSING'),
    ('own_ready', w.own AND w.trendyol AND o."DerivedStatus" = 'READY_TO_SHIP'), ('own_partly_cancelled', w.own AND w.trendyol AND o."DerivedStatus" = 'PARTIALLY_CANCELLED'),
    ('own_review', w.own AND w.trendyol AND o."DerivedStatus" = 'MANUAL_REVIEW'),
    ('own_ordered_24h', w.own AND w.trendyol AND o."OrderedAt" > now() - interval '24 hours'), ('own_ordered_before', w.own AND w.trendyol AND o."OrderedAt" <= now() - interval '24 hours'),
    ('own_changed_1h', w.own AND w.trendyol AND o."LastRemoteModifiedAt" > now() - interval '1 hour'), ('own_changed_before', w.own AND w.trendyol AND o."LastRemoteModifiedAt" <= now() - interval '1 hour'),
    ('own_no_package', w.own AND w.trendyol AND s.packages = 0), ('own_several', w.own AND w.trendyol AND s.packages > 1),
    ('own_one_left', w.own AND w.trendyol AND s.shipped > 0),
    ('own_refused', w.own AND w.trendyol AND EXISTS (SELECT 1 FROM sales.order_status_history h WHERE h."TenantId" = o."TenantId" AND h."OrderId" = o."Id" AND h."CanonicalStatus" = 'TRANSITION_REJECTED')),
    ('other_one_left', NOT w.own AND w.trendyol AND s.shipped > 0)) AS k(kind, hit)
  WHERE k.hit AND c."Status" IN ('ACTIVE', 'VERIFIED') AND o."DerivedStatus" IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW')
  UNION ALL
  SELECT DISTINCT k.kind
  FROM sales.order_status_history h JOIN sales.orders o ON o."Id" = h."OrderId" AND o."TenantId" = h."TenantId" JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId"
  CROSS JOIN LATERAL (VALUES ('left_1h', h."RecordedAt" > now() - interval '1 hour'), ('left_24h_3m', h."RecordedAt" - h."OccurredAt" <= interval '3 minutes'),
    ('left_24h_10m', h."RecordedAt" - h."OccurredAt" > interval '3 minutes' AND h."RecordedAt" - h."OccurredAt" <= interval '10 minutes'),
    ('left_24h_late', h."RecordedAt" - h."OccurredAt" > interval '10 minutes'), ('left_24h_1h', h."RecordedAt" - h."OccurredAt" > interval '1 hour')) AS k(kind, hit)
  WHERE k.hit AND c."PlatformCode" = 'TRENDYOL' AND h."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND upper(h."CanonicalStatus") = 'SHIPPED' AND h."RecordedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT DISTINCT k.kind
  FROM integration.job_attempts a JOIN integration.jobs j ON j."Id" = a."JobId" JOIN integration.platform_connections c ON c."Id" = j."ConnectionId" AND c."TenantId" = j."TenantId"
  CROSS JOIN LATERAL (VALUES ('open_read_30m', a."CompletedAt" > now() - interval '30 minutes'), ('open_read_1h', a."CompletedAt" > now() - interval '1 hour'), ('open_read_2h', true)) AS k(kind, hit)
  WHERE k.hit AND c."PlatformCode" = 'TRENDYOL' AND a."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."JobType" = 'ORDER_STATUS_SYNC' AND a."Succeeded" AND a."CompletedAt" > now() - interval '2 hours' AND a."StartedAt" > now() - interval '3 hours'
  UNION ALL
  SELECT DISTINCT k.kind
  FROM integration.inbox_messages i
  CROSS JOIN LATERAL (VALUES ('notice_1m', i."ReceivedAt" - i."EventAt" <= interval '1 minute'), ('notice_3m', i."ReceivedAt" - i."EventAt" > interval '1 minute' AND i."ReceivedAt" - i."EventAt" <= interval '3 minutes'),
    ('notice_late', i."ReceivedAt" - i."EventAt" > interval '3 minutes'), ('notice_slow', COALESCE(i."ProcessedAt", now()) - i."ReceivedAt" > interval '1 second')) AS k(kind, hit)
  WHERE k.hit AND i."Source" = 'TRENDYOL_WEBHOOK' AND i."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."ReceivedAt" > now() - interval '12 hours'
  UNION ALL
  SELECT DISTINCT k.kind
  FROM sales.orders o JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId"
  CROSS JOIN LATERAL (VALUES ('order_1m', o."CreatedAt" - o."OrderedAt" <= interval '1 minute'), ('order_3m', o."CreatedAt" - o."OrderedAt" > interval '1 minute' AND o."CreatedAt" - o."OrderedAt" <= interval '3 minutes'), ('order_late', o."CreatedAt" - o."OrderedAt" > interval '3 minutes')) AS k(kind, hit)
  WHERE k.hit AND c."PlatformCode" = 'TRENDYOL' AND o."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."CreatedAt" > now() - interval '12 hours'
) AS r;
