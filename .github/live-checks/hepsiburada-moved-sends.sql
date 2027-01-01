-- What went out to the Hepsiburada listings of other workspaces' stores that a person tied to another variant on 31 December 2026: the codes whose variant is
-- another one than at the last comparison read before, the stock and price lines sent to them while the first tie stood, and whether the last line of each
-- carried more or less than the variant the listing belongs to holds now. Counts only.
SELECT
  count(*) FILTER (WHERE kind = 'moved_codes') AS moved_codes,
  count(*) FILTER (WHERE kind = 'moved_codes_old_variant_without_link') AS moved_codes_old_variant_without_link,
  count(*) FILTER (WHERE kind = 'moved_codes_old_variant_without_link_other_card') AS moved_codes_old_variant_without_link_other_card,
  count(*) FILTER (WHERE kind = 'offers_last_sent_to_another_code') AS offers_last_sent_to_another_code,
  count(*) FILTER (WHERE kind = 'offers_last_sent_to_this_code') AS offers_last_sent_to_this_code,
  count(*) FILTER (WHERE kind = 'offers_last_sent_no_code') AS offers_last_sent_no_code,
  count(*) FILTER (WHERE kind = 'links_unverified') AS links_unverified,
  count(*) FILTER (WHERE kind = 'links_healthy') AS links_healthy,
  count(*) FILTER (WHERE kind = 'links_other_health') AS links_other_health,
  count(*) FILTER (WHERE kind = 'price_writes_on') AS price_writes_on,
  count(*) FILTER (WHERE kind = 'stock_writes_on') AS stock_writes_on,
  count(*) FILTER (WHERE kind = 'sends') AS sends,
  count(*) FILTER (WHERE kind = 'sends_after_the_change') AS sends_after_the_change,
  count(*) FILTER (WHERE kind = 'sends_refused') AS sends_refused,
  count(*) FILTER (WHERE kind = 'sends_with_stock') AS sends_with_stock,
  count(*) FILTER (WHERE kind = 'sends_with_price') AS sends_with_price,
  count(*) FILTER (WHERE kind = 'sends_to_a_moved_code') AS sends_to_a_moved_code,
  count(*) FILTER (WHERE kind = 'sends_to_a_moved_code_codes') AS sends_to_a_moved_code_codes,
  count(*) FILTER (WHERE kind = 'moved_stock_sent') AS moved_stock_sent,
  count(*) FILTER (WHERE kind = 'moved_price_sent') AS moved_price_sent,
  count(*) FILTER (WHERE kind = 'moved_stock_last_more_than_right_variant') AS moved_stock_last_more_than_right_variant,
  count(*) FILTER (WHERE kind = 'moved_stock_last_right_variant_has_none') AS moved_stock_last_right_variant_has_none,
  count(*) FILTER (WHERE kind = 'moved_stock_last_less_than_right_variant') AS moved_stock_last_less_than_right_variant,
  count(*) FILTER (WHERE kind = 'moved_stock_last_zero_right_variant_has_some') AS moved_stock_last_zero_right_variant_has_some,
  count(*) FILTER (WHERE kind = 'moved_stock_last_same_as_right_variant') AS moved_stock_last_same_as_right_variant,
  count(*) FILTER (WHERE kind = 'moved_price_same_as_right_variant') AS moved_price_same_as_right_variant,
  count(*) FILTER (WHERE kind = 'moved_price_another_than_right_variant') AS moved_price_another_than_right_variant,
  count(*) FILTER (WHERE kind = 'moved_order_after_the_send') AS moved_order_after_the_send
FROM (
  WITH stores AS MATERIALIZED (SELECT c."Id", c."TenantId" FROM integration.platform_connections c WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'),
  links AS MATERIALIZED (SELECT k.* FROM catalog.marketplace_variant_links k JOIN stores AS c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId"),
  earlier AS MATERIALIZED (SELECT DISTINCT ON (u."ConnectionId", upper(btrim(r."ExternalCode"))) u."ConnectionId", upper(btrim(r."ExternalCode")) AS code, r."VariantId" FROM catalog.marketplace_comparison_runs u JOIN stores AS c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" JOIN catalog.marketplace_comparison_rows r ON r."TenantId" = u."TenantId" AND r."RunId" = u."Id" WHERE u."CreatedAt" < timestamptz '2026-12-31 20:29:00+00' AND r."VariantId" IS NOT NULL AND r."ExternalCode" IS NOT NULL AND r."Outcome" NOT IN ('MISSING', 'UNMATCHED') ORDER BY u."ConnectionId", upper(btrim(r."ExternalCode")), u."CreatedAt" DESC),
  moved AS MATERIALIZED (SELECT k."TenantId", k."ConnectionId", e.code, e."VariantId" AS old, k."VariantId" AS now FROM links AS k JOIN earlier AS e ON e."ConnectionId" = k."ConnectionId" AND e.code = upper(btrim(k."ExternalId")) WHERE e."VariantId" <> k."VariantId"),
  sends AS MATERIALIZED (SELECT g.* FROM integration.price_stock_send_log g JOIN stores AS c ON c."TenantId" = g."TenantId" AND c."Id" = g."ConnectionId"),
  hits AS MATERIALIZED (SELECT g."Id", g."TenantId", g."CreatedAt", g."NewQuantity", g."NewSalePrice", m.code, m.now FROM sends AS g JOIN moved AS m ON m."ConnectionId" = g."ConnectionId" AND m.old = g."VariantId" WHERE g."CreatedAt" < timestamptz '2026-12-31 20:29:00+00' AND g."Result" IN ('APPLIED', 'SUBMITTED', 'UNKNOWN')),
  last AS MATERIALIZED (SELECT DISTINCT ON (h.code) h.*, coalesce((SELECT sum(i."Available") FROM inventory.inventory_items i WHERE i."TenantId" = h."TenantId" AND i."VariantId" = h.now), 0) AS stock, (SELECT coalesce(v."DefaultSalePrice", p."DefaultSalePrice") FROM catalog.product_variants v JOIN catalog.products p ON p."TenantId" = v."TenantId" AND p."Id" = v."ProductId" WHERE v."TenantId" = h."TenantId" AND v."Id" = h.now) AS price FROM hits AS h ORDER BY h.code, h."CreatedAt" DESC)
  SELECT 'moved_codes' AS kind FROM moved AS m
  UNION ALL SELECT 'moved_codes_old_variant_without_link' AS kind FROM moved AS m WHERE NOT EXISTS (SELECT 1 FROM links AS k WHERE k."VariantId" = m.old)
  UNION ALL SELECT 'moved_codes_old_variant_without_link_other_card' AS kind FROM moved AS m JOIN catalog.product_variants a ON a."TenantId" = m."TenantId" AND a."Id" = m.old JOIN catalog.product_variants b ON b."TenantId" = m."TenantId" AND b."Id" = m.now WHERE a."ProductId" <> b."ProductId" AND NOT EXISTS (SELECT 1 FROM links AS k WHERE k."VariantId" = m.old)
  UNION ALL SELECT 'offers_last_sent_to_another_code' AS kind FROM links AS k JOIN inventory.channel_offers o ON o."TenantId" = k."TenantId" AND o."ConnectionId" = k."ConnectionId" AND o."VariantId" = k."VariantId" WHERE o."LastSentCode" IS NOT NULL AND upper(btrim(o."LastSentCode")) <> upper(btrim(k."ExternalId"))
  UNION ALL SELECT 'offers_last_sent_to_this_code' AS kind FROM links AS k JOIN inventory.channel_offers o ON o."TenantId" = k."TenantId" AND o."ConnectionId" = k."ConnectionId" AND o."VariantId" = k."VariantId" WHERE o."LastSentCode" IS NOT NULL AND upper(btrim(o."LastSentCode")) = upper(btrim(k."ExternalId"))
  UNION ALL SELECT 'offers_last_sent_no_code' AS kind FROM links AS k JOIN inventory.channel_offers o ON o."TenantId" = k."TenantId" AND o."ConnectionId" = k."ConnectionId" AND o."VariantId" = k."VariantId" WHERE o."LastSentCode" IS NULL
  UNION ALL SELECT 'links_unverified' AS kind FROM links AS k WHERE k."HealthStatus" = 'UNVERIFIED'
  UNION ALL SELECT 'links_healthy' AS kind FROM links AS k WHERE k."HealthStatus" IS NULL
  UNION ALL SELECT 'links_other_health' AS kind FROM links AS k WHERE k."HealthStatus" IS NOT NULL AND k."HealthStatus" <> 'UNVERIFIED'
  UNION ALL SELECT 'price_writes_on' AS kind FROM integration.connection_sync_policies p JOIN stores AS c ON c."Id" = p."ConnectionId" WHERE p."TenantId" = c."TenantId" AND p."Enabled" AND p."ResourceType" = 'PRICE_WRITE'
  UNION ALL SELECT 'stock_writes_on' AS kind FROM integration.connection_sync_policies p JOIN stores AS c ON c."Id" = p."ConnectionId" WHERE p."TenantId" = c."TenantId" AND p."Enabled" AND p."ResourceType" = 'STOCK_WRITE'
  UNION ALL SELECT 'sends' AS kind FROM sends AS g
  UNION ALL SELECT 'sends_after_the_change' AS kind FROM sends AS g WHERE g."CreatedAt" > timestamptz '2026-12-31 20:29:00+00'
  UNION ALL SELECT 'sends_refused' AS kind FROM sends AS g WHERE g."Result" = 'REJECTED'
  UNION ALL SELECT 'sends_with_stock' AS kind FROM sends AS g WHERE g."NewQuantity" IS NOT NULL
  UNION ALL SELECT 'sends_with_price' AS kind FROM sends AS g WHERE g."NewSalePrice" IS NOT NULL
  UNION ALL SELECT 'sends_to_a_moved_code' AS kind FROM hits AS h
  UNION ALL SELECT 'sends_to_a_moved_code_codes' AS kind FROM (SELECT DISTINCT h.code FROM hits AS h) AS d
  UNION ALL SELECT 'moved_stock_sent' AS kind FROM hits AS h WHERE h."NewQuantity" IS NOT NULL
  UNION ALL SELECT 'moved_price_sent' AS kind FROM hits AS h WHERE h."NewSalePrice" IS NOT NULL
  UNION ALL SELECT 'moved_stock_last_more_than_right_variant' AS kind FROM last AS h WHERE h."NewQuantity" > h.stock
  UNION ALL SELECT 'moved_stock_last_right_variant_has_none' AS kind FROM last AS h WHERE h."NewQuantity" > 0 AND h.stock <= 0
  UNION ALL SELECT 'moved_stock_last_less_than_right_variant' AS kind FROM last AS h WHERE h."NewQuantity" < h.stock
  UNION ALL SELECT 'moved_stock_last_zero_right_variant_has_some' AS kind FROM last AS h WHERE h."NewQuantity" = 0 AND h.stock > 0
  UNION ALL SELECT 'moved_stock_last_same_as_right_variant' AS kind FROM last AS h WHERE h."NewQuantity" = h.stock
  UNION ALL SELECT 'moved_price_same_as_right_variant' AS kind FROM last AS h WHERE h."NewSalePrice" = h.price
  UNION ALL SELECT 'moved_price_another_than_right_variant' AS kind FROM last AS h WHERE h."NewSalePrice" <> h.price
  UNION ALL SELECT 'moved_order_after_the_send' AS kind FROM last AS h WHERE EXISTS (SELECT 1 FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" WHERE l."TenantId" = h."TenantId" AND l."VariantId" = h.now AND o."OrderedAt" > h."CreatedAt")
) AS counted;
