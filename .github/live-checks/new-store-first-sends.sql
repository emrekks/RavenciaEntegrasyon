-- Before another workspace's store gets its first price and stock from the panel: how many values were never sent, how many prices the store shows
-- differently from the panel (the price read when the product was matched), and when the Stok ve Fiyat Kontrolü pass that sends them runs.
-- Every such workspace together, counts only; hours are counted one by one.
SELECT
  count(*) FILTER (WHERE kind = 'trendyol_offers') AS trendyol_offers,
  count(*) FILTER (WHERE kind = 'trendyol_price_never_sent') AS trendyol_price_never_sent,
  count(*) FILTER (WHERE kind = 'trendyol_stock_never_sent') AS trendyol_stock_never_sent,
  count(*) FILTER (WHERE kind = 'trendyol_store_price_known') AS trendyol_store_price_known,
  count(*) FILTER (WHERE kind = 'trendyol_store_price_same') AS trendyol_store_price_same,
  count(*) FILTER (WHERE kind = 'trendyol_panel_price_lower') AS trendyol_panel_price_lower,
  count(*) FILTER (WHERE kind = 'trendyol_panel_price_higher') AS trendyol_panel_price_higher,
  count(*) FILTER (WHERE kind = 'trendyol_price_apart_over_20_percent') AS trendyol_price_apart_over_20_percent,
  count(*) FILTER (WHERE kind = 'trendyol_waiting_price_would_change') AS trendyol_waiting_price_would_change,
  count(*) FILTER (WHERE kind = 'trendyol_check_on') AS trendyol_check_on,
  count(*) FILTER (WHERE kind = 'trendyol_check_every_hours') AS trendyol_check_every_hours,
  count(*) FILTER (WHERE kind = 'trendyol_check_never_queued') AS trendyol_check_never_queued,
  count(*) FILTER (WHERE kind = 'trendyol_check_queued_hours_ago') AS trendyol_check_queued_hours_ago,
  count(*) FILTER (WHERE kind = 'trendyol_check_waiting') AS trendyol_check_waiting,
  count(*) FILTER (WHERE kind = 'trendyol_check_done_24h') AS trendyol_check_done_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_offers') AS hepsiburada_offers,
  count(*) FILTER (WHERE kind = 'hepsiburada_price_never_sent') AS hepsiburada_price_never_sent,
  count(*) FILTER (WHERE kind = 'hepsiburada_stock_never_sent') AS hepsiburada_stock_never_sent,
  count(*) FILTER (WHERE kind = 'hepsiburada_store_price_known') AS hepsiburada_store_price_known,
  count(*) FILTER (WHERE kind = 'hepsiburada_store_price_same') AS hepsiburada_store_price_same,
  count(*) FILTER (WHERE kind = 'hepsiburada_panel_price_lower') AS hepsiburada_panel_price_lower,
  count(*) FILTER (WHERE kind = 'hepsiburada_panel_price_higher') AS hepsiburada_panel_price_higher,
  count(*) FILTER (WHERE kind = 'hepsiburada_price_apart_over_20_percent') AS hepsiburada_price_apart_over_20_percent,
  count(*) FILTER (WHERE kind = 'hepsiburada_waiting_price_would_change') AS hepsiburada_waiting_price_would_change,
  count(*) FILTER (WHERE kind = 'hepsiburada_check_on') AS hepsiburada_check_on,
  count(*) FILTER (WHERE kind = 'hepsiburada_check_every_hours') AS hepsiburada_check_every_hours,
  count(*) FILTER (WHERE kind = 'hepsiburada_check_never_queued') AS hepsiburada_check_never_queued,
  count(*) FILTER (WHERE kind = 'hepsiburada_check_queued_hours_ago') AS hepsiburada_check_queued_hours_ago,
  count(*) FILTER (WHERE kind = 'hepsiburada_check_waiting') AS hepsiburada_check_waiting,
  count(*) FILTER (WHERE kind = 'hepsiburada_check_done_24h') AS hepsiburada_check_done_24h,
  count(*) FILTER (WHERE kind = 'n11_offers') AS n11_offers,
  count(*) FILTER (WHERE kind = 'n11_price_never_sent') AS n11_price_never_sent,
  count(*) FILTER (WHERE kind = 'n11_stock_never_sent') AS n11_stock_never_sent,
  count(*) FILTER (WHERE kind = 'n11_store_price_known') AS n11_store_price_known,
  count(*) FILTER (WHERE kind = 'n11_store_price_same') AS n11_store_price_same,
  count(*) FILTER (WHERE kind = 'n11_panel_price_lower') AS n11_panel_price_lower,
  count(*) FILTER (WHERE kind = 'n11_panel_price_higher') AS n11_panel_price_higher,
  count(*) FILTER (WHERE kind = 'n11_price_apart_over_20_percent') AS n11_price_apart_over_20_percent,
  count(*) FILTER (WHERE kind = 'n11_waiting_price_would_change') AS n11_waiting_price_would_change,
  count(*) FILTER (WHERE kind = 'n11_check_on') AS n11_check_on,
  count(*) FILTER (WHERE kind = 'n11_check_every_hours') AS n11_check_every_hours,
  count(*) FILTER (WHERE kind = 'n11_check_never_queued') AS n11_check_never_queued,
  count(*) FILTER (WHERE kind = 'n11_check_queued_hours_ago') AS n11_check_queued_hours_ago,
  count(*) FILTER (WHERE kind = 'n11_check_waiting') AS n11_check_waiting,
  count(*) FILTER (WHERE kind = 'n11_check_done_24h') AS n11_check_done_24h
FROM (
  SELECT 'trendyol_offers' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL'
  UNION ALL
  SELECT 'trendyol_price_never_sent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND f."LastPriceHash" IS NULL
  UNION ALL
  SELECT 'trendyol_stock_never_sent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND f."LastStockProjectionVersion" IS NULL
  UNION ALL
  SELECT 'trendyol_store_price_known' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND f."LastSentSalePrice" IS NOT NULL
  UNION ALL
  SELECT 'trendyol_store_price_same' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND f."LastSentSalePrice" = f."SalePrice"
  UNION ALL
  SELECT 'trendyol_panel_price_lower' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND f."SalePrice" < f."LastSentSalePrice"
  UNION ALL
  SELECT 'trendyol_panel_price_higher' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND f."SalePrice" > f."LastSentSalePrice"
  UNION ALL
  SELECT 'trendyol_price_apart_over_20_percent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND abs(f."SalePrice" - f."LastSentSalePrice") > f."LastSentSalePrice" * 0.2
  UNION ALL
  SELECT 'trendyol_waiting_price_would_change' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND f."LastPriceHash" IS NULL AND f."SalePrice" <> f."LastSentSalePrice"
  UNION ALL
  SELECT 'trendyol_check_on' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT' AND p."Enabled"
  UNION ALL
  SELECT 'trendyol_check_every_hours' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" CROSS JOIN LATERAL generate_series(1, p."IntervalSeconds" / 3600) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT'
  UNION ALL
  SELECT 'trendyol_check_never_queued' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT' AND p."LastScheduledAt" IS NULL
  UNION ALL
  SELECT 'trendyol_check_queued_hours_ago' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" CROSS JOIN LATERAL generate_series(1, least(200, coalesce(CAST(extract(epoch FROM now() - p."LastScheduledAt") / 3600 AS integer), 0))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT'
  UNION ALL
  SELECT 'trendyol_check_waiting' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND j."JobType" = 'STOCK_RECONCILIATION' AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED', 'LEASED')
  UNION ALL
  SELECT 'trendyol_check_done_24h' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'TRENDYOL' AND j."JobType" = 'STOCK_RECONCILIATION' AND j."Status" = 'SUCCEEDED' AND j."CompletedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'hepsiburada_offers' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'hepsiburada_price_never_sent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."LastPriceHash" IS NULL
  UNION ALL
  SELECT 'hepsiburada_stock_never_sent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."LastStockProjectionVersion" IS NULL
  UNION ALL
  SELECT 'hepsiburada_store_price_known' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."LastSentSalePrice" IS NOT NULL
  UNION ALL
  SELECT 'hepsiburada_store_price_same' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."LastSentSalePrice" = f."SalePrice"
  UNION ALL
  SELECT 'hepsiburada_panel_price_lower' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."SalePrice" < f."LastSentSalePrice"
  UNION ALL
  SELECT 'hepsiburada_panel_price_higher' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."SalePrice" > f."LastSentSalePrice"
  UNION ALL
  SELECT 'hepsiburada_price_apart_over_20_percent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND abs(f."SalePrice" - f."LastSentSalePrice") > f."LastSentSalePrice" * 0.2
  UNION ALL
  SELECT 'hepsiburada_waiting_price_would_change' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND f."LastPriceHash" IS NULL AND f."SalePrice" <> f."LastSentSalePrice"
  UNION ALL
  SELECT 'hepsiburada_check_on' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT' AND p."Enabled"
  UNION ALL
  SELECT 'hepsiburada_check_every_hours' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" CROSS JOIN LATERAL generate_series(1, p."IntervalSeconds" / 3600) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT'
  UNION ALL
  SELECT 'hepsiburada_check_never_queued' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT' AND p."LastScheduledAt" IS NULL
  UNION ALL
  SELECT 'hepsiburada_check_queued_hours_ago' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" CROSS JOIN LATERAL generate_series(1, least(200, coalesce(CAST(extract(epoch FROM now() - p."LastScheduledAt") / 3600 AS integer), 0))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT'
  UNION ALL
  SELECT 'hepsiburada_check_waiting' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" = 'STOCK_RECONCILIATION' AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED', 'LEASED')
  UNION ALL
  SELECT 'hepsiburada_check_done_24h' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND j."JobType" = 'STOCK_RECONCILIATION' AND j."Status" = 'SUCCEEDED' AND j."CompletedAt" > now() - interval '24 hours'
  UNION ALL
  SELECT 'n11_offers' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11'
  UNION ALL
  SELECT 'n11_price_never_sent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND f."LastPriceHash" IS NULL
  UNION ALL
  SELECT 'n11_stock_never_sent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND f."LastStockProjectionVersion" IS NULL
  UNION ALL
  SELECT 'n11_store_price_known' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND f."LastSentSalePrice" IS NOT NULL
  UNION ALL
  SELECT 'n11_store_price_same' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND f."LastSentSalePrice" = f."SalePrice"
  UNION ALL
  SELECT 'n11_panel_price_lower' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND f."SalePrice" < f."LastSentSalePrice"
  UNION ALL
  SELECT 'n11_panel_price_higher' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND f."SalePrice" > f."LastSentSalePrice"
  UNION ALL
  SELECT 'n11_price_apart_over_20_percent' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND abs(f."SalePrice" - f."LastSentSalePrice") > f."LastSentSalePrice" * 0.2
  UNION ALL
  SELECT 'n11_waiting_price_would_change' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND f."LastPriceHash" IS NULL AND f."SalePrice" <> f."LastSentSalePrice"
  UNION ALL
  SELECT 'n11_check_on' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT' AND p."Enabled"
  UNION ALL
  SELECT 'n11_check_every_hours' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" CROSS JOIN LATERAL generate_series(1, p."IntervalSeconds" / 3600) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT'
  UNION ALL
  SELECT 'n11_check_never_queued' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT' AND p."LastScheduledAt" IS NULL
  UNION ALL
  SELECT 'n11_check_queued_hours_ago' AS kind FROM integration.connection_sync_policies p JOIN integration.platform_connections c ON c."TenantId" = p."TenantId" AND c."Id" = p."ConnectionId" CROSS JOIN LATERAL generate_series(1, least(200, coalesce(CAST(extract(epoch FROM now() - p."LastScheduledAt") / 3600 AS integer), 0))) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND p."ResourceType" = 'STOCK_RECONCILE_SHORT'
  UNION ALL
  SELECT 'n11_check_waiting' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" = 'STOCK_RECONCILIATION' AND j."Status" IN ('PENDING', 'RETRY_SCHEDULED', 'LEASED')
  UNION ALL
  SELECT 'n11_check_done_24h' AS kind FROM integration.jobs j JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'N11' AND j."JobType" = 'STOCK_RECONCILIATION' AND j."Status" = 'SUCCEEDED' AND j."CompletedAt" > now() - interval '24 hours'
) AS counted;
