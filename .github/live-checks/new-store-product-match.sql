-- Live check (live-check.yml preset sql): how far the products of a store that a workspace other than the installation's own connected are
-- matched with the panel: the newest product read (received, skipped, failed), the links, what found no panel product, whether price and stock
-- are sent and where the marketplace differs from the panel. Counts of every such workspace together.
SELECT
  count(*) FILTER (WHERE kind = 'trendyol_product_reads_running') AS trendyol_product_reads_running,
  count(*) FILTER (WHERE kind = 'trendyol_product_reads_done') AS trendyol_product_reads_done,
  count(*) FILTER (WHERE kind = 'trendyol_product_reads_dead') AS trendyol_product_reads_dead,
  count(*) FILTER (WHERE kind = 'trendyol_products_received') AS trendyol_products_received,
  count(*) FILTER (WHERE kind = 'trendyol_products_skipped') AS trendyol_products_skipped,
  count(*) FILTER (WHERE kind = 'trendyol_products_failed') AS trendyol_products_failed,
  count(*) FILTER (WHERE kind = 'trendyol_variants_linked') AS trendyol_variants_linked,
  count(*) FILTER (WHERE kind = 'trendyol_variants_linked_unhealthy') AS trendyol_variants_linked_unhealthy,
  count(*) FILTER (WHERE kind = 'trendyol_cards_linked') AS trendyol_cards_linked,
  count(*) FILTER (WHERE kind = 'trendyol_listings_unmatched') AS trendyol_listings_unmatched,
  count(*) FILTER (WHERE kind = 'trendyol_order_lines_unmatched') AS trendyol_order_lines_unmatched,
  count(*) FILTER (WHERE kind = 'trendyol_sends_price') AS trendyol_sends_price,
  count(*) FILTER (WHERE kind = 'trendyol_sends_stock') AS trendyol_sends_stock,
  count(*) FILTER (WHERE kind = 'trendyol_price_differs') AS trendyol_price_differs,
  count(*) FILTER (WHERE kind = 'trendyol_stock_differs') AS trendyol_stock_differs,
  count(*) FILTER (WHERE kind = 'trendyol_waiting_to_send') AS trendyol_waiting_to_send,
  count(*) FILTER (WHERE kind = 'trendyol_sent_24h') AS trendyol_sent_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_product_reads_running') AS hepsiburada_product_reads_running,
  count(*) FILTER (WHERE kind = 'hepsiburada_product_reads_done') AS hepsiburada_product_reads_done,
  count(*) FILTER (WHERE kind = 'hepsiburada_product_reads_dead') AS hepsiburada_product_reads_dead,
  count(*) FILTER (WHERE kind = 'hepsiburada_products_received') AS hepsiburada_products_received,
  count(*) FILTER (WHERE kind = 'hepsiburada_products_skipped') AS hepsiburada_products_skipped,
  count(*) FILTER (WHERE kind = 'hepsiburada_products_failed') AS hepsiburada_products_failed,
  count(*) FILTER (WHERE kind = 'hepsiburada_variants_linked') AS hepsiburada_variants_linked,
  count(*) FILTER (WHERE kind = 'hepsiburada_variants_linked_unhealthy') AS hepsiburada_variants_linked_unhealthy,
  count(*) FILTER (WHERE kind = 'hepsiburada_cards_linked') AS hepsiburada_cards_linked,
  count(*) FILTER (WHERE kind = 'hepsiburada_listings_unmatched') AS hepsiburada_listings_unmatched,
  count(*) FILTER (WHERE kind = 'hepsiburada_order_lines_unmatched') AS hepsiburada_order_lines_unmatched,
  count(*) FILTER (WHERE kind = 'hepsiburada_sends_price') AS hepsiburada_sends_price,
  count(*) FILTER (WHERE kind = 'hepsiburada_sends_stock') AS hepsiburada_sends_stock,
  count(*) FILTER (WHERE kind = 'hepsiburada_price_differs') AS hepsiburada_price_differs,
  count(*) FILTER (WHERE kind = 'hepsiburada_stock_differs') AS hepsiburada_stock_differs,
  count(*) FILTER (WHERE kind = 'hepsiburada_waiting_to_send') AS hepsiburada_waiting_to_send,
  count(*) FILTER (WHERE kind = 'hepsiburada_sent_24h') AS hepsiburada_sent_24h,
  count(*) FILTER (WHERE kind = 'n11_product_reads_running') AS n11_product_reads_running,
  count(*) FILTER (WHERE kind = 'n11_product_reads_done') AS n11_product_reads_done,
  count(*) FILTER (WHERE kind = 'n11_product_reads_dead') AS n11_product_reads_dead,
  count(*) FILTER (WHERE kind = 'n11_products_received') AS n11_products_received,
  count(*) FILTER (WHERE kind = 'n11_products_skipped') AS n11_products_skipped,
  count(*) FILTER (WHERE kind = 'n11_products_failed') AS n11_products_failed,
  count(*) FILTER (WHERE kind = 'n11_variants_linked') AS n11_variants_linked,
  count(*) FILTER (WHERE kind = 'n11_variants_linked_unhealthy') AS n11_variants_linked_unhealthy,
  count(*) FILTER (WHERE kind = 'n11_cards_linked') AS n11_cards_linked,
  count(*) FILTER (WHERE kind = 'n11_listings_unmatched') AS n11_listings_unmatched,
  count(*) FILTER (WHERE kind = 'n11_order_lines_unmatched') AS n11_order_lines_unmatched,
  count(*) FILTER (WHERE kind = 'n11_sends_price') AS n11_sends_price,
  count(*) FILTER (WHERE kind = 'n11_sends_stock') AS n11_sends_stock,
  count(*) FILTER (WHERE kind = 'n11_price_differs') AS n11_price_differs,
  count(*) FILTER (WHERE kind = 'n11_stock_differs') AS n11_stock_differs,
  count(*) FILTER (WHERE kind = 'n11_waiting_to_send') AS n11_waiting_to_send,
  count(*) FILTER (WHERE kind = 'n11_sent_24h') AS n11_sent_24h,
  count(*) FILTER (WHERE kind = 'panel_cards') AS panel_cards,
  count(*) FILTER (WHERE kind = 'panel_variants') AS panel_variants,
  count(*) FILTER (WHERE kind = 'panel_variants_no_link') AS panel_variants_no_link,
  count(*) FILTER (WHERE kind = 'issues_open') AS issues_open
FROM (
  SELECT 'trendyol_product_reads_running' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'trendyol_product_reads_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'trendyol_product_reads_dead' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" = 'DEAD'
  UNION ALL
  SELECT 'trendyol_products_received' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressReceived" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'trendyol_products_skipped' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressSkipped" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'trendyol_products_failed' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressFailed" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'trendyol_variants_linked' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND k."HealthStatus" IS NULL
  UNION ALL
  SELECT 'trendyol_variants_linked_unhealthy' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND k."HealthStatus" IS NOT NULL
  UNION ALL
  SELECT 'trendyol_cards_linked' AS kind FROM catalog.products d WHERE d."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND EXISTS (SELECT 1 FROM catalog.product_variants v JOIN catalog.marketplace_variant_links k ON k."TenantId" = v."TenantId" AND k."VariantId" = v."Id" JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE v."TenantId" = d."TenantId" AND v."ProductId" = d."Id" AND k."HealthStatus" IS NULL AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL')
  UNION ALL
  SELECT 'trendyol_listings_unmatched' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED'
  UNION ALL
  SELECT 'trendyol_order_lines_unmatched' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND l."VariantId" IS NULL
  UNION ALL
  SELECT 'trendyol_sends_price' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."Enabled" AND p."ResourceType" = 'PRICE_WRITE'
  UNION ALL
  SELECT 'trendyol_sends_stock' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."Enabled" AND p."ResourceType" = 'STOCK_WRITE'
  UNION ALL
  SELECT 'trendyol_price_differs' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND w."ObservedSale" <> w."PriceDesiredSale"
  UNION ALL
  SELECT 'trendyol_stock_differs' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND w."ObservedStock" <> w."StockDesired"
  UNION ALL
  SELECT 'trendyol_waiting_to_send' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND w."NeedsSend"
  UNION ALL
  SELECT 'trendyol_sent_24h' AS kind FROM integration.price_stock_send_log l JOIN integration.platform_connections c ON c."TenantId" = l."TenantId" AND c."Id" = l."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND l."CreatedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'hepsiburada_product_reads_running' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'hepsiburada_product_reads_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'hepsiburada_product_reads_dead' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" = 'DEAD'
  UNION ALL
  SELECT 'hepsiburada_products_received' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressReceived" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'hepsiburada_products_skipped' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressSkipped" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'hepsiburada_products_failed' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressFailed" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'hepsiburada_variants_linked' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" IS NULL
  UNION ALL
  SELECT 'hepsiburada_variants_linked_unhealthy' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND k."HealthStatus" IS NOT NULL
  UNION ALL
  SELECT 'hepsiburada_cards_linked' AS kind FROM catalog.products d WHERE d."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND EXISTS (SELECT 1 FROM catalog.product_variants v JOIN catalog.marketplace_variant_links k ON k."TenantId" = v."TenantId" AND k."VariantId" = v."Id" JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE v."TenantId" = d."TenantId" AND v."ProductId" = d."Id" AND k."HealthStatus" IS NULL AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA')
  UNION ALL
  SELECT 'hepsiburada_listings_unmatched' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED'
  UNION ALL
  SELECT 'hepsiburada_order_lines_unmatched' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND l."VariantId" IS NULL
  UNION ALL
  SELECT 'hepsiburada_sends_price' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."Enabled" AND p."ResourceType" = 'PRICE_WRITE'
  UNION ALL
  SELECT 'hepsiburada_sends_stock' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."Enabled" AND p."ResourceType" = 'STOCK_WRITE'
  UNION ALL
  SELECT 'hepsiburada_price_differs' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND w."ObservedSale" <> w."PriceDesiredSale"
  UNION ALL
  SELECT 'hepsiburada_stock_differs' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND w."ObservedStock" <> w."StockDesired"
  UNION ALL
  SELECT 'hepsiburada_waiting_to_send' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND w."NeedsSend"
  UNION ALL
  SELECT 'hepsiburada_sent_24h' AS kind FROM integration.price_stock_send_log l JOIN integration.platform_connections c ON c."TenantId" = l."TenantId" AND c."Id" = l."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND l."CreatedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'n11_product_reads_running' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" NOT IN ('SUCCEEDED', 'DEAD', 'CANCELLED')
  UNION ALL
  SELECT 'n11_product_reads_done' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" = 'SUCCEEDED'
  UNION ALL
  SELECT 'n11_product_reads_dead' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."Status" = 'DEAD'
  UNION ALL
  SELECT 'n11_products_received' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressReceived" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'n11_products_skipped' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressSkipped" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'n11_products_failed' AS kind FROM integration.jobs j CROSS JOIN LATERAL generate_series(1, CAST(j."ProgressFailed" AS integer)) AS one(n) JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" LIKE '%PRODUCT_SYNC' AND j."CreatedAt" = (SELECT max(m."CreatedAt") FROM integration.jobs m WHERE m."ConnectionId" = c."Id" AND m."JobType" LIKE '%PRODUCT_SYNC')
  UNION ALL
  SELECT 'n11_variants_linked' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND k."HealthStatus" IS NULL
  UNION ALL
  SELECT 'n11_variants_linked_unhealthy' AS kind FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND k."HealthStatus" IS NOT NULL
  UNION ALL
  SELECT 'n11_cards_linked' AS kind FROM catalog.products d WHERE d."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND EXISTS (SELECT 1 FROM catalog.product_variants v JOIN catalog.marketplace_variant_links k ON k."TenantId" = v."TenantId" AND k."VariantId" = v."Id" JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE v."TenantId" = d."TenantId" AND v."ProductId" = d."Id" AND k."HealthStatus" IS NULL AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11')
  UNION ALL
  SELECT 'n11_listings_unmatched' AS kind FROM ops.operational_issues o JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND CAST(c."Id" AS text) = split_part(o."DedupeKey", ':', 2) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND o."Status" <> 'Resolved' AND o."Code" = 'PRODUCT_MAPPING_UNMATCHED'
  UNION ALL
  SELECT 'n11_order_lines_unmatched' AS kind FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND l."VariantId" IS NULL
  UNION ALL
  SELECT 'n11_sends_price' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."Enabled" AND p."ResourceType" = 'PRICE_WRITE'
  UNION ALL
  SELECT 'n11_sends_stock' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."Enabled" AND p."ResourceType" = 'STOCK_WRITE'
  UNION ALL
  SELECT 'n11_price_differs' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND w."ObservedSale" <> w."PriceDesiredSale"
  UNION ALL
  SELECT 'n11_stock_differs' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND w."ObservedStock" <> w."StockDesired"
  UNION ALL
  SELECT 'n11_waiting_to_send' AS kind FROM inventory.offer_write_states w JOIN integration.platform_connections c ON c."TenantId" = w."TenantId" AND c."Id" = w."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND w."NeedsSend"
  UNION ALL
  SELECT 'n11_sent_24h' AS kind FROM integration.price_stock_send_log l JOIN integration.platform_connections c ON c."TenantId" = l."TenantId" AND c."Id" = l."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND l."CreatedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'panel_cards' AS kind FROM catalog.products d WHERE d."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner')
  UNION ALL
  SELECT 'panel_variants' AS kind FROM catalog.product_variants v WHERE v."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner')
  UNION ALL
  SELECT 'panel_variants_no_link' AS kind FROM catalog.product_variants v WHERE v."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links k WHERE k."TenantId" = v."TenantId" AND k."VariantId" = v."Id")
  UNION ALL
  SELECT 'issues_open' AS kind FROM ops.operational_issues o WHERE o."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND o."Status" <> 'Resolved'
) AS seen;
