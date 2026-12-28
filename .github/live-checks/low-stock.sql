-- Live check (live-check.yml preset sql): the Düşük Stok window's own line, worked out from the stock itself (ProductStockPolicy.IsLowStock over
-- the MAIN stock): low_models "model", low_colours "renk", low_sold_out "eksik varyant" of Düşük Stok Renkleri. low_cards are the cards those
-- colours are on, low_cards_of_many_colours the ones that hold more than one colour, low_cards_sold_out every sold-out variant on low_cards.
-- sold_out_with_stocked_twin: sold-out variants whose model holds the same options a second time with stock; anything but 0 means a doubled variant.
SELECT
  count(*) FILTER (WHERE unit = 'model') AS low_models,
  count(*) FILTER (WHERE unit = 'colour') AS low_colours,
  count(*) FILTER (WHERE unit = 'sold_out') AS low_sold_out,
  count(*) FILTER (WHERE unit = 'card') AS low_cards,
  count(*) FILTER (WHERE unit = 'many') AS low_cards_of_many_colours,
  count(*) FILTER (WHERE unit = 'card_sold_out') AS low_cards_sold_out,
  count(*) FILTER (WHERE unit = 'twin') AS sold_out_with_stocked_twin
FROM (
  WITH variants AS MATERIALIZED (
    SELECT v."Id" AS variant, v."ProductId" AS card, p."FamilyId" AS model,
      (SELECT upper(btrim(regexp_replace(part, '^[^:=]*[:=]', ''))) FROM unnest(string_to_array(v."OptionSignature", '|')) WITH ORDINALITY AS parts(part, place)
        WHERE upper(replace(regexp_replace(part, '[:=].*$', ''), ' ', '')) IN ('RENK', 'WEBCOLOR', 'COLOR', 'COLOUR') AND part ~ '[:=]' ORDER BY place LIMIT 1) AS colour,
      upper(replace(v."OptionSignature", ' ', '')) AS options,
      coalesce((SELECT sum(i."OnHand") FROM inventory.inventory_items i WHERE i."TenantId" = v."TenantId" AND i."VariantId" = v."Id" AND i."LocationCode" = 'MAIN'), 0) AS stock
    FROM catalog.product_variants v
    JOIN catalog.products p ON p."TenantId" = v."TenantId" AND p."Id" = v."ProductId"
    WHERE p."Status" <> 'Draft'
      AND (NOT EXISTS (SELECT 1 FROM catalog.marketplace_product_links l WHERE l."TenantId" = p."TenantId" AND l."ProductId" = p."Id")
        OR EXISTS (SELECT 1 FROM catalog.marketplace_product_links l JOIN integration.platform_connections c ON c."TenantId" = l."TenantId" AND c."Id" = l."ConnectionId"
          WHERE l."TenantId" = p."TenantId" AND l."ProductId" = p."Id" AND c."Status" IN ('ACTIVE', 'VERIFIED')))
  ), stocked AS (
    SELECT model FROM (SELECT model, card FROM variants GROUP BY model, card HAVING sum(stock) > 0) AS cards GROUP BY model
  ), low AS (
    SELECT card, model, coalesce(colour, '') AS colour, count(*) FILTER (WHERE stock <= 0) AS sold_out FROM variants
    WHERE model IN (SELECT model FROM stocked) GROUP BY card, model, coalesce(colour, '') HAVING count(*) FILTER (WHERE stock <= 0) >= (count(*) + 1) / 2
  )
  SELECT 'model' AS unit FROM low GROUP BY model
  UNION ALL
  SELECT 'colour' FROM low
  UNION ALL
  SELECT 'sold_out' FROM low CROSS JOIN LATERAL generate_series(1, sold_out)
  UNION ALL
  SELECT 'card' FROM low GROUP BY card
  UNION ALL
  SELECT 'many' FROM variants WHERE card IN (SELECT card FROM low) GROUP BY card HAVING count(DISTINCT coalesce(colour, '')) > 1
  UNION ALL
  SELECT 'card_sold_out' FROM variants WHERE stock <= 0 AND card IN (SELECT card FROM low)
  UNION ALL
  SELECT 'twin' FROM variants v WHERE v.stock <= 0 AND v.options <> '' AND EXISTS (SELECT 1 FROM variants t WHERE t.model = v.model AND t.options = v.options AND t.stock > 0)
) counted;
