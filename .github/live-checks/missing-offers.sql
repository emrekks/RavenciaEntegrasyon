-- Linked variants without an offer in a store whose automatic price and stock writes are on: neither their stock nor their price goes there.
-- The owner's own stores (own_) and other workspaces' (new_) by marketplace: how many an offer can be opened for, how many lack a panel price or
-- a VAT rate, and how many had a stock movement since they were linked. Then what the first n11 send of another workspace would change: prices,
-- the largest drop and rise in percent (counted one by one, at most 1000), prices under half or over double, variants the panel has no stock of.
-- Last, whether the nightly Hepsiburada check of such a workspace is on and sends everything or the differences only, and how the panel price stands
-- against the price of a variant's newest Hepsiburada sale in 30 days before its discounts (the store's own Hepsiburada price is kept nowhere).
SELECT
  count(*) FILTER (WHERE kind = 'own_trendyol_missing') AS own_trendyol_missing,
  count(*) FILTER (WHERE kind = 'own_trendyol_openable') AS own_trendyol_openable,
  count(*) FILTER (WHERE kind = 'own_trendyol_no_price') AS own_trendyol_no_price,
  count(*) FILTER (WHERE kind = 'own_trendyol_no_vat') AS own_trendyol_no_vat,
  count(*) FILTER (WHERE kind = 'own_trendyol_stock_moved') AS own_trendyol_stock_moved,
  count(*) FILTER (WHERE kind = 'own_hepsiburada_missing') AS own_hepsiburada_missing,
  count(*) FILTER (WHERE kind = 'own_hepsiburada_openable') AS own_hepsiburada_openable,
  count(*) FILTER (WHERE kind = 'own_hepsiburada_no_price') AS own_hepsiburada_no_price,
  count(*) FILTER (WHERE kind = 'own_hepsiburada_no_vat') AS own_hepsiburada_no_vat,
  count(*) FILTER (WHERE kind = 'own_hepsiburada_stock_moved') AS own_hepsiburada_stock_moved,
  count(*) FILTER (WHERE kind = 'own_n11_missing') AS own_n11_missing,
  count(*) FILTER (WHERE kind = 'own_n11_openable') AS own_n11_openable,
  count(*) FILTER (WHERE kind = 'own_n11_no_price') AS own_n11_no_price,
  count(*) FILTER (WHERE kind = 'own_n11_no_vat') AS own_n11_no_vat,
  count(*) FILTER (WHERE kind = 'own_n11_stock_moved') AS own_n11_stock_moved,
  count(*) FILTER (WHERE kind = 'own_pazarama_missing') AS own_pazarama_missing,
  count(*) FILTER (WHERE kind = 'own_pazarama_openable') AS own_pazarama_openable,
  count(*) FILTER (WHERE kind = 'own_pazarama_no_price') AS own_pazarama_no_price,
  count(*) FILTER (WHERE kind = 'own_pazarama_no_vat') AS own_pazarama_no_vat,
  count(*) FILTER (WHERE kind = 'own_pazarama_stock_moved') AS own_pazarama_stock_moved,
  count(*) FILTER (WHERE kind = 'own_pttavm_missing') AS own_pttavm_missing,
  count(*) FILTER (WHERE kind = 'own_pttavm_openable') AS own_pttavm_openable,
  count(*) FILTER (WHERE kind = 'own_pttavm_no_price') AS own_pttavm_no_price,
  count(*) FILTER (WHERE kind = 'own_pttavm_no_vat') AS own_pttavm_no_vat,
  count(*) FILTER (WHERE kind = 'own_pttavm_stock_moved') AS own_pttavm_stock_moved,
  count(*) FILTER (WHERE kind = 'own_shopify_missing') AS own_shopify_missing,
  count(*) FILTER (WHERE kind = 'own_shopify_openable') AS own_shopify_openable,
  count(*) FILTER (WHERE kind = 'own_shopify_no_price') AS own_shopify_no_price,
  count(*) FILTER (WHERE kind = 'own_shopify_no_vat') AS own_shopify_no_vat,
  count(*) FILTER (WHERE kind = 'own_shopify_stock_moved') AS own_shopify_stock_moved,
  count(*) FILTER (WHERE kind = 'new_trendyol_missing') AS new_trendyol_missing,
  count(*) FILTER (WHERE kind = 'new_trendyol_openable') AS new_trendyol_openable,
  count(*) FILTER (WHERE kind = 'new_trendyol_no_price') AS new_trendyol_no_price,
  count(*) FILTER (WHERE kind = 'new_trendyol_no_vat') AS new_trendyol_no_vat,
  count(*) FILTER (WHERE kind = 'new_trendyol_stock_moved') AS new_trendyol_stock_moved,
  count(*) FILTER (WHERE kind = 'new_hepsiburada_missing') AS new_hepsiburada_missing,
  count(*) FILTER (WHERE kind = 'new_hepsiburada_openable') AS new_hepsiburada_openable,
  count(*) FILTER (WHERE kind = 'new_hepsiburada_no_price') AS new_hepsiburada_no_price,
  count(*) FILTER (WHERE kind = 'new_hepsiburada_no_vat') AS new_hepsiburada_no_vat,
  count(*) FILTER (WHERE kind = 'new_hepsiburada_stock_moved') AS new_hepsiburada_stock_moved,
  count(*) FILTER (WHERE kind = 'new_n11_missing') AS new_n11_missing,
  count(*) FILTER (WHERE kind = 'new_n11_openable') AS new_n11_openable,
  count(*) FILTER (WHERE kind = 'new_n11_no_price') AS new_n11_no_price,
  count(*) FILTER (WHERE kind = 'new_n11_no_vat') AS new_n11_no_vat,
  count(*) FILTER (WHERE kind = 'new_n11_stock_moved') AS new_n11_stock_moved,
  count(*) FILTER (WHERE kind = 'new_pazarama_missing') AS new_pazarama_missing,
  count(*) FILTER (WHERE kind = 'new_pazarama_openable') AS new_pazarama_openable,
  count(*) FILTER (WHERE kind = 'new_pazarama_no_price') AS new_pazarama_no_price,
  count(*) FILTER (WHERE kind = 'new_pazarama_no_vat') AS new_pazarama_no_vat,
  count(*) FILTER (WHERE kind = 'new_pazarama_stock_moved') AS new_pazarama_stock_moved,
  count(*) FILTER (WHERE kind = 'new_pttavm_missing') AS new_pttavm_missing,
  count(*) FILTER (WHERE kind = 'new_pttavm_openable') AS new_pttavm_openable,
  count(*) FILTER (WHERE kind = 'new_pttavm_no_price') AS new_pttavm_no_price,
  count(*) FILTER (WHERE kind = 'new_pttavm_no_vat') AS new_pttavm_no_vat,
  count(*) FILTER (WHERE kind = 'new_pttavm_stock_moved') AS new_pttavm_stock_moved,
  count(*) FILTER (WHERE kind = 'new_shopify_missing') AS new_shopify_missing,
  count(*) FILTER (WHERE kind = 'new_shopify_openable') AS new_shopify_openable,
  count(*) FILTER (WHERE kind = 'new_shopify_no_price') AS new_shopify_no_price,
  count(*) FILTER (WHERE kind = 'new_shopify_no_vat') AS new_shopify_no_vat,
  count(*) FILTER (WHERE kind = 'new_shopify_stock_moved') AS new_shopify_stock_moved,
  count(*) FILTER (WHERE kind = 'n11_price_changes') AS n11_price_changes,
  count(*) FILTER (WHERE kind = 'n11_price_zero_or_empty') AS n11_price_zero_or_empty,
  count(*) FILTER (WHERE kind = 'n11_panel_price_not_saved') AS n11_panel_price_not_saved,
  count(*) FILTER (WHERE kind = 'n11_store_price_unknown') AS n11_store_price_unknown,
  count(*) FILTER (WHERE kind = 'n11_below_half') AS n11_below_half,
  count(*) FILTER (WHERE kind = 'n11_above_double') AS n11_above_double,
  count(*) FILTER (WHERE kind = 'n11_panel_stock_zero') AS n11_panel_stock_zero,
  count(*) FILTER (WHERE kind = 'n11_biggest_drop_percent') AS n11_biggest_drop_percent,
  count(*) FILTER (WHERE kind = 'n11_biggest_rise_percent') AS n11_biggest_rise_percent,
  count(*) FILTER (WHERE kind = 'hepsiburada_night_check_on') AS hepsiburada_night_check_on,
  count(*) FILTER (WHERE kind = 'hepsiburada_night_check_sends_all') AS hepsiburada_night_check_sends_all,
  count(*) FILTER (WHERE kind = 'hepsiburada_night_check_sends_differences') AS hepsiburada_night_check_sends_differences,
  count(*) FILTER (WHERE kind = 'hepsiburada_day_checks_on') AS hepsiburada_day_checks_on,
  count(*) FILTER (WHERE kind = 'hepsiburada_sold_30_days') AS hepsiburada_sold_30_days,
  count(*) FILTER (WHERE kind = 'hepsiburada_sold_price_same') AS hepsiburada_sold_price_same,
  count(*) FILTER (WHERE kind = 'hepsiburada_sold_price_panel_lower') AS hepsiburada_sold_price_panel_lower,
  count(*) FILTER (WHERE kind = 'hepsiburada_sold_price_panel_higher') AS hepsiburada_sold_price_panel_higher,
  count(*) FILTER (WHERE kind = 'hepsiburada_sold_price_below_half') AS hepsiburada_sold_price_below_half,
  count(*) FILTER (WHERE kind = 'hepsiburada_sold_price_above_double') AS hepsiburada_sold_price_above_double,
  count(*) FILTER (WHERE kind = 'hepsiburada_sold_price_biggest_drop_percent') AS hepsiburada_sold_price_biggest_drop_percent,
  count(*) FILTER (WHERE kind = 'hepsiburada_sold_price_biggest_rise_percent') AS hepsiburada_sold_price_biggest_rise_percent
FROM (
  SELECT s.scope || lower(c."PlatformCode") || k.what AS kind
  FROM catalog.marketplace_variant_links l
  JOIN integration.platform_connections c ON c."TenantId" = l."TenantId" AND c."Id" = l."ConnectionId"
  JOIN catalog.product_variants v ON v."TenantId" = l."TenantId" AND v."Id" = l."VariantId"
  JOIN catalog.products p ON p."TenantId" = v."TenantId" AND p."Id" = v."ProductId"
  LEFT JOIN catalog.product_models m ON m."TenantId" = p."TenantId" AND m."Id" = p."FamilyId"
  CROSS JOIN LATERAL (SELECT CASE WHEN c."TenantId" = (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') THEN 'own_' ELSE 'new_' END AS scope) s
  CROSS JOIN LATERAL (
    SELECT CASE WHEN v."DefaultSalePrice" > 0 THEN v."DefaultSalePrice" WHEN p."DefaultSalePrice" > 0 THEN p."DefaultSalePrice" END AS sale,
      CASE WHEN v."DefaultListPrice" > 0 THEN v."DefaultListPrice" WHEN p."DefaultListPrice" > 0 THEN p."DefaultListPrice" END AS list
  ) a
  CROSS JOIN LATERAL (
    SELECT '_missing' AS what
    UNION ALL
    SELECT CASE WHEN a.sale IS NULL OR a.list < a.sale THEN '_no_price' WHEN m."VatRate" IS NULL THEN '_no_vat' ELSE '_openable' END
    UNION ALL
    SELECT '_stock_moved' WHERE EXISTS (SELECT 1 FROM inventory.inventory_items i JOIN inventory.stock_ledger_entries e ON e."TenantId" = i."TenantId" AND e."InventoryItemId" = i."Id"
      WHERE i."TenantId" = l."TenantId" AND i."VariantId" = l."VariantId" AND e."MovementType" IN ('ORDER_RECEIVED', 'MANUAL_ADJUSTMENT', 'RETURN_PASS') AND e."RecordedAt" > to_timestamp(CAST(CAST('x' || left(replace(CAST(l."Id" AS text), '-', ''), 12) AS bit(48)) AS bigint) / 1000.0))
  ) k
  WHERE c."Status" IN ('ACTIVE', 'VERIFIED') AND c."SettingsJson" LIKE '%"ExternalWritesEnabled":true%' AND l."ExternalId" <> '' AND (l."HealthStatus" IS NULL OR l."HealthStatus" <> 'UNLINKED')
    AND v."Status" = 'Active' AND p."Status" = 'Active' AND p."ArchivedAt" IS NULL
    AND (SELECT count(*) FROM integration.connection_sync_policies w WHERE w."TenantId" = c."TenantId" AND w."ConnectionId" = c."Id" AND w."Enabled" AND w."ResourceType" IN ('PRICE_WRITE', 'STOCK_WRITE')) = 2
    AND NOT EXISTS (SELECT 1 FROM inventory.channel_offers f WHERE f."TenantId" = l."TenantId" AND f."ConnectionId" = l."ConnectionId" AND f."VariantId" = l."VariantId")
  UNION ALL
  SELECT 'n11_' || k.what AS kind
  FROM inventory.channel_offers f
  JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId"
  JOIN catalog.product_variants v ON v."TenantId" = f."TenantId" AND v."Id" = f."VariantId"
  JOIN catalog.products p ON p."TenantId" = v."TenantId" AND p."Id" = v."ProductId"
  CROSS JOIN LATERAL (SELECT CASE WHEN f."FollowsPanelPrice" IS FALSE THEN f."SalePrice" WHEN v."DefaultSalePrice" > 0 THEN v."DefaultSalePrice" WHEN p."DefaultSalePrice" > 0 THEN p."DefaultSalePrice" ELSE f."SalePrice" END AS goes, f."LastSentSalePrice" AS there) a
  CROSS JOIN LATERAL (
    SELECT 'price_changes' AS what WHERE a.goes <> a.there
    UNION ALL
    SELECT 'price_zero_or_empty' WHERE a.goes IS NULL OR a.goes <= 0
    UNION ALL
    SELECT 'panel_price_not_saved' WHERE v."DefaultSalePrice" IS NULL AND p."DefaultSalePrice" IS NULL
    UNION ALL
    SELECT 'store_price_unknown' WHERE a.there IS NULL OR a.there <= 0
    UNION ALL
    SELECT 'below_half' WHERE a.goes < a.there / 2
    UNION ALL
    SELECT 'above_double' WHERE a.there > 0 AND a.goes > a.there * 2
    UNION ALL
    SELECT 'panel_stock_zero' WHERE NOT EXISTS (SELECT 1 FROM inventory.inventory_items i WHERE i."TenantId" = f."TenantId" AND i."VariantId" = f."VariantId" AND i."Available" > 0)
  ) k
  WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."PlatformCode" = 'N11' AND c."Status" <> 'DELETED' AND f."Status" = 'ACTIVE'
  UNION ALL
  SELECT CASE WHEN n.way < 0 THEN 'n11_biggest_drop_percent' ELSE 'n11_biggest_rise_percent' END AS kind
  FROM (
    SELECT sign(x.goes - x.there) AS way, least(1000, CAST(max(abs(x.goes - x.there) / x.there * 100) AS integer)) AS most
    FROM (
      SELECT CASE WHEN f."FollowsPanelPrice" IS FALSE THEN f."SalePrice" WHEN v."DefaultSalePrice" > 0 THEN v."DefaultSalePrice" WHEN p."DefaultSalePrice" > 0 THEN p."DefaultSalePrice" ELSE f."SalePrice" END AS goes, f."LastSentSalePrice" AS there
      FROM inventory.channel_offers f
      JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId"
      JOIN catalog.product_variants v ON v."TenantId" = f."TenantId" AND v."Id" = f."VariantId"
      JOIN catalog.products p ON p."TenantId" = v."TenantId" AND p."Id" = v."ProductId"
      WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."PlatformCode" = 'N11' AND c."Status" <> 'DELETED' AND f."Status" = 'ACTIVE' AND f."LastSentSalePrice" > 0
    ) x
    WHERE x.goes <> x.there
    GROUP BY 1
  ) n
  CROSS JOIN LATERAL generate_series(1, n.most) AS one(percent)
  UNION ALL
  SELECT 'hepsiburada_' || k.what AS kind
  FROM integration.full_stock_reconcile_schedules s
  JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
  CROSS JOIN LATERAL (
    SELECT 'night_check_on' AS what WHERE s."Frequency" <> 'OFF'
    UNION ALL
    SELECT 'night_check_sends_all' WHERE s."Mode" = 'FULL'
    UNION ALL
    SELECT 'night_check_sends_differences' WHERE s."Mode" = 'DIFF'
    UNION ALL
    SELECT 'day_checks_on' WHERE s."CycleMode" IS NOT NULL
  ) k
  WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."PlatformCode" = 'HEPSIBURADA' AND c."Status" <> 'DELETED'
  UNION ALL
  SELECT 'hepsiburada_sold_' || k.what AS kind
  FROM (
    SELECT DISTINCT ON (l."ConnectionId", l."VariantId") a.goes, h.there
    FROM catalog.marketplace_variant_links l
    JOIN integration.platform_connections c ON c."TenantId" = l."TenantId" AND c."Id" = l."ConnectionId"
    JOIN catalog.product_variants v ON v."TenantId" = l."TenantId" AND v."Id" = l."VariantId"
    JOIN catalog.products p ON p."TenantId" = v."TenantId" AND p."Id" = v."ProductId"
    JOIN sales.order_lines o ON o."TenantId" = l."TenantId" AND o."VariantId" = l."VariantId"
    JOIN sales.orders d ON d."TenantId" = o."TenantId" AND d."Id" = o."OrderId" AND d."ConnectionId" = l."ConnectionId"
    CROSS JOIN LATERAL (SELECT CASE WHEN v."DefaultSalePrice" > 0 THEN v."DefaultSalePrice" ELSE p."DefaultSalePrice" END AS goes) a
    CROSS JOIN LATERAL (SELECT o."UnitPrice" + coalesce(CAST(CAST(o."SourceSnapshotJson" AS jsonb) #>> '{hbDiscount,unitPrice,amount}' AS numeric), 0) + coalesce(CAST(CAST(o."SourceSnapshotJson" AS jsonb) #>> '{merchantDiscount,unitPrice,amount}' AS numeric), 0) AS there) h
    WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."PlatformCode" = 'HEPSIBURADA' AND c."Status" <> 'DELETED' AND o."UnitPrice" > 0 AND a.goes > 0 AND d."OrderedAt" > now() - interval '30 days'
    ORDER BY l."ConnectionId", l."VariantId", d."OrderedAt" DESC
  ) x
  CROSS JOIN LATERAL (
    SELECT '30_days' AS what
    UNION ALL
    SELECT 'price_same' WHERE x.goes = x.there
    UNION ALL
    SELECT 'price_panel_lower' WHERE x.goes < x.there
    UNION ALL
    SELECT 'price_panel_higher' WHERE x.goes > x.there
    UNION ALL
    SELECT 'price_below_half' WHERE x.goes < x.there / 2
    UNION ALL
    SELECT 'price_above_double' WHERE x.goes > x.there * 2
  ) k
  UNION ALL
  SELECT CASE WHEN n.way < 0 THEN 'hepsiburada_sold_price_biggest_drop_percent' ELSE 'hepsiburada_sold_price_biggest_rise_percent' END AS kind
  FROM (
    SELECT sign(x.goes - x.there) AS way, least(1000, CAST(max(abs(x.goes - x.there) / x.there * 100) AS integer)) AS most
    FROM (
    SELECT DISTINCT ON (l."ConnectionId", l."VariantId") a.goes, h.there
    FROM catalog.marketplace_variant_links l
    JOIN integration.platform_connections c ON c."TenantId" = l."TenantId" AND c."Id" = l."ConnectionId"
    JOIN catalog.product_variants v ON v."TenantId" = l."TenantId" AND v."Id" = l."VariantId"
    JOIN catalog.products p ON p."TenantId" = v."TenantId" AND p."Id" = v."ProductId"
    JOIN sales.order_lines o ON o."TenantId" = l."TenantId" AND o."VariantId" = l."VariantId"
    JOIN sales.orders d ON d."TenantId" = o."TenantId" AND d."Id" = o."OrderId" AND d."ConnectionId" = l."ConnectionId"
    CROSS JOIN LATERAL (SELECT CASE WHEN v."DefaultSalePrice" > 0 THEN v."DefaultSalePrice" ELSE p."DefaultSalePrice" END AS goes) a
    CROSS JOIN LATERAL (SELECT o."UnitPrice" + coalesce(CAST(CAST(o."SourceSnapshotJson" AS jsonb) #>> '{hbDiscount,unitPrice,amount}' AS numeric), 0) + coalesce(CAST(CAST(o."SourceSnapshotJson" AS jsonb) #>> '{merchantDiscount,unitPrice,amount}' AS numeric), 0) AS there) h
    WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."PlatformCode" = 'HEPSIBURADA' AND c."Status" <> 'DELETED' AND o."UnitPrice" > 0 AND a.goes > 0 AND d."OrderedAt" > now() - interval '30 days'
    ORDER BY l."ConnectionId", l."VariantId", d."OrderedAt" DESC
    ) x
    WHERE x.goes <> x.there
    GROUP BY 1
  ) n
  CROSS JOIN LATERAL generate_series(1, n.most) AS one(percent)
) AS k;
