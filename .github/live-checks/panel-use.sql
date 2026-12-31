-- Live check (live-check.yml preset sql): does signing in still work after a release, and did a look at a firm's panel (Paneline Gir)
-- stay a look. own_shop_seen_... and signed_in_12h are 1 (it happened) or 0, the rest are counts. looks_open: sessions in a workspace
-- their user is no member of. look_writes_24h: changes recorded in the firm under the administrator while he looked; it must be 0.
SELECT
  count(*) FILTER (WHERE kind = 'own_shop_seen_15m') AS own_shop_seen_15m,
  count(*) FILTER (WHERE kind = 'own_shop_seen_12h') AS own_shop_seen_12h,
  count(*) FILTER (WHERE kind = 'signed_in_12h') AS signed_in_12h,
  count(*) FILTER (WHERE kind = 'sign_in_refused_1h') AS sign_in_refused_1h,
  count(*) FILTER (WHERE kind = 'looks_open') AS looks_open,
  count(*) FILTER (WHERE kind = 'looks_begun_24h') AS looks_begun_24h,
  count(*) FILTER (WHERE kind = 'looks_ended_24h') AS looks_ended_24h,
  count(*) FILTER (WHERE kind = 'look_writes_24h') AS look_writes_24h
FROM (
  SELECT 'own_shop_seen_15m' AS kind FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner' AND EXISTS (SELECT 1 FROM iam.user_sessions s WHERE s."TenantId" = b."TenantId" AND s."LastSeenAt" > now() - interval '15 minutes')
  UNION ALL
  SELECT 'own_shop_seen_12h' AS kind FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner' AND EXISTS (SELECT 1 FROM iam.user_sessions s WHERE s."TenantId" = b."TenantId" AND s."LastSeenAt" > now() - interval '12 hours')
  UNION ALL
  SELECT 'signed_in_12h' AS kind FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner' AND EXISTS (SELECT 1 FROM iam.user_sessions s WHERE s."TenantId" = b."TenantId" AND s."IssuedAt" > now() - interval '12 hours')
  UNION ALL
  SELECT 'sign_in_refused_1h' AS kind FROM ops.audit_logs a WHERE a."Action" IN ('AUTH_LOGIN_FAILED', 'AUTH_MFA_FAILED') AND a."CreatedAt" > now() - interval '1 hour'
  UNION ALL
  SELECT 'looks_open' AS kind FROM iam.user_sessions s WHERE s."State" = 'ACTIVE' AND s."ExpiresAt" > now() AND s."AbsoluteExpiresAt" > now() AND s."TenantId" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM iam.tenant_memberships m WHERE m."TenantId" = s."TenantId" AND m."UserId" = s."UserId")
  UNION ALL
  SELECT 'looks_begun_24h' AS kind FROM ops.audit_logs a WHERE a."Action" = 'TENANT_SUPPORT_ENTERED' AND a."CreatedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'looks_ended_24h' AS kind FROM ops.audit_logs a WHERE a."Action" = 'TENANT_SUPPORT_LEFT' AND a."CreatedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'look_writes_24h' AS kind FROM ops.audit_logs a WHERE a."CreatedAt" > now() - interval '24 hours' AND a."Action" NOT LIKE 'TENANT%' AND a."Action" NOT LIKE 'AUTH%' AND EXISTS (SELECT 1 FROM ops.audit_logs e WHERE e."Action" = 'TENANT_SUPPORT_ENTERED' AND e."TenantId" = a."TenantId" AND e."ActorUserId" = a."ActorUserId" AND e."CreatedAt" < a."CreatedAt" AND e."CreatedAt" > a."CreatedAt" - interval '1 hour')
) own;
