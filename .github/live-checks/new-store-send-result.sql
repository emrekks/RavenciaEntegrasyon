-- What the price and stock sends of other workspaces' stores came to, by marketplace: the offers the panel sends (open_) and how many of them still hold
-- another price or stock than the marketplace last took; the paused ones, which no send carries, and the state their listing was last read in; the job
-- runs of 24 hours that ended without a result and what became of their jobs (a send whose answer is still awaited runs again); the send log's lines.
SELECT
  count(*) FILTER (WHERE kind = 'trendyol_open') AS trendyol_open,
  count(*) FILTER (WHERE kind = 'trendyol_open_never_sent') AS trendyol_open_never_sent,
  count(*) FILTER (WHERE kind = 'trendyol_open_price_differs') AS trendyol_open_price_differs,
  count(*) FILTER (WHERE kind = 'trendyol_open_stock_differs') AS trendyol_open_stock_differs,
  count(*) FILTER (WHERE kind = 'trendyol_paused') AS trendyol_paused,
  count(*) FILTER (WHERE kind = 'trendyol_paused_never_sent') AS trendyol_paused_never_sent,
  count(*) FILTER (WHERE kind = 'trendyol_paused_off_sale') AS trendyol_paused_off_sale,
  count(*) FILTER (WHERE kind = 'trendyol_paused_by_seller') AS trendyol_paused_by_seller,
  count(*) FILTER (WHERE kind = 'trendyol_paused_archived') AS trendyol_paused_archived,
  count(*) FILTER (WHERE kind = 'trendyol_paused_other_reason') AS trendyol_paused_other_reason,
  count(*) FILTER (WHERE kind = 'trendyol_paused_on_sale') AS trendyol_paused_on_sale,
  count(*) FILTER (WHERE kind = 'trendyol_paused_state_unknown') AS trendyol_paused_state_unknown,
  count(*) FILTER (WHERE kind = 'trendyol_paused_no_link') AS trendyol_paused_no_link,
  count(*) FILTER (WHERE kind = 'trendyol_paused_store_stock_above_zero') AS trendyol_paused_store_stock_above_zero,
  count(*) FILTER (WHERE kind = 'trendyol_again_24h') AS trendyol_again_24h,
  count(*) FILTER (WHERE kind = 'trendyol_again_waiting_for_answer') AS trendyol_again_waiting_for_answer,
  count(*) FILTER (WHERE kind = 'trendyol_again_price_stock') AS trendyol_again_price_stock,
  count(*) FILTER (WHERE kind = 'trendyol_again_reads') AS trendyol_again_reads,
  count(*) FILTER (WHERE kind = 'trendyol_again_succeeded_later') AS trendyol_again_succeeded_later,
  count(*) FILTER (WHERE kind = 'trendyol_again_still_going') AS trendyol_again_still_going,
  count(*) FILTER (WHERE kind = 'trendyol_again_ended_badly') AS trendyol_again_ended_badly,
  count(*) FILTER (WHERE kind = 'trendyol_lines_applied_24h') AS trendyol_lines_applied_24h,
  count(*) FILTER (WHERE kind = 'trendyol_lines_unchanged_24h') AS trendyol_lines_unchanged_24h,
  count(*) FILTER (WHERE kind = 'trendyol_lines_rejected_24h') AS trendyol_lines_rejected_24h,
  count(*) FILTER (WHERE kind = 'trendyol_lines_unknown_24h') AS trendyol_lines_unknown_24h,
  count(*) FILTER (WHERE kind = 'trendyol_lines_open_24h') AS trendyol_lines_open_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_open') AS hepsiburada_open,
  count(*) FILTER (WHERE kind = 'hepsiburada_open_never_sent') AS hepsiburada_open_never_sent,
  count(*) FILTER (WHERE kind = 'hepsiburada_open_price_differs') AS hepsiburada_open_price_differs,
  count(*) FILTER (WHERE kind = 'hepsiburada_open_stock_differs') AS hepsiburada_open_stock_differs,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused') AS hepsiburada_paused,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_never_sent') AS hepsiburada_paused_never_sent,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_off_sale') AS hepsiburada_paused_off_sale,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_by_seller') AS hepsiburada_paused_by_seller,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_archived') AS hepsiburada_paused_archived,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_other_reason') AS hepsiburada_paused_other_reason,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_on_sale') AS hepsiburada_paused_on_sale,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_state_unknown') AS hepsiburada_paused_state_unknown,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_no_link') AS hepsiburada_paused_no_link,
  count(*) FILTER (WHERE kind = 'hepsiburada_paused_store_stock_above_zero') AS hepsiburada_paused_store_stock_above_zero,
  count(*) FILTER (WHERE kind = 'hepsiburada_again_24h') AS hepsiburada_again_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_again_waiting_for_answer') AS hepsiburada_again_waiting_for_answer,
  count(*) FILTER (WHERE kind = 'hepsiburada_again_price_stock') AS hepsiburada_again_price_stock,
  count(*) FILTER (WHERE kind = 'hepsiburada_again_reads') AS hepsiburada_again_reads,
  count(*) FILTER (WHERE kind = 'hepsiburada_again_succeeded_later') AS hepsiburada_again_succeeded_later,
  count(*) FILTER (WHERE kind = 'hepsiburada_again_still_going') AS hepsiburada_again_still_going,
  count(*) FILTER (WHERE kind = 'hepsiburada_again_ended_badly') AS hepsiburada_again_ended_badly,
  count(*) FILTER (WHERE kind = 'hepsiburada_lines_applied_24h') AS hepsiburada_lines_applied_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_lines_unchanged_24h') AS hepsiburada_lines_unchanged_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_lines_rejected_24h') AS hepsiburada_lines_rejected_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_lines_unknown_24h') AS hepsiburada_lines_unknown_24h,
  count(*) FILTER (WHERE kind = 'hepsiburada_lines_open_24h') AS hepsiburada_lines_open_24h,
  count(*) FILTER (WHERE kind = 'n11_open') AS n11_open,
  count(*) FILTER (WHERE kind = 'n11_open_never_sent') AS n11_open_never_sent,
  count(*) FILTER (WHERE kind = 'n11_open_price_differs') AS n11_open_price_differs,
  count(*) FILTER (WHERE kind = 'n11_open_stock_differs') AS n11_open_stock_differs,
  count(*) FILTER (WHERE kind = 'n11_paused') AS n11_paused,
  count(*) FILTER (WHERE kind = 'n11_paused_never_sent') AS n11_paused_never_sent,
  count(*) FILTER (WHERE kind = 'n11_paused_off_sale') AS n11_paused_off_sale,
  count(*) FILTER (WHERE kind = 'n11_paused_by_seller') AS n11_paused_by_seller,
  count(*) FILTER (WHERE kind = 'n11_paused_archived') AS n11_paused_archived,
  count(*) FILTER (WHERE kind = 'n11_paused_other_reason') AS n11_paused_other_reason,
  count(*) FILTER (WHERE kind = 'n11_paused_on_sale') AS n11_paused_on_sale,
  count(*) FILTER (WHERE kind = 'n11_paused_state_unknown') AS n11_paused_state_unknown,
  count(*) FILTER (WHERE kind = 'n11_paused_no_link') AS n11_paused_no_link,
  count(*) FILTER (WHERE kind = 'n11_paused_store_stock_above_zero') AS n11_paused_store_stock_above_zero,
  count(*) FILTER (WHERE kind = 'n11_again_24h') AS n11_again_24h,
  count(*) FILTER (WHERE kind = 'n11_again_waiting_for_answer') AS n11_again_waiting_for_answer,
  count(*) FILTER (WHERE kind = 'n11_again_price_stock') AS n11_again_price_stock,
  count(*) FILTER (WHERE kind = 'n11_again_reads') AS n11_again_reads,
  count(*) FILTER (WHERE kind = 'n11_again_succeeded_later') AS n11_again_succeeded_later,
  count(*) FILTER (WHERE kind = 'n11_again_still_going') AS n11_again_still_going,
  count(*) FILTER (WHERE kind = 'n11_again_ended_badly') AS n11_again_ended_badly,
  count(*) FILTER (WHERE kind = 'n11_lines_applied_24h') AS n11_lines_applied_24h,
  count(*) FILTER (WHERE kind = 'n11_lines_unchanged_24h') AS n11_lines_unchanged_24h,
  count(*) FILTER (WHERE kind = 'n11_lines_rejected_24h') AS n11_lines_rejected_24h,
  count(*) FILTER (WHERE kind = 'n11_lines_unknown_24h') AS n11_lines_unknown_24h,
  count(*) FILTER (WHERE kind = 'n11_lines_open_24h') AS n11_lines_open_24h
FROM (
  SELECT lower(c."PlatformCode") || '_' || k.what AS kind
  FROM inventory.channel_offers f
  JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId"
  LEFT JOIN catalog.marketplace_variant_links l ON l."TenantId" = f."TenantId" AND l."ConnectionId" = f."ConnectionId" AND l."VariantId" = f."VariantId"
  LEFT JOIN inventory.inventory_items i ON i."TenantId" = f."TenantId" AND i."VariantId" = f."VariantId" AND i."LocationCode" = 'MAIN'
  CROSS JOIN LATERAL (
    SELECT 'open' AS what WHERE f."Status" = 'ACTIVE'
    UNION ALL
    SELECT 'open_never_sent' WHERE f."Status" = 'ACTIVE' AND (f."LastPriceHash" IS NULL OR f."LastStockProjectionVersion" IS NULL)
    UNION ALL
    SELECT 'open_price_differs' WHERE f."Status" = 'ACTIVE' AND f."SalePrice" <> f."LastSentSalePrice"
    UNION ALL
    SELECT 'open_stock_differs' WHERE f."Status" = 'ACTIVE' AND greatest(0, floor(i."Available" - f."SafetyStock")) <> f."LastSentQuantity"
    UNION ALL
    SELECT 'paused' WHERE f."Status" <> 'ACTIVE'
    UNION ALL
    SELECT 'paused_never_sent' WHERE f."Status" <> 'ACTIVE' AND f."LastPriceHash" IS NULL AND f."LastStockProjectionVersion" IS NULL
    UNION ALL
    SELECT 'paused_off_sale' WHERE f."Status" <> 'ACTIVE' AND l."SaleState" = 'OFF_SALE'
    UNION ALL
    SELECT CASE l."SaleStateReason" WHEN 'BY_SELLER' THEN 'paused_by_seller' WHEN 'ARCHIVED' THEN 'paused_archived' ELSE 'paused_other_reason' END WHERE f."Status" <> 'ACTIVE' AND l."SaleState" = 'OFF_SALE'
    UNION ALL
    SELECT 'paused_on_sale' WHERE f."Status" <> 'ACTIVE' AND l."SaleState" = 'ON_SALE'
    UNION ALL
    SELECT 'paused_state_unknown' WHERE f."Status" <> 'ACTIVE' AND l."Id" IS NOT NULL AND l."SaleState" IS NULL
    UNION ALL
    SELECT 'paused_no_link' WHERE f."Status" <> 'ACTIVE' AND l."Id" IS NULL
    UNION ALL
    SELECT 'paused_store_stock_above_zero' WHERE f."Status" <> 'ACTIVE' AND i."Available" > 0
  ) k
  WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED'
  UNION ALL
  SELECT lower(c."PlatformCode") || '_' || k.what AS kind
  FROM integration.job_attempts a
  JOIN integration.jobs j ON j."Id" = a."JobId"
  JOIN integration.platform_connections c ON c."TenantId" = j."TenantId" AND c."Id" = j."ConnectionId"
  CROSS JOIN LATERAL (
    SELECT 'again_24h' AS what
    UNION ALL
    SELECT 'again_waiting_for_answer' WHERE a."ErrorCode" = 'PRICE_INVENTORY_BATCH_PENDING'
    UNION ALL
    SELECT CASE WHEN j."JobType" = 'PRICE_INVENTORY_SYNC' THEN 'again_price_stock' ELSE 'again_reads' END
    UNION ALL
    SELECT CASE WHEN j."Status" = 'SUCCEEDED' THEN 'again_succeeded_later' WHEN j."Status" IN ('PENDING', 'LEASED', 'RETRY_SCHEDULED') THEN 'again_still_going' ELSE 'again_ended_badly' END
  ) k
  WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND a."StartedAt" > now() - interval '24 hours' AND a."Succeeded" IS FALSE
  UNION ALL
  SELECT lower(g."PlatformCode") || CASE g."Result" WHEN 'APPLIED' THEN '_lines_applied_24h' WHEN 'UNCHANGED' THEN '_lines_unchanged_24h' WHEN 'REJECTED' THEN '_lines_rejected_24h' WHEN 'UNKNOWN' THEN '_lines_unknown_24h' ELSE '_lines_open_24h' END AS kind
  FROM integration.price_stock_send_log g
  WHERE g."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND g."CreatedAt" > now() - interval '24 hours'
) AS counted;
