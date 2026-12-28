-- Live check (live-check.yml preset sql): the store directory (StoreClaims), counts only. missing: live stores whose test has passed and
-- that are not entered yet (the hourly pass enters them; a second connection of one store stays out).
SELECT
  count(*) AS tested_live_connections,
  count(*) FILTER (WHERE EXISTS (SELECT 1 FROM integration.store_claims s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id")) AS entered,
  count(*) FILTER (WHERE NOT EXISTS (SELECT 1 FROM integration.store_claims s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id")) AS missing
FROM integration.platform_connections c
WHERE c."Environment" = 'PRODUCTION' AND c."Status" <> 'DELETED' AND c."LastSuccessAt" IS NOT NULL;
