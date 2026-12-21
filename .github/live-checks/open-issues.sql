-- Live check (live-check.yml preset sql): operational issues by state, counts only.
SELECT
  count(*) FILTER (WHERE "Status" = 'Open') AS open,
  count(*) FILTER (WHERE "Status" = 'Acknowledged') AS acknowledged,
  count(*) FILTER (WHERE "Status" = 'Resolved' AND "ResolvedAt" > now() - interval '24 hours') AS resolved_24h
FROM ops.operational_issues;
