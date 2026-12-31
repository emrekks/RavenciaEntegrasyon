-- Why another workspace's store holds listings and sold lines without a panel product, and why its price and stock values wait to be sent.
-- Every such workspace together, no name and no code: the reason the open warning gives, whether the sold line's code exists in the panel,
-- and per waiting value what the store was last known to hold.
SELECT
  count(*) FILTER (WHERE kind = 'hepsiburada_listing_several_cards') AS hepsiburada_listing_several_cards,
  count(*) FILTER (WHERE kind = 'hepsiburada_listing_code_not_in_panel') AS hepsiburada_listing_code_not_in_panel,
  count(*) FILTER (WHERE kind = 'hepsiburada_listing_taken_by_another_listing') AS hepsiburada_listing_taken_by_another_listing,
  count(*) FILTER (WHERE kind = 'hepsiburada_listing_several_candidates') AS hepsiburada_listing_several_candidates,
  count(*) FILTER (WHERE kind = 'hepsiburada_listing_colour_or_size_differs') AS hepsiburada_listing_colour_or_size_differs,
  count(*) FILTER (WHERE kind = 'hepsiburada_line_code_in_panel') AS hepsiburada_line_code_in_panel,
  count(*) FILTER (WHERE kind = 'hepsiburada_line_code_not_in_panel') AS hepsiburada_line_code_not_in_panel,
  count(*) FILTER (WHERE kind = 'hepsiburada_line_open') AS hepsiburada_line_open,
  count(*) FILTER (WHERE kind = 'n11_listing_several_cards') AS n11_listing_several_cards,
  count(*) FILTER (WHERE kind = 'n11_listing_code_not_in_panel') AS n11_listing_code_not_in_panel,
  count(*) FILTER (WHERE kind = 'n11_listing_taken_by_another_listing') AS n11_listing_taken_by_another_listing,
  count(*) FILTER (WHERE kind = 'n11_listing_several_candidates') AS n11_listing_several_candidates,
  count(*) FILTER (WHERE kind = 'n11_listing_colour_or_size_differs') AS n11_listing_colour_or_size_differs,
  count(*) FILTER (WHERE kind = 'n11_line_code_in_panel') AS n11_line_code_in_panel,
  count(*) FILTER (WHERE kind = 'n11_line_code_not_in_panel') AS n11_line_code_not_in_panel,
  count(*) FILTER (WHERE kind = 'n11_line_open') AS n11_line_open,
  count(*) FILTER (WHERE kind = 'trendyol_listing_several_cards') AS trendyol_listing_several_cards,
  count(*) FILTER (WHERE kind = 'trendyol_listing_code_not_in_panel') AS trendyol_listing_code_not_in_panel,
  count(*) FILTER (WHERE kind = 'trendyol_listing_taken_by_another_listing') AS trendyol_listing_taken_by_another_listing,
  count(*) FILTER (WHERE kind = 'trendyol_listing_several_candidates') AS trendyol_listing_several_candidates,
  count(*) FILTER (WHERE kind = 'trendyol_listing_colour_or_size_differs') AS trendyol_listing_colour_or_size_differs,
  count(*) FILTER (WHERE kind = 'trendyol_line_code_in_panel') AS trendyol_line_code_in_panel,
  count(*) FILTER (WHERE kind = 'trendyol_line_code_not_in_panel') AS trendyol_line_code_not_in_panel,
  count(*) FILTER (WHERE kind = 'trendyol_line_open') AS trendyol_line_open,
  count(*) FILTER (WHERE kind = 'due') AS due,
  count(*) FILTER (WHERE kind = 'due_stock_other') AS due_stock_other,
  count(*) FILTER (WHERE kind = 'due_stock_never_confirmed') AS due_stock_never_confirmed,
  count(*) FILTER (WHERE kind = 'due_price_other') AS due_price_other,
  count(*) FILTER (WHERE kind = 'due_price_never_confirmed') AS due_price_never_confirmed,
  count(*) FILTER (WHERE kind = 'due_stock_doubted') AS due_stock_doubted,
  count(*) FILTER (WHERE kind = 'due_price_doubted') AS due_price_doubted,
  count(*) FILTER (WHERE kind = 'due_code_changed') AS due_code_changed,
  count(*) FILTER (WHERE kind = 'due_in_flight') AS due_in_flight,
  count(*) FILTER (WHERE kind = 'due_seen_same_stock') AS due_seen_same_stock,
  count(*) FILTER (WHERE kind = 'due_seen_other_stock') AS due_seen_other_stock,
  count(*) FILTER (WHERE kind = 'due_seen_same_price') AS due_seen_same_price,
  count(*) FILTER (WHERE kind = 'due_never_seen') AS due_never_seen,
  count(*) FILTER (WHERE kind = 'due_over_30_minutes') AS due_over_30_minutes,
  count(*) FILTER (WHERE kind = 'due_new_offer') AS due_new_offer,
  count(*) FILTER (WHERE kind = 'price_stock_jobs_waiting') AS price_stock_jobs_waiting,
  count(*) FILTER (WHERE kind = 'stock_jobs_waiting') AS stock_jobs_waiting,
  count(*) FILTER (WHERE kind = 'stock_jobs_due') AS stock_jobs_due
FROM (
  SELECT 'hepsiburada_listing_several_cards' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%ayrı ürüne%'
  UNION ALL
  SELECT 'hepsiburada_listing_code_not_in_panel' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%Panelde aynı stok kodu%'
  UNION ALL
  SELECT 'hepsiburada_listing_taken_by_another_listing' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND (o."Summary" LIKE '%başka bir pazar yeri%' OR o."Summary" LIKE '%stok koduna bağlı%' OR o."Summary" LIKE '%başka bir panel varyantına%')
  UNION ALL
  SELECT 'hepsiburada_listing_several_candidates' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%aday çıktı%'
  UNION ALL
  SELECT 'hepsiburada_listing_colour_or_size_differs' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%rengi ve bedeni%'
  UNION ALL
  SELECT 'hepsiburada_line_code_in_panel' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND l."VariantId" IS NULL AND EXISTS (SELECT 1 FROM catalog.product_variants v WHERE v."TenantId" = l."TenantId" AND (v."Barcode" = l."Barcode" OR v."Sku" = l."Sku" OR v."Barcode" = l."Sku"))
  UNION ALL
  SELECT 'hepsiburada_line_code_not_in_panel' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND l."VariantId" IS NULL AND NOT EXISTS (SELECT 1 FROM catalog.product_variants v WHERE v."TenantId" = l."TenantId" AND (v."Barcode" = l."Barcode" OR v."Sku" = l."Sku" OR v."Barcode" = l."Sku"))
  UNION ALL
  SELECT 'hepsiburada_line_open' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND l."VariantId" IS NULL AND l."OrderedQuantity" > l."CancelledQuantity" + l."DeliveredQuantity" + l."ShippedQuantity"
  UNION ALL
  SELECT 'n11_listing_several_cards' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%ayrı ürüne%'
  UNION ALL
  SELECT 'n11_listing_code_not_in_panel' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%Panelde aynı stok kodu%'
  UNION ALL
  SELECT 'n11_listing_taken_by_another_listing' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND (o."Summary" LIKE '%başka bir pazar yeri%' OR o."Summary" LIKE '%stok koduna bağlı%' OR o."Summary" LIKE '%başka bir panel varyantına%')
  UNION ALL
  SELECT 'n11_listing_several_candidates' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%aday çıktı%'
  UNION ALL
  SELECT 'n11_listing_colour_or_size_differs' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%rengi ve bedeni%'
  UNION ALL
  SELECT 'n11_line_code_in_panel' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND l."VariantId" IS NULL AND EXISTS (SELECT 1 FROM catalog.product_variants v WHERE v."TenantId" = l."TenantId" AND (v."Barcode" = l."Barcode" OR v."Sku" = l."Sku" OR v."Barcode" = l."Sku"))
  UNION ALL
  SELECT 'n11_line_code_not_in_panel' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND l."VariantId" IS NULL AND NOT EXISTS (SELECT 1 FROM catalog.product_variants v WHERE v."TenantId" = l."TenantId" AND (v."Barcode" = l."Barcode" OR v."Sku" = l."Sku" OR v."Barcode" = l."Sku"))
  UNION ALL
  SELECT 'n11_line_open' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND l."VariantId" IS NULL AND l."OrderedQuantity" > l."CancelledQuantity" + l."DeliveredQuantity" + l."ShippedQuantity"
  UNION ALL
  SELECT 'trendyol_listing_several_cards' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%ayrı ürüne%'
  UNION ALL
  SELECT 'trendyol_listing_code_not_in_panel' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%Panelde aynı stok kodu%'
  UNION ALL
  SELECT 'trendyol_listing_taken_by_another_listing' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND (o."Summary" LIKE '%başka bir pazar yeri%' OR o."Summary" LIKE '%stok koduna bağlı%' OR o."Summary" LIKE '%başka bir panel varyantına%')
  UNION ALL
  SELECT 'trendyol_listing_several_candidates' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%aday çıktı%'
  UNION ALL
  SELECT 'trendyol_listing_colour_or_size_differs' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED' AND o."Summary" LIKE '%rengi ve bedeni%'
  UNION ALL
  SELECT 'trendyol_line_code_in_panel' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND l."VariantId" IS NULL AND EXISTS (SELECT 1 FROM catalog.product_variants v WHERE v."TenantId" = l."TenantId" AND (v."Barcode" = l."Barcode" OR v."Sku" = l."Sku" OR v."Barcode" = l."Sku"))
  UNION ALL
  SELECT 'trendyol_line_code_not_in_panel' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND l."VariantId" IS NULL AND NOT EXISTS (SELECT 1 FROM catalog.product_variants v WHERE v."TenantId" = l."TenantId" AND (v."Barcode" = l."Barcode" OR v."Sku" = l."Sku" OR v."Barcode" = l."Sku"))
  UNION ALL
  SELECT 'trendyol_line_open' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND l."VariantId" IS NULL AND l."OrderedQuantity" > l."CancelledQuantity" + l."DeliveredQuantity" + l."ShippedQuantity"
  UNION ALL
  SELECT 'due' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend"
  UNION ALL
  SELECT 'due_stock_other' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."StockConfirmed" <> w."StockDesired"
  UNION ALL
  SELECT 'due_stock_never_confirmed' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."StockConfirmed" IS NULL AND w."StockSuppressedThrough" IS NULL
  UNION ALL
  SELECT 'due_price_other' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND (w."PriceConfirmedSale" <> w."PriceDesiredSale" OR w."PriceConfirmedList" <> w."PriceDesiredList")
  UNION ALL
  SELECT 'due_price_never_confirmed' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."PriceConfirmedSale" IS NULL AND w."PriceSuppressedThrough" IS NULL
  UNION ALL
  SELECT 'due_stock_doubted' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."StockConfirmedState" IN ('UNKNOWN', 'AMBIGUOUS')
  UNION ALL
  SELECT 'due_price_doubted' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."PriceConfirmedState" IN ('UNKNOWN', 'AMBIGUOUS')
  UNION ALL
  SELECT 'due_code_changed' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND (w."StockConfirmedCode" <> w."Code" OR w."PriceConfirmedCode" <> w."Code")
  UNION ALL
  SELECT 'due_in_flight' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND (w."StockInFlightAt" IS NOT NULL OR w."PriceInFlightAt" IS NOT NULL)
  UNION ALL
  SELECT 'due_seen_same_stock' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."ObservedStock" = w."StockDesired"
  UNION ALL
  SELECT 'due_seen_other_stock' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."ObservedStock" <> w."StockDesired"
  UNION ALL
  SELECT 'due_seen_same_price' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."ObservedSale" = w."PriceDesiredSale"
  UNION ALL
  SELECT 'due_never_seen' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."ObservedAt" IS NULL
  UNION ALL
  SELECT 'due_over_30_minutes' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."UpdatedAt" < now() - interval '30 minutes'
  UNION ALL
  SELECT 'due_new_offer' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND w."NeedsSend" AND w."CreatedAt" > now() - interval '6 hours'
  UNION ALL
  SELECT 'price_stock_jobs_waiting' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%PRICE%'
  UNION ALL
  SELECT 'stock_jobs_waiting' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%STOCK%'
  UNION ALL
  SELECT 'stock_jobs_due' AS kind FROM integration.jobs j WHERE j."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND j."JobType" LIKE '%STOCK%' AND j."AvailableAt" <= now()
) AS counted;
