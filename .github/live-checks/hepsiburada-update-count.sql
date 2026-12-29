-- Live check (live-check.yml preset sql): Hepsiburada product update requests a minute over the kept usage, against its documented 100 a minute and
-- the 94 the enforced quota would let through (HepsiburadaRateLimitHandler). Counts only.
SELECT
  count(*) AS busy_minutes,
  coalesce(sum("Requests"), 0) AS requests,
  coalesce(max("Requests"), 0) AS busiest_minute,
  count(*) FILTER (WHERE "Requests" > 94) AS minutes_over_enforced,
  count(*) FILTER (WHERE "Requests" > 100) AS minutes_over_documented,
  coalesce(floor(extract(epoch FROM now() - min("Minute")) / 3600), 0) AS hours_covered
FROM integration.rate_limit_usage
WHERE "Key" = 'hepsiburada:egress:product-update';
