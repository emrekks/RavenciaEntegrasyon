-- Live check (live-check.yml preset sql): how the last 90 days' Shopify orders of the installation's own workspace name their payment, read name by
-- name as ShopifyPaymentMeans does; the reports' card fee rests on it (StoreOrderCosts.PaymentFee: only delivery and transfer pay none). The names are
-- stored as text with the Turkish letters escaped (a backslash, then u0131). Each column is 1 (there is such an order) or 0, never how many.
SELECT
  count(*) FILTER (WHERE k.kind = 'delivery') AS any_on_delivery,
  count(*) FILTER (WHERE k.kind = 'transfer') AS any_transfer,
  count(*) FILTER (WHERE k.kind = 'card') AS any_card,
  count(*) FILTER (WHERE k.kind = 'mixed') AS any_mixed,
  count(*) FILTER (WHERE k.kind = 'unnamed') AS any_unnamed,
  count(*) FILTER (WHERE k.kind = 'other') AS any_other
FROM (SELECT DISTINCT CASE count(DISTINCT n.kind) WHEN 0 THEN 'unnamed' WHEN 1 THEN min(n.kind) ELSE 'mixed' END AS kind
  FROM sales.orders s
  JOIN integration.platform_connections c ON c."Id" = s."ConnectionId" AND c."PlatformCode" = 'SHOPIFY'
  LEFT JOIN LATERAL (SELECT CASE
      WHEN p.name ~ 'cash on delivery|^cod$|[(]cod[)]|kap(ı|i|.u0131)da' THEN 'delivery'
      WHEN p.name ~ 'bank deposit|transfer|money order|havale|eft' THEN 'transfer'
      WHEN p.name ~ 'gift|store credit|hediye|ma(ğ|.u011f)aza kredisi' THEN 'other'
      WHEN p.name ~ 'shopify payments|iyzico|paytr|stripe|credit|card|kredi|kart' THEN 'card'
      ELSE 'other' END AS kind
    FROM (SELECT replace(lower(btrim(part, ' "')), '_', ' ') AS name
      FROM unnest(string_to_array(substring(s."CustomerSnapshotJson"::text FROM '"paymentGatewayNames": ?[[]([^]]*)[]]'), ',')) part) p
    WHERE p.name <> '') n ON true
  WHERE s."TenantId" = (SELECT marker."TenantId" FROM iam.bootstrap_state marker WHERE marker."Key" = 'initial-owner') AND s."OrderedAt" > now() - interval '90 days'
  GROUP BY s."Id") k;
