-- Live check (live-check.yml preset sql): the job queue by state, counts only. Finished jobs count over the last 24 hours.
SELECT
  count(*) FILTER (WHERE "Status" = 'PENDING') AS pending,
  count(*) FILTER (WHERE "Status" = 'LEASED') AS leased,
  count(*) FILTER (WHERE "Status" = 'RETRY_SCHEDULED') AS retry_scheduled,
  count(*) FILTER (WHERE "Status" = 'BLOCKED') AS blocked,
  count(*) FILTER (WHERE "Status" = 'MANUAL_REVIEW') AS manual_review,
  count(*) FILTER (WHERE "Status" = 'DEAD' AND "CompletedAt" > now() - interval '24 hours') AS dead_24h,
  count(*) FILTER (WHERE "Status" = 'SUCCEEDED' AND "CompletedAt" > now() - interval '24 hours') AS succeeded_24h
FROM integration.jobs
WHERE "Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED') OR "CompletedAt" > now() - interval '24 hours';
