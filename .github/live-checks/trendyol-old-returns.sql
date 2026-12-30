-- Live check (live-check.yml preset sql): Trendyol's getClaims gives only the last six months from 15 January 2027. Which date it goes by is not
-- said, so the returns older than that on the day (before 15 July 2026) are counted by the request date and by Trendyol's last change.
-- asked: the open-return scan reads them by id (ReturnReadService.ReturnLifecycleCandidates); undated: DateTrendyolReturnRequestsAsync asks for them.
SELECT
  count(*) FILTER (WHERE asked) AS asked,
  count(*) FILTER (WHERE asked AND "Status" = 'Rejected') AS asked_rejected,
  count(*) FILTER (WHERE asked AND "RequestedAt" < timestamptz '2026-07-15 00:00:00+03') AS asked_old_by_request,
  count(*) FILTER (WHERE asked AND "LastRemoteModifiedAt" < timestamptz '2026-07-15 00:00:00+03') AS asked_old_by_change,
  count(*) FILTER (WHERE asked AND "RequestedAt" < now() - interval '3 months') AS asked_over_three_months,
  count(*) FILTER (WHERE "RequestedAt" IS NULL) AS undated,
  count(*) FILTER (WHERE "RequestedAt" IS NULL AND "LastRemoteModifiedAt" < timestamptz '2026-07-15 00:00:00+03') AS undated_old_by_change,
  count(*) FILTER (WHERE "RequestedAt" IS NULL AND "LastRemoteModifiedAt" IS NULL) AS undated_without_change
FROM (SELECT r.*, (r."Status" IN ('Requested', 'AwaitingShipment', 'InTransit', 'ActionRequired', 'Disputed', 'Suspended') OR (r."Status" = 'Rejected' AND (r."RejectedPackageState" IS NULL OR r."RejectedPackageState" IN ('NONE', 'AWAITING_CARGO')))) AS asked FROM sales.return_claims r JOIN integration.platform_connections c ON c."TenantId" = r."TenantId" AND c."Id" = r."ConnectionId" WHERE c."PlatformCode" = 'TRENDYOL' AND c."Status" IN ('ACTIVE', 'VERIFIED')) AS claims;
