-- Live check (live-check.yml preset sql): Hepsiburada's product update requests a minute over the kept usage, against its documented 100 a minute
-- and the 94 the quota lets through once it holds back (HepsiburadaRateLimitHandler): how many minutes had any, and how many had more than each step.
SELECT
  count(*) AS busy_minutes,
  count(*) FILTER (WHERE "Minute" < now() - interval '24 hours') AS busy_minutes_before_last_day,
  count(*) FILTER (WHERE "Requests" > 10) AS over_10,
  count(*) FILTER (WHERE "Requests" > 30) AS over_30,
  count(*) FILTER (WHERE "Requests" > 60) AS over_60,
  count(*) FILTER (WHERE "Requests" > 94) AS over_94,
  count(*) FILTER (WHERE "Requests" > 100) AS over_100
FROM integration.rate_limit_usage
WHERE "Key" LIKE 'hepsiburada:egress:product-%';
