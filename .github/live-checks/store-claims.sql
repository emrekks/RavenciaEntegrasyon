-- Live check (live-check.yml preset sql): the store directory (StoreClaims), counts only. missing: live stores whose test has passed and
-- that are not entered yet (the hourly pass enters them). n11_without_number: known by the key alone, one test by hand adds the number.
-- clashes: entries of a store that another workspace's connection is entered for too.
SELECT
  count(*) AS tested_live_connections,
  count(*) FILTER (WHERE EXISTS (SELECT 1 FROM integration.store_claims s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id")) AS entered,
  count(*) FILTER (WHERE NOT EXISTS (SELECT 1 FROM integration.store_claims s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id")) AS missing,
  count(*) FILTER (WHERE c."PlatformCode" = 'N11' AND NOT EXISTS (SELECT 1 FROM integration.store_claims s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id" AND s."Kind" = 'STORE')) AS n11_without_number,
  count(*) FILTER (WHERE EXISTS (SELECT 1 FROM integration.store_claims s JOIN integration.store_claims o ON o."Fingerprint" = s."Fingerprint" AND o."TenantId" <> s."TenantId" WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id")) AS clashes
FROM integration.platform_connections c
WHERE c."Environment" = 'PRODUCTION' AND c."Status" <> 'DELETED' AND c."LastSuccessAt" IS NOT NULL;
