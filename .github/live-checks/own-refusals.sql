-- Live check (live-check.yml preset sql): what became of the stocks and prices a marketplace refused in the installation's own shop in the last 14
-- days and has not taken since, one per size and store: whether the panel still sends that listing (offer, link, sale state) and whether it still wants
-- another value than the marketplace holds (PriceStockRefusals.StandingAsync). invoices_...: the invoices that wait for a hand.
SELECT
  count(*) FILTER (WHERE kind = 'refusals') AS refusals,
  count(*) FILTER (WHERE kind = 'refusals_trendyol') AS refusals_trendyol,
  count(*) FILTER (WHERE kind = 'offer_off') AS offer_off,
  count(*) FILTER (WHERE kind = 'unlinked') AS unlinked,
  count(*) FILTER (WHERE kind = 'link_broken') AS link_broken,
  count(*) FILTER (WHERE kind = 'not_found_since_seen') AS not_found_since_seen,
  count(*) FILTER (WHERE kind = 'listing_archived') AS listing_archived,
  count(*) FILTER (WHERE kind = 'listing_blacklisted') AS listing_blacklisted,
  count(*) FILTER (WHERE kind = 'listing_off_sale') AS listing_off_sale,
  count(*) FILTER (WHERE kind = 'lane_newer') AS lane_newer,
  count(*) FILTER (WHERE kind = 'lane_settled') AS lane_settled,
  count(*) FILTER (WHERE kind = 'seen') AS seen,
  count(*) FILTER (WHERE kind = 'invoices_to_correct_hepsiburada') AS invoices_to_correct_hepsiburada,
  count(*) FILTER (WHERE kind = 'invoices_to_correct_n11') AS invoices_to_correct_n11,
  count(*) FILTER (WHERE kind = 'invoices_failed') AS invoices_failed
FROM (
  WITH r AS (
    SELECT DISTINCT ON (l."ConnectionId", l."VariantId") l."PlatformCode" AS platform, v."Id" IS NOT NULL AS linked, v."HealthStatus" AS health, v."SaleState" AS sale, v."SaleStateReason" AS reason,
      v."LastLookupOutcome" = 'NOT_FOUND' AND v."LastLookupAt" > coalesce(v."LastSeenAt", '-infinity') AS missed,
      EXISTS (SELECT 1 FROM inventory.channel_offers o WHERE o."TenantId" = l."TenantId" AND o."ConnectionId" = l."ConnectionId" AND o."VariantId" = l."VariantId" AND o."Status" <> 'ACTIVE') AS offer_off,
      EXISTS (SELECT 1 FROM integration.job_acknowledgements a WHERE a."TenantId" = l."TenantId" AND a."JobId" = l."JobId") AS seen,
      s."UpdatedAt" >= l."CreatedAt" AS lane_newer,
      s."StockDesired" = s."StockConfirmed" AND s."PriceDesiredSale" = s."PriceConfirmedSale" AS settled
    FROM integration.price_stock_send_log l
    LEFT JOIN catalog.marketplace_variant_links v ON v."TenantId" = l."TenantId" AND v."ConnectionId" = l."ConnectionId" AND v."VariantId" = l."VariantId"
    LEFT JOIN inventory.offer_write_states s ON s."TenantId" = l."TenantId" AND s."ConnectionId" = l."ConnectionId" AND s."VariantId" = l."VariantId"
    WHERE l."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND l."Result" = 'REJECTED' AND l."CreatedAt" > now() - interval '14 days'
      AND NOT EXISTS (SELECT 1 FROM integration.price_stock_send_log t WHERE t."TenantId" = l."TenantId" AND t."ConnectionId" = l."ConnectionId" AND t."VariantId" = l."VariantId" AND t."CreatedAt" > l."CreatedAt" AND t."Result" IN ('APPLIED', 'UNCHANGED'))
    ORDER BY l."ConnectionId", l."VariantId", l."CreatedAt" DESC
  )
  SELECT 'refusals' AS kind FROM r
  UNION ALL
  SELECT 'refusals_trendyol' AS kind FROM r WHERE r.platform = 'TRENDYOL'
  UNION ALL
  SELECT 'offer_off' AS kind FROM r WHERE r.offer_off
  UNION ALL
  SELECT 'unlinked' AS kind FROM r WHERE r.health IS NULL AND NOT r.linked OR r.health = 'UNLINKED'
  UNION ALL
  SELECT 'link_broken' AS kind FROM r WHERE r.health IN ('NOT_FOUND', 'REJECTED', 'UNVERIFIED')
  UNION ALL
  SELECT 'not_found_since_seen' AS kind FROM r WHERE r.missed
  UNION ALL
  SELECT 'listing_archived' AS kind FROM r WHERE r.reason = 'ARCHIVED'
  UNION ALL
  SELECT 'listing_blacklisted' AS kind FROM r WHERE r.reason = 'BLACKLISTED'
  UNION ALL
  SELECT 'listing_off_sale' AS kind FROM r WHERE r.sale = 'OFF_SALE'
  UNION ALL
  SELECT 'lane_newer' AS kind FROM r WHERE r.lane_newer
  UNION ALL
  SELECT 'lane_settled' AS kind FROM r WHERE r.lane_newer AND r.settled
  UNION ALL
  SELECT 'seen' AS kind FROM r WHERE r.seen
  UNION ALL
  SELECT 'invoices_to_correct_hepsiburada' AS kind FROM billing.invoices i JOIN sales.orders d ON d."TenantId" = i."TenantId" AND d."Id" = i."OrderId" JOIN integration.platform_connections c ON c."TenantId" = d."TenantId" AND c."Id" = d."ConnectionId" WHERE i."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."Status" = 'AdjustmentRequired' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'invoices_to_correct_n11' AS kind FROM billing.invoices i JOIN sales.orders d ON d."TenantId" = i."TenantId" AND d."Id" = i."OrderId" JOIN integration.platform_connections c ON c."TenantId" = d."TenantId" AND c."Id" = d."ConnectionId" WHERE i."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."Status" = 'AdjustmentRequired' AND c."PlatformCode" = 'N11'
  UNION ALL
  SELECT 'invoices_failed' AS kind FROM billing.invoices i WHERE i."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND i."Status" IN ('ValidationFailed', 'UnknownResult', 'Rejected', 'MarketplaceFailed')
) AS seen;
