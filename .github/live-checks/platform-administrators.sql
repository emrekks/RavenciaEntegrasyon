-- Live check (live-check.yml preset sql): the accounts that manage the installation, counts only. The installation's first owner is one.
SELECT
  count(*) FILTER (WHERE "RevokedAt" IS NULL) AS administrators,
  count(*) FILTER (WHERE "RevokedAt" IS NULL AND first_owner) AS first_owner,
  count(*) FILTER (WHERE "RevokedAt" IS NOT NULL) AS taken_back
FROM (
  SELECT administrator."RevokedAt",
    EXISTS (SELECT 1 FROM iam.bootstrap_state marker WHERE marker."Key" = 'initial-owner' AND marker."OwnerUserId" = administrator."UserId") AS first_owner
  FROM iam.platform_administrators administrator
) rows;
