-- Live check (live-check.yml preset sql): Hepsiburada's product update counter over the last 24 hours, each answer 1 (yes) or 0
-- (no), never a number of requests. updates_sent: at least one update was counted; under_limit: none of its minutes was over 100.
SELECT
  count(*) FILTER (WHERE EXISTS (SELECT 1 FROM integration.rate_limit_usage u WHERE u."Key" LIKE 'hepsiburada:egress:product-%' AND u."Minute" > now() - interval '24 hours' AND u."Requests" > 0)) AS updates_sent,
  count(*) FILTER (WHERE NOT EXISTS (SELECT 1 FROM integration.rate_limit_usage u WHERE u."Key" LIKE 'hepsiburada:egress:product-%' AND u."Minute" > now() - interval '24 hours' AND u."Requests" > 100)) AS under_limit
FROM (SELECT 1) AS one_row;
