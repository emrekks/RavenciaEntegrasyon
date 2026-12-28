-- Live check (live-check.yml preset sql): how the last 90 days' Shopify orders of the installation's own workspace name their payment, which the
-- card fee of the reports rests on (StoreOrderCosts.PaymentFee). Each column is 1 (there is such an order) or 0, never how many.
SELECT
  count(*) FILTER (WHERE k.kind = 'delivery') AS any_on_delivery,
  count(*) FILTER (WHERE k.kind = 'transfer') AS any_transfer,
  count(*) FILTER (WHERE k.kind = 'card') AS any_card,
  count(*) FILTER (WHERE k.kind = 'unnamed') AS any_unnamed,
  count(*) FILTER (WHERE k.kind = 'other') AS any_other
FROM (SELECT DISTINCT CASE
    WHEN p.names IS NULL THEN 'unnamed'
    WHEN p.names ~* 'cash on delivery|\(cod\)|"cod"|kapıda|kapida' THEN 'delivery'
    WHEN p.names ~* 'bank deposit|bank transfer|havale|eft' THEN 'transfer'
    WHEN p.names ~* 'iyzico|paytr|stripe|shopify.payments|card|kart|kredi' THEN 'card'
    ELSE 'other' END AS kind
  FROM (SELECT substring(s."CustomerSnapshotJson"::text FROM '"paymentGatewayNames": ?(\[[^]]*\])') AS names FROM sales.orders s
    JOIN integration.platform_connections c ON c."Id" = s."ConnectionId" AND c."PlatformCode" = 'SHOPIFY'
    WHERE s."TenantId" = (SELECT marker."TenantId" FROM iam.bootstrap_state marker WHERE marker."Key" = 'initial-owner') AND s."OrderedAt" > now() - interval '90 days') p) k;
