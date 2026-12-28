-- Live check (live-check.yml preset sql): whether the first workspace carries the name that is fixed in the code today, counts only. Its code
-- must be "ravencia" before Shopify handles are built from it. label_sender_saved: the label's sender name is saved, not the built-in one.
SELECT
  count(*) AS workspaces,
  count(*) FILTER (WHERE t."Code" = 'ravencia') AS code_ravencia,
  count(*) FILTER (WHERE t."DisplayName" = 'Ravencia') AS name_ravencia,
  count(*) FILTER (WHERE EXISTS (SELECT 1 FROM iam.tenant_settings s WHERE s."TenantId" = t."Id" AND s."Key" = 'shipping-label' AND s."ValueJson"::text LIKE '%"senderName"%')) AS label_sender_saved,
  count(*) FILTER (WHERE EXISTS (SELECT 1 FROM catalog.products p WHERE p."TenantId" = t."Id" AND p."BrandId" IS NULL)) AS with_products_without_brand
FROM iam.tenants t;
