-- Live check (live-check.yml preset sql): the store directory (StoreClaims), counts only. missing: live stores whose test has passed and
-- that are not entered yet (the hourly pass enters them). n11_without_number: known by the key alone, one test by hand adds the number.
-- clashes: open connections to a store that another workspace came to first, the ones StoreClaims takes out of use in enforce.
SELECT
  count(*) AS tested_live_connections,
  count(*) FILTER (WHERE EXISTS (SELECT 1 FROM integration.store_claims s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id")) AS entered,
  count(*) FILTER (WHERE NOT EXISTS (SELECT 1 FROM integration.store_claims s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id")) AS missing,
  count(*) FILTER (WHERE c."PlatformCode" = 'N11' AND NOT EXISTS (SELECT 1 FROM integration.store_claims s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id" AND s."Kind" = 'STORE')) AS n11_without_number,
  count(*) FILTER (WHERE c."Status" IN ('ACTIVE', 'VERIFIED') AND EXISTS (SELECT 1 FROM integration.store_claims s JOIN (SELECT x.* FROM integration.store_claims x JOIN integration.platform_connections p ON p."TenantId" = x."TenantId" AND p."Id" = x."ConnectionId" WHERE p."Status" <> 'DELETED') o ON o."Fingerprint" = s."Fingerprint" AND o."TenantId" <> s."TenantId" WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id" AND (o."ClaimedAt", o."ConnectionId") < (s."ClaimedAt", s."ConnectionId") AND NOT EXISTS (SELECT 1 FROM (SELECT x.* FROM integration.store_claims x JOIN integration.platform_connections p ON p."TenantId" = x."TenantId" AND p."Id" = x."ConnectionId" WHERE p."Status" <> 'DELETED') w WHERE w."Fingerprint" = s."Fingerprint" AND w."TenantId" = s."TenantId" AND (w."ClaimedAt", w."ConnectionId") < (o."ClaimedAt", o."ConnectionId")))) AS clashes
FROM integration.platform_connections c
WHERE c."Environment" = 'PRODUCTION' AND c."Status" <> 'DELETED' AND c."LastSuccessAt" IS NOT NULL;
