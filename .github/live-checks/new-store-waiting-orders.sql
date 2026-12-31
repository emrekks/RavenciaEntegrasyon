-- Live check (live-check.yml preset sql): an order that Trendyol shows as shipped still waits in Bekleyen İşler of a workspace other than the
-- installation's own: what the panel holds of the waiting orders, whether the store's notifications are open and come, and when its order
-- read and its read of the open orders last ended. Every such workspace together. 1 (there is one) or 0, never how many, except
-- ..._minutes_since_success (minutes, 3000 at most; 0 also when it never ended) and ..._runs_last_hour, ..._failed_runs_last_day (runs).
SELECT
  count(*) FILTER (WHERE kind = 'waiting') AS waiting,
  count(*) FILTER (WHERE kind = 'state_new') AS state_new,
  count(*) FILTER (WHERE kind = 'state_processing') AS state_processing,
  count(*) FILTER (WHERE kind = 'state_ready_to_ship') AS state_ready_to_ship,
  count(*) FILTER (WHERE kind = 'state_partly_cancelled') AS state_partly_cancelled,
  count(*) FILTER (WHERE kind = 'state_manual_review') AS state_manual_review,
  count(*) FILTER (WHERE kind = 'ordered_last_day') AS ordered_last_day,
  count(*) FILTER (WHERE kind = 'ordered_1_to_3_days') AS ordered_1_to_3_days,
  count(*) FILTER (WHERE kind = 'ordered_3_to_14_days') AS ordered_3_to_14_days,
  count(*) FILTER (WHERE kind = 'ordered_14_to_30_days') AS ordered_14_to_30_days,
  count(*) FILTER (WHERE kind = 'ordered_before_30_days') AS ordered_before_30_days,
  count(*) FILTER (WHERE kind = 'changed_last_10_minutes') AS changed_last_10_minutes,
  count(*) FILTER (WHERE kind = 'changed_10_to_60_minutes') AS changed_10_to_60_minutes,
  count(*) FILTER (WHERE kind = 'changed_1_to_6_hours') AS changed_1_to_6_hours,
  count(*) FILTER (WHERE kind = 'changed_6_to_24_hours') AS changed_6_to_24_hours,
  count(*) FILTER (WHERE kind = 'changed_before_a_day') AS changed_before_a_day,
  count(*) FILTER (WHERE kind = 'first_seen_last_day') AS first_seen_last_day,
  count(*) FILTER (WHERE kind = 'no_package') AS no_package,
  count(*) FILTER (WHERE kind = 'several_packages') AS several_packages,
  count(*) FILTER (WHERE kind = 'placeholder_package') AS placeholder_package,
  count(*) FILTER (WHERE kind = 'a_package_shipped') AS a_package_shipped,
  count(*) FILTER (WHERE kind = 'a_package_says_shipped') AS a_package_says_shipped,
  count(*) FILTER (WHERE kind = 'an_invoiced_package') AS an_invoiced_package,
  count(*) FILTER (WHERE kind = 'a_tracking_number') AS a_tracking_number,
  count(*) FILTER (WHERE kind = 'a_refused_status') AS a_refused_status,
  count(*) FILTER (WHERE kind = 'waiting_two_or_more') AS waiting_two_or_more,
  count(*) FILTER (WHERE kind = 'waiting_on_hepsiburada') AS waiting_on_hepsiburada,
  count(*) FILTER (WHERE kind = 'waiting_on_n11') AS waiting_on_n11,
  count(*) FILTER (WHERE kind = 'shipped_seen_last_hour') AS shipped_seen_last_hour,
  count(*) FILTER (WHERE kind = 'shipped_seen_within_3_minutes') AS shipped_seen_within_3_minutes,
  count(*) FILTER (WHERE kind = 'shipped_seen_in_3_to_10_minutes') AS shipped_seen_in_3_to_10_minutes,
  count(*) FILTER (WHERE kind = 'shipped_seen_in_10_to_60_minutes') AS shipped_seen_in_10_to_60_minutes,
  count(*) FILTER (WHERE kind = 'shipped_seen_after_an_hour') AS shipped_seen_after_an_hour,
  count(*) FILTER (WHERE kind = 'notifications_open') AS notifications_open,
  count(*) FILTER (WHERE kind = 'notifications_not_open') AS notifications_not_open,
  count(*) FILTER (WHERE kind = 'notification_last_hour') AS notification_last_hour,
  count(*) FILTER (WHERE kind = 'notification_last_day') AS notification_last_day,
  count(*) FILTER (WHERE kind = 'notification_never') AS notification_never,
  count(*) FILTER (WHERE kind = 'order_read_minutes_since_success') AS order_read_minutes_since_success,
  count(*) FILTER (WHERE kind = 'order_read_in_the_middle') AS order_read_in_the_middle,
  count(*) FILTER (WHERE kind = 'order_read_failing') AS order_read_failing,
  count(*) FILTER (WHERE kind = 'open_read_minutes_since_success') AS open_read_minutes_since_success,
  count(*) FILTER (WHERE kind = 'open_read_in_the_middle') AS open_read_in_the_middle,
  count(*) FILTER (WHERE kind = 'open_read_failing') AS open_read_failing,
  count(*) FILTER (WHERE kind = 'order_check_minutes_since_success') AS order_check_minutes_since_success,
  count(*) FILTER (WHERE kind = 'order_check_in_the_middle') AS order_check_in_the_middle,
  count(*) FILTER (WHERE kind = 'order_check_failing') AS order_check_failing,
  count(*) FILTER (WHERE kind = 'order_history_minutes_since_success') AS order_history_minutes_since_success,
  count(*) FILTER (WHERE kind = 'order_history_in_the_middle') AS order_history_in_the_middle,
  count(*) FILTER (WHERE kind = 'order_history_failing') AS order_history_failing,
  count(*) FILTER (WHERE kind = 'order_read_job_waiting') AS order_read_job_waiting,
  count(*) FILTER (WHERE kind = 'order_read_job_running') AS order_read_job_running,
  count(*) FILTER (WHERE kind = 'order_read_job_stopped') AS order_read_job_stopped,
  count(*) FILTER (WHERE kind = 'order_read_runs_last_hour') AS order_read_runs_last_hour,
  count(*) FILTER (WHERE kind = 'order_read_failed_runs_last_day') AS order_read_failed_runs_last_day,
  count(*) FILTER (WHERE kind = 'open_read_job_waiting') AS open_read_job_waiting,
  count(*) FILTER (WHERE kind = 'open_read_job_running') AS open_read_job_running,
  count(*) FILTER (WHERE kind = 'open_read_job_stopped') AS open_read_job_stopped,
  count(*) FILTER (WHERE kind = 'open_read_runs_last_hour') AS open_read_runs_last_hour,
  count(*) FILTER (WHERE kind = 'open_read_failed_runs_last_day') AS open_read_failed_runs_last_day
FROM (
  SELECT DISTINCT k.kind
  FROM sales.orders o JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId"
  CROSS JOIN LATERAL (SELECT count(*) AS packages, count(*) FILTER (WHERE p."ExternalPackageId" = '0') AS placeholder, count(*) FILTER (WHERE p."Status" IN ('Shipped', 'Delivered', 'Undelivered')) AS shipped,
    count(*) FILTER (WHERE lower(p."RawStatus") IN ('shipped', 'delivered', 'atcollectionpoint') AND p."Status" NOT IN ('Shipped', 'Delivered')) AS says_shipped, count(*) FILTER (WHERE lower(p."RawStatus") = 'invoiced') AS invoiced,
    count(*) FILTER (WHERE COALESCE(p."CargoTrackingNumber", '') <> '') AS tracking FROM sales.shipment_packages p WHERE p."TenantId" = o."TenantId" AND p."OrderId" = o."Id") AS s
  CROSS JOIN LATERAL (VALUES ('waiting', true),
    ('state_new', o."DerivedStatus" = 'NEW'),
    ('state_processing', o."DerivedStatus" = 'PROCESSING'),
    ('state_ready_to_ship', o."DerivedStatus" = 'READY_TO_SHIP'),
    ('state_partly_cancelled', o."DerivedStatus" = 'PARTIALLY_CANCELLED'),
    ('state_manual_review', o."DerivedStatus" = 'MANUAL_REVIEW'),
    ('ordered_last_day', true AND o."OrderedAt" > now() - interval '1 day'),
    ('ordered_1_to_3_days', o."OrderedAt" <= now() - interval '1 day' AND o."OrderedAt" > now() - interval '3 days'),
    ('ordered_3_to_14_days', o."OrderedAt" <= now() - interval '3 days' AND o."OrderedAt" > now() - interval '14 days'),
    ('ordered_14_to_30_days', o."OrderedAt" <= now() - interval '14 days' AND o."OrderedAt" > now() - interval '30 days'),
    ('ordered_before_30_days', o."OrderedAt" <= now() - interval '30 days'),
    ('changed_last_10_minutes', true AND o."LastRemoteModifiedAt" > now() - interval '10 minutes'),
    ('changed_10_to_60_minutes', o."LastRemoteModifiedAt" <= now() - interval '10 minutes' AND o."LastRemoteModifiedAt" > now() - interval '1 hour'),
    ('changed_1_to_6_hours', o."LastRemoteModifiedAt" <= now() - interval '1 hour' AND o."LastRemoteModifiedAt" > now() - interval '6 hours'),
    ('changed_6_to_24_hours', o."LastRemoteModifiedAt" <= now() - interval '6 hours' AND o."LastRemoteModifiedAt" > now() - interval '1 day'),
    ('changed_before_a_day', o."LastRemoteModifiedAt" <= now() - interval '1 day'),
    ('first_seen_last_day', o."CreatedAt" > now() - interval '1 day'),
    ('no_package', s.packages = 0),
    ('several_packages', s.packages > 1),
    ('placeholder_package', s.placeholder > 0),
    ('a_package_shipped', s.shipped > 0),
    ('a_package_says_shipped', s.says_shipped > 0),
    ('an_invoiced_package', s.invoiced > 0),
    ('a_tracking_number', s.tracking > 0),
    ('a_refused_status', EXISTS (SELECT 1 FROM sales.order_status_history h WHERE h."TenantId" = o."TenantId" AND h."OrderId" = o."Id" AND h."CanonicalStatus" = 'TRANSITION_REJECTED'))) AS k(kind, hit)
  WHERE k.hit AND c."PlatformCode" = 'TRENDYOL' AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."DerivedStatus" IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW')
  UNION ALL
  SELECT 'waiting_two_or_more' FROM sales.orders o JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId"
  WHERE c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."DerivedStatus" IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW') AND c."PlatformCode" = 'TRENDYOL' HAVING count(*) > 1
  UNION ALL
  SELECT DISTINCT 'waiting_on_' || lower(c."PlatformCode") FROM sales.orders o JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId"
  WHERE c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."DerivedStatus" IN ('NEW', 'PROCESSING', 'READY_TO_SHIP', 'PARTIALLY_CANCELLED', 'MANUAL_REVIEW') AND c."PlatformCode" IN ('HEPSIBURADA', 'N11')
  UNION ALL
  SELECT DISTINCT k.kind
  FROM sales.order_status_history h JOIN sales.orders o ON o."Id" = h."OrderId" AND o."TenantId" = h."TenantId" JOIN integration.platform_connections c ON c."Id" = o."ConnectionId" AND c."TenantId" = o."TenantId"
  CROSS JOIN LATERAL (VALUES ('shipped_seen_last_hour', h."RecordedAt" > now() - interval '1 hour'),
    ('shipped_seen_within_3_minutes', h."RecordedAt" - h."OccurredAt" <= interval '3 minutes'),
    ('shipped_seen_in_3_to_10_minutes', h."RecordedAt" - h."OccurredAt" > interval '3 minutes' AND h."RecordedAt" - h."OccurredAt" <= interval '10 minutes'),
    ('shipped_seen_in_10_to_60_minutes', h."RecordedAt" - h."OccurredAt" > interval '10 minutes' AND h."RecordedAt" - h."OccurredAt" <= interval '1 hour'),
    ('shipped_seen_after_an_hour', h."RecordedAt" - h."OccurredAt" > interval '1 hour')) AS k(kind, hit)
  WHERE k.hit AND c."PlatformCode" = 'TRENDYOL' AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND h."CanonicalStatus" = 'SHIPPED' AND h."RecordedAt" > now() - interval '6 hours'
  UNION ALL
  SELECT DISTINCT k.kind
  FROM integration.webhook_subscriptions w JOIN integration.platform_connections c ON c."Id" = w."ConnectionId" AND c."TenantId" = w."TenantId"
  CROSS JOIN LATERAL (VALUES ('notifications_open', w."Status" = 'ACTIVE'),
    ('notifications_not_open', w."Status" <> 'ACTIVE'),
    ('notification_last_hour', w."LastReceivedAt" > now() - interval '1 hour'),
    ('notification_last_day', w."LastReceivedAt" > now() - interval '1 day'),
    ('notification_never', w."Status" = 'ACTIVE' AND w."LastReceivedAt" IS NULL)) AS k(kind, hit)
  WHERE k.hit AND c."PlatformCode" = 'TRENDYOL' AND c."Status" <> 'DELETED' AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner')
  UNION ALL
  SELECT m.name || '_minutes_since_success' FROM (SELECT n.name, min(r."LastSuccessAt") AS at FROM integration.sync_cursors r JOIN integration.platform_connections c ON c."Id" = r."ConnectionId" AND c."TenantId" = r."TenantId" JOIN (VALUES ('order_read', 'ORDERS_HOT'), ('open_read', 'ORDER_LIFECYCLE'), ('order_check', 'ORDER_RECONCILE_SHORT'), ('order_history', 'ORDERS_RECOVERY')) AS n(name, resource) ON n.resource = r."ResourceType" WHERE c."PlatformCode" = 'TRENDYOL' AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') GROUP BY n.name) AS m CROSS JOIN LATERAL generate_series(1, LEAST(3000, floor(extract(epoch FROM now() - m.at) / 60))::int)
  UNION ALL
  SELECT DISTINCT n.name || '_in_the_middle' FROM integration.sync_cursors r JOIN integration.platform_connections c ON c."Id" = r."ConnectionId" AND c."TenantId" = r."TenantId" JOIN (VALUES ('order_read', 'ORDERS_HOT'), ('open_read', 'ORDER_LIFECYCLE'), ('order_check', 'ORDER_RECONCILE_SHORT'), ('order_history', 'ORDERS_RECOVERY')) AS n(name, resource) ON n.resource = r."ResourceType" WHERE c."PlatformCode" = 'TRENDYOL' AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND r."OpaqueCursor" IS NOT NULL
  UNION ALL
  SELECT DISTINCT n.name || '_failing' FROM integration.sync_cursors r JOIN integration.platform_connections c ON c."Id" = r."ConnectionId" AND c."TenantId" = r."TenantId" JOIN (VALUES ('order_read', 'ORDERS_HOT'), ('open_read', 'ORDER_LIFECYCLE'), ('order_check', 'ORDER_RECONCILE_SHORT'), ('order_history', 'ORDERS_RECOVERY')) AS n(name, resource) ON n.resource = r."ResourceType" WHERE c."PlatformCode" = 'TRENDYOL' AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND r."ConsecutiveFailureCount" > 0
  UNION ALL
  SELECT DISTINCT n.name || k.kind FROM integration.jobs j JOIN integration.platform_connections c ON c."Id" = j."ConnectionId" AND c."TenantId" = j."TenantId" JOIN (VALUES ('order_read', 'TRENDYOL_ORDER_SYNC'), ('open_read', 'ORDER_STATUS_SYNC')) AS n(name, kind) ON n.kind = j."JobType"
  CROSS JOIN LATERAL (VALUES ('_job_waiting', j."Status" IN ('PENDING', 'RETRY_SCHEDULED')), ('_job_running', j."Status" = 'LEASED'), ('_job_stopped', j."Status" IN ('BLOCKED', 'MANUAL_REVIEW'))) AS k(kind, hit) WHERE c."PlatformCode" = 'TRENDYOL' AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND k.hit
  UNION ALL
  SELECT n.name || k.kind FROM integration.job_attempts a JOIN integration.jobs j ON j."Id" = a."JobId" JOIN integration.platform_connections c ON c."Id" = j."ConnectionId" AND c."TenantId" = j."TenantId" JOIN (VALUES ('order_read', 'TRENDYOL_ORDER_SYNC'), ('open_read', 'ORDER_STATUS_SYNC')) AS n(name, kind) ON n.kind = j."JobType"
  CROSS JOIN LATERAL (VALUES ('_runs_last_hour', a."Succeeded" AND a."CompletedAt" > now() - interval '1 hour'), ('_failed_runs_last_day', NOT a."Succeeded")) AS k(kind, hit) WHERE c."PlatformCode" = 'TRENDYOL' AND c."Status" IN ('ACTIVE', 'VERIFIED') AND c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND k.hit AND a."CompletedAt" IS NOT NULL AND a."StartedAt" > now() - interval '1 day'
) AS r(kind);
