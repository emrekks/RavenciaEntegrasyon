-- Live check (live-check.yml preset sql): are the Hepsiburada codes a person typed over the read ones (link state UNVERIFIED) in a workspace
-- other than the installation's own the right variant's: against the marketplace reads before and after the change (before_..., after_...),
-- the listing's stock code, barcode, size and colour where a read kept them, the order lines and the offers. untouched_...: the links left as
-- they were, to compare with. Counts only.
SELECT
  count(*) FILTER (WHERE kind = 'typed') AS typed,
  count(*) FILTER (WHERE kind = 'untouched') AS untouched,
  count(*) FILTER (WHERE kind = 'typed_code_hbcv') AS typed_code_hbcv,
  count(*) FILTER (WHERE kind = 'typed_code_hbv') AS typed_code_hbv,
  count(*) FILTER (WHERE kind = 'typed_code_hbc_other') AS typed_code_hbc_other,
  count(*) FILTER (WHERE kind = 'untouched_code_hbcv') AS untouched_code_hbcv,
  count(*) FILTER (WHERE kind = 'untouched_code_hbv') AS untouched_code_hbv,
  count(*) FILTER (WHERE kind = 'typed_code_on_two_variants') AS typed_code_on_two_variants,
  count(*) FILTER (WHERE kind = 'typed_has_seller_code') AS typed_has_seller_code,
  count(*) FILTER (WHERE kind = 'typed_seen_since') AS typed_seen_since,
  count(*) FILTER (WHERE kind = 'typed_variant_archived') AS typed_variant_archived,
  count(*) FILTER (WHERE kind = 'typed_panel_twin') AS typed_panel_twin,
  count(*) FILTER (WHERE kind = 'runs_before') AS runs_before,
  count(*) FILTER (WHERE kind = 'runs_before_with_rows') AS runs_before_with_rows,
  count(*) FILTER (WHERE kind = 'runs_during') AS runs_during,
  count(*) FILTER (WHERE kind = 'runs_during_with_rows') AS runs_during_with_rows,
  count(*) FILTER (WHERE kind = 'runs_after') AS runs_after,
  count(*) FILTER (WHERE kind = 'runs_after_with_rows') AS runs_after_with_rows,
  count(*) FILTER (WHERE kind = 'runs_nightly_read') AS runs_nightly_read,
  count(*) FILTER (WHERE kind = 'runs_nightly_verify') AS runs_nightly_verify,
  count(*) FILTER (WHERE kind = 'runs_offer_prices') AS runs_offer_prices,
  count(*) FILTER (WHERE kind = 'runs_manual') AS runs_manual,
  count(*) FILTER (WHERE kind = 'after_total_listingsread') AS after_total_listingsread,
  count(*) FILTER (WHERE kind = 'after_total_same') AS after_total_same,
  count(*) FILTER (WHERE kind = 'after_total_different') AS after_total_different,
  count(*) FILTER (WHERE kind = 'after_total_unmatched') AS after_total_unmatched,
  count(*) FILTER (WHERE kind = 'after_total_missing') AS after_total_missing,
  count(*) FILTER (WHERE kind = 'after_total_skipped') AS after_total_skipped,
  count(*) FILTER (WHERE kind = 'after_total_unreadable') AS after_total_unreadable,
  count(*) FILTER (WHERE kind = 'after_total_listshifts') AS after_total_listshifts,
  count(*) FILTER (WHERE kind = 'after_total_passiveoffer') AS after_total_passiveoffer,
  count(*) FILTER (WHERE kind = 'after_total_secondlisting') AS after_total_secondlisting,
  count(*) FILTER (WHERE kind = 'typed_before_listed_same_variant') AS typed_before_listed_same_variant,
  count(*) FILTER (WHERE kind = 'typed_before_listed_other_variant') AS typed_before_listed_other_variant,
  count(*) FILTER (WHERE kind = 'typed_before_listed_unmatched') AS typed_before_listed_unmatched,
  count(*) FILTER (WHERE kind = 'typed_before_not_on_marketplace') AS typed_before_not_on_marketplace,
  count(*) FILTER (WHERE kind = 'typed_before_code_never_read') AS typed_before_code_never_read,
  count(*) FILTER (WHERE kind = 'untouched_before_listed_same_variant') AS untouched_before_listed_same_variant,
  count(*) FILTER (WHERE kind = 'untouched_before_listed_other_variant') AS untouched_before_listed_other_variant,
  count(*) FILTER (WHERE kind = 'untouched_before_listed_unmatched') AS untouched_before_listed_unmatched,
  count(*) FILTER (WHERE kind = 'untouched_before_not_on_marketplace') AS untouched_before_not_on_marketplace,
  count(*) FILTER (WHERE kind = 'untouched_before_code_never_read') AS untouched_before_code_never_read,
  count(*) FILTER (WHERE kind = 'typed_after_listed_same_variant') AS typed_after_listed_same_variant,
  count(*) FILTER (WHERE kind = 'typed_after_listed_other_variant') AS typed_after_listed_other_variant,
  count(*) FILTER (WHERE kind = 'typed_after_listed_unmatched') AS typed_after_listed_unmatched,
  count(*) FILTER (WHERE kind = 'typed_after_not_on_marketplace') AS typed_after_not_on_marketplace,
  count(*) FILTER (WHERE kind = 'typed_after_code_never_read') AS typed_after_code_never_read,
  count(*) FILTER (WHERE kind = 'typed_after_same') AS typed_after_same,
  count(*) FILTER (WHERE kind = 'typed_after_different') AS typed_after_different,
  count(*) FILTER (WHERE kind = 'typed_after_skipped') AS typed_after_skipped,
  count(*) FILTER (WHERE kind = 'typed_after_unreadable') AS typed_after_unreadable,
  count(*) FILTER (WHERE kind = 'typed_after_passive_offer') AS typed_after_passive_offer,
  count(*) FILTER (WHERE kind = 'typed_after_second_listing') AS typed_after_second_listing,
  count(*) FILTER (WHERE kind = 'typed_after_not_approved') AS typed_after_not_approved,
  count(*) FILTER (WHERE kind = 'untouched_after_listed_same_variant') AS untouched_after_listed_same_variant,
  count(*) FILTER (WHERE kind = 'untouched_after_listed_other_variant') AS untouched_after_listed_other_variant,
  count(*) FILTER (WHERE kind = 'untouched_after_listed_unmatched') AS untouched_after_listed_unmatched,
  count(*) FILTER (WHERE kind = 'untouched_after_not_on_marketplace') AS untouched_after_not_on_marketplace,
  count(*) FILTER (WHERE kind = 'untouched_after_code_never_read') AS untouched_after_code_never_read,
  count(*) FILTER (WHERE kind = 'untouched_after_same') AS untouched_after_same,
  count(*) FILTER (WHERE kind = 'untouched_after_different') AS untouched_after_different,
  count(*) FILTER (WHERE kind = 'untouched_after_skipped') AS untouched_after_skipped,
  count(*) FILTER (WHERE kind = 'untouched_after_unreadable') AS untouched_after_unreadable,
  count(*) FILTER (WHERE kind = 'untouched_after_passive_offer') AS untouched_after_passive_offer,
  count(*) FILTER (WHERE kind = 'untouched_after_second_listing') AS untouched_after_second_listing,
  count(*) FILTER (WHERE kind = 'untouched_after_not_approved') AS untouched_after_not_approved,
  count(*) FILTER (WHERE kind = 'typed_before_unmatched_seller_code_same') AS typed_before_unmatched_seller_code_same,
  count(*) FILTER (WHERE kind = 'typed_before_unmatched_barcode_same') AS typed_before_unmatched_barcode_same,
  count(*) FILTER (WHERE kind = 'typed_before_unmatched_barcode_missing') AS typed_before_unmatched_barcode_missing,
  count(*) FILTER (WHERE kind = 'typed_before_unmatched_codes_name_another_variant') AS typed_before_unmatched_codes_name_another_variant,
  count(*) FILTER (WHERE kind = 'typed_before_unmatched_codes_name_none') AS typed_before_unmatched_codes_name_none,
  count(*) FILTER (WHERE kind = 'typed_before_unmatched_size_known') AS typed_before_unmatched_size_known,
  count(*) FILTER (WHERE kind = 'typed_before_unmatched_size_same') AS typed_before_unmatched_size_same,
  count(*) FILTER (WHERE kind = 'typed_before_unmatched_colour_same') AS typed_before_unmatched_colour_same,
  count(*) FILTER (WHERE kind = 'typed_after_unmatched_seller_code_same') AS typed_after_unmatched_seller_code_same,
  count(*) FILTER (WHERE kind = 'typed_after_unmatched_barcode_same') AS typed_after_unmatched_barcode_same,
  count(*) FILTER (WHERE kind = 'typed_after_unmatched_barcode_missing') AS typed_after_unmatched_barcode_missing,
  count(*) FILTER (WHERE kind = 'typed_after_unmatched_codes_name_another_variant') AS typed_after_unmatched_codes_name_another_variant,
  count(*) FILTER (WHERE kind = 'typed_after_unmatched_codes_name_none') AS typed_after_unmatched_codes_name_none,
  count(*) FILTER (WHERE kind = 'typed_after_unmatched_size_known') AS typed_after_unmatched_size_known,
  count(*) FILTER (WHERE kind = 'typed_after_unmatched_size_same') AS typed_after_unmatched_size_same,
  count(*) FILTER (WHERE kind = 'typed_after_unmatched_colour_same') AS typed_after_unmatched_colour_same,
  count(*) FILTER (WHERE kind = 'typed_before_other_same_options') AS typed_before_other_same_options,
  count(*) FILTER (WHERE kind = 'typed_before_other_same_model') AS typed_before_other_same_model,
  count(*) FILTER (WHERE kind = 'typed_before_other_same_product') AS typed_before_other_same_product,
  count(*) FILTER (WHERE kind = 'typed_had_another_code') AS typed_had_another_code,
  count(*) FILTER (WHERE kind = 'typed_had_no_code_read') AS typed_had_no_code_read,
  count(*) FILTER (WHERE kind = 'typed_old_code_now_on_another_variant') AS typed_old_code_now_on_another_variant,
  count(*) FILTER (WHERE kind = 'typed_old_code_now_on_none') AS typed_old_code_now_on_none,
  count(*) FILTER (WHERE kind = 'typed_old_code_still_listed_unmatched') AS typed_old_code_still_listed_unmatched,
  count(*) FILTER (WHERE kind = 'typed_old_code_hbcv') AS typed_old_code_hbcv,
  count(*) FILTER (WHERE kind = 'typed_old_code_hbv') AS typed_old_code_hbv,
  count(*) FILTER (WHERE kind = 'after_listing_no_variant') AS after_listing_no_variant,
  count(*) FILTER (WHERE kind = 'after_listing_no_variant_in_stock') AS after_listing_no_variant_in_stock,
  count(*) FILTER (WHERE kind = 'before_listing_no_variant') AS before_listing_no_variant,
  count(*) FILTER (WHERE kind = 'typed_note') AS typed_note,
  count(*) FILTER (WHERE kind = 'typed_note_names_variant') AS typed_note_names_variant,
  count(*) FILTER (WHERE kind = 'typed_offer_active') AS typed_offer_active,
  count(*) FILTER (WHERE kind = 'typed_offer_not_active') AS typed_offer_not_active,
  count(*) FILTER (WHERE kind = 'typed_offer_none') AS typed_offer_none,
  count(*) FILTER (WHERE kind = 'untouched_offer_active') AS untouched_offer_active,
  count(*) FILTER (WHERE kind = 'untouched_offer_not_active') AS untouched_offer_not_active,
  count(*) FILTER (WHERE kind = 'untouched_offer_none') AS untouched_offer_none,
  count(*) FILTER (WHERE kind = 'offer_without_link') AS offer_without_link,
  count(*) FILTER (WHERE kind = 'published_listing_records') AS published_listing_records,
  count(*) FILTER (WHERE kind = 'order_lines') AS order_lines,
  count(*) FILTER (WHERE kind = 'order_lines_code_read') AS order_lines_code_read,
  count(*) FILTER (WHERE kind = 'order_lines_no_variant') AS order_lines_no_variant,
  count(*) FILTER (WHERE kind = 'order_typed') AS order_typed,
  count(*) FILTER (WHERE kind = 'order_typed_variant_same') AS order_typed_variant_same,
  count(*) FILTER (WHERE kind = 'order_typed_variant_other') AS order_typed_variant_other,
  count(*) FILTER (WHERE kind = 'order_typed_seller_code_same') AS order_typed_seller_code_same,
  count(*) FILTER (WHERE kind = 'order_typed_barcode_same') AS order_typed_barcode_same,
  count(*) FILTER (WHERE kind = 'order_typed_names_another_variant') AS order_typed_names_another_variant,
  count(*) FILTER (WHERE kind = 'order_typed_names_none') AS order_typed_names_none,
  count(*) FILTER (WHERE kind = 'order_typed_codes') AS order_typed_codes,
  count(*) FILTER (WHERE kind = 'order_untouched') AS order_untouched,
  count(*) FILTER (WHERE kind = 'order_untouched_variant_same') AS order_untouched_variant_same,
  count(*) FILTER (WHERE kind = 'order_untouched_variant_other') AS order_untouched_variant_other,
  count(*) FILTER (WHERE kind = 'order_untouched_seller_code_same') AS order_untouched_seller_code_same,
  count(*) FILTER (WHERE kind = 'order_untouched_barcode_same') AS order_untouched_barcode_same,
  count(*) FILTER (WHERE kind = 'order_untouched_names_another_variant') AS order_untouched_names_another_variant,
  count(*) FILTER (WHERE kind = 'order_untouched_names_none') AS order_untouched_names_none,
  count(*) FILTER (WHERE kind = 'order_untouched_codes') AS order_untouched_codes,
  count(*) FILTER (WHERE kind = 'order_code_no_link') AS order_code_no_link,
  count(*) FILTER (WHERE kind = 'order_lines_since') AS order_lines_since,
  count(*) FILTER (WHERE kind = 'order_lines_since_no_variant') AS order_lines_since_no_variant,
  count(*) FILTER (WHERE kind = 'stock_moves_since') AS stock_moves_since,
  count(*) FILTER (WHERE kind = 'stock_moves_since_older_order') AS stock_moves_since_older_order,
  count(*) FILTER (WHERE kind = 'stock_moves_since_out') AS stock_moves_since_out,
  count(*) FILTER (WHERE kind = 'stock_moves_since_other_variant') AS stock_moves_since_other_variant,
  count(*) FILTER (WHERE kind = 'pair') AS pair,
  count(*) FILTER (WHERE kind = 'pair_same_colour_other_size') AS pair_same_colour_other_size,
  count(*) FILTER (WHERE kind = 'pair_same_size_other_colour') AS pair_same_size_other_colour,
  count(*) FILTER (WHERE kind = 'pair_both_other') AS pair_both_other,
  count(*) FILTER (WHERE kind = 'pair_no_options') AS pair_no_options,
  count(*) FILTER (WHERE kind = 'pair_two_way') AS pair_two_way,
  count(*) FILTER (WHERE kind = 'pair_other_side_typed_too') AS pair_other_side_typed_too,
  count(*) FILTER (WHERE kind = 'pair_models') AS pair_models,
  count(*) FILTER (WHERE kind = 'pair_variant_changed_that_evening') AS pair_variant_changed_that_evening,
  count(*) FILTER (WHERE kind = 'typed_code_order_is_list_order') AS typed_code_order_is_list_order,
  count(*) FILTER (WHERE kind = 'typed_code_order_is_stock_code_order') AS typed_code_order_is_stock_code_order,
  count(*) FILTER (WHERE kind = 'typed_code_order_is_size_order') AS typed_code_order_is_size_order,
  count(*) FILTER (WHERE kind = 'typed_models') AS typed_models,
  count(*) FILTER (WHERE kind = 'pair_order') AS pair_order,
  count(*) FILTER (WHERE kind = 'pair_order_attributes') AS pair_order_attributes,
  count(*) FILTER (WHERE kind = 'pair_order_barcode_of_read_variant') AS pair_order_barcode_of_read_variant,
  count(*) FILTER (WHERE kind = 'pair_order_barcode_of_typed_variant') AS pair_order_barcode_of_typed_variant,
  count(*) FILTER (WHERE kind = 'pair_order_title_colour_read') AS pair_order_title_colour_read,
  count(*) FILTER (WHERE kind = 'pair_order_title_colour_typed') AS pair_order_title_colour_typed,
  count(*) FILTER (WHERE kind = 'pair_order_title_colour_silent') AS pair_order_title_colour_silent,
  count(*) FILTER (WHERE kind = 'pair_order_title_size_read') AS pair_order_title_size_read,
  count(*) FILTER (WHERE kind = 'pair_order_title_size_typed') AS pair_order_title_size_typed,
  count(*) FILTER (WHERE kind = 'pair_order_title_size_silent') AS pair_order_title_size_silent,
  count(*) FILTER (WHERE kind = 'pair_order_record_colour_read') AS pair_order_record_colour_read,
  count(*) FILTER (WHERE kind = 'pair_order_record_colour_typed') AS pair_order_record_colour_typed,
  count(*) FILTER (WHERE kind = 'pair_order_record_colour_silent') AS pair_order_record_colour_silent,
  count(*) FILTER (WHERE kind = 'pair_order_record_size_read') AS pair_order_record_size_read,
  count(*) FILTER (WHERE kind = 'pair_order_record_size_typed') AS pair_order_record_size_typed,
  count(*) FILTER (WHERE kind = 'pair_order_record_size_silent') AS pair_order_record_size_silent,
  count(*) FILTER (WHERE kind = 'untouched_order') AS untouched_order,
  count(*) FILTER (WHERE kind = 'untouched_order_title_colour_own') AS untouched_order_title_colour_own,
  count(*) FILTER (WHERE kind = 'untouched_order_title_size_own') AS untouched_order_title_size_own,
  count(*) FILTER (WHERE kind = 'untouched_order_raw_colour_own') AS untouched_order_raw_colour_own,
  count(*) FILTER (WHERE kind = 'untouched_order_raw_size_own') AS untouched_order_raw_size_own,
  count(*) FILTER (WHERE kind = 'added_order') AS added_order,
  count(*) FILTER (WHERE kind = 'added_order_title_colour_own') AS added_order_title_colour_own,
  count(*) FILTER (WHERE kind = 'added_order_title_size_own') AS added_order_title_size_own,
  count(*) FILTER (WHERE kind = 'added_order_raw_colour_own') AS added_order_raw_colour_own,
  count(*) FILTER (WHERE kind = 'added_order_raw_size_own') AS added_order_raw_size_own,
  count(*) FILTER (WHERE kind = 'stock_moves_since_order_stock_baseline') AS stock_moves_since_order_stock_baseline,
  count(*) FILTER (WHERE kind = 'stock_moves_since_order_received') AS stock_moves_since_order_received,
  count(*) FILTER (WHERE kind = 'stock_moves_since_not_zero') AS stock_moves_since_not_zero,
  count(*) FILTER (WHERE kind = 'order_typed_open') AS order_typed_open
FROM (
  WITH seen AS MATERIALIZED (SELECT u."ConnectionId", CASE WHEN u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED') THEN 'after' WHEN u."CreatedAt" < (SELECT min(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED') THEN 'before' ELSE 'during' END AS part, u."Id" AS run, r."Outcome", r."VariantId", upper(btrim(r."ExternalCode")) AS code, r."Sku", r."Barcode", r."Size", r."Colour", r."MarketplaceValue" FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" JOIN catalog.marketplace_comparison_rows r ON r."TenantId" = u."TenantId" AND r."RunId" = u."Id" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' UNION ALL SELECT u."ConnectionId", CASE WHEN u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED') THEN 'after' WHEN u."CreatedAt" < (SELECT min(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED') THEN 'before' ELSE 'during' END AS part, u."Id", 'SAME', CAST(x.x[1] AS uuid), upper(btrim(x.x[2])), NULL, NULL, NULL, NULL, x.x[3] FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" JOIN catalog.marketplace_comparison_same_pages p ON p."TenantId" = u."TenantId" AND p."RunId" = u."Id" CROSS JOIN LATERAL regexp_matches(p."Entries", '"v":"([0-9a-f-]+)","r":-?[0-9]+,"c":(?:"([^"]*)"|null),"m":(?:"([^"]*)"|null)', 'g') AS x(x) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'),
  links AS MATERIALIZED (SELECT k.* FROM catalog.marketplace_variant_links k JOIN integration.platform_connections c ON c."TenantId" = k."TenantId" AND c."Id" = k."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'),
  lines AS MATERIALIZED (SELECT l."Id", l."TenantId", o."ConnectionId", o."OrderedAt", o."CreatedAt", l."VariantId", o."DerivedStatus" AS state, l."TitleSnapshot", l."SourceSnapshotJson" AS raw, l."Sku", l."Barcode", l."OrderedQuantity", l."CancelledQuantity", upper(btrim(coalesce(substring(l."SourceSnapshotJson" from '"hbSku" *: *"([^"]+)"'), substring(l."SourceSnapshotJson" from '"sku" *: *"([^"]+)"')))) AS code, (SELECT min(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED') AS typed_from FROM sales.order_lines l JOIN sales.orders o ON o."TenantId" = l."TenantId" AND o."Id" = l."OrderId" JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'),
  pairs AS MATERIALIZED (SELECT DISTINCT ON (k."Id") k."Id", k."TenantId", k."ConnectionId", upper(btrim(k."ExternalId")) AS code, v."Id" AS v, x."Id" AS x, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS vc, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS vs, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(x."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS xc, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(x."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS xs, v."Barcode" AS vb, x."Barcode" AS xb, v."ModelCode" AS model, v."UpdatedAt" AS vu, k."HealthChangedAt" AS at FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" JOIN seen s ON s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED') JOIN catalog.product_variants x ON x."TenantId" = k."TenantId" AND x."Id" = s."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND s."VariantId" <> k."VariantId" ORDER BY k."Id", x."Id")
  SELECT 'typed' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED'
  UNION ALL
  SELECT 'untouched' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL
  UNION ALL
  SELECT 'typed_code_hbcv' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND upper(btrim(k."ExternalId")) LIKE 'HBCV%'
  UNION ALL
  SELECT 'typed_code_hbv' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND upper(btrim(k."ExternalId")) LIKE 'HBV%'
  UNION ALL
  SELECT 'typed_code_hbc_other' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND upper(btrim(k."ExternalId")) LIKE 'HBC%' AND upper(btrim(k."ExternalId")) NOT LIKE 'HBCV%'
  UNION ALL
  SELECT 'untouched_code_hbcv' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND upper(btrim(k."ExternalId")) LIKE 'HBCV%'
  UNION ALL
  SELECT 'untouched_code_hbv' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND upper(btrim(k."ExternalId")) LIKE 'HBV%'
  UNION ALL
  SELECT 'typed_code_on_two_variants' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM catalog.marketplace_variant_links z WHERE z."TenantId" = k."TenantId" AND z."ConnectionId" = k."ConnectionId" AND z."Id" <> k."Id" AND upper(btrim(z."ExternalId")) = upper(btrim(k."ExternalId")))
  UNION ALL
  SELECT 'typed_has_seller_code' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND k."ExternalSku" IS NOT NULL
  UNION ALL
  SELECT 'typed_seen_since' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND k."LastSeenAt" > k."HealthChangedAt"
  UNION ALL
  SELECT 'typed_variant_archived' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND v."Status" = 'Archived'
  UNION ALL
  SELECT 'typed_panel_twin' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND y."ModelCode" = v."ModelCode" AND y."OptionSignature" = v."OptionSignature")
  UNION ALL
  SELECT 'runs_before' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" < (SELECT min(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'runs_before_with_rows' AS kind FROM (SELECT DISTINCT s.run FROM seen AS s WHERE s.part = 'before') AS once
  UNION ALL
  SELECT 'runs_during' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND NOT (u."CreatedAt" < (SELECT min(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')) AND NOT (u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED'))
  UNION ALL
  SELECT 'runs_during_with_rows' AS kind FROM (SELECT DISTINCT s.run FROM seen AS s WHERE s.part = 'during') AS once
  UNION ALL
  SELECT 'runs_after' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'runs_after_with_rows' AS kind FROM (SELECT DISTINCT s.run FROM seen AS s WHERE s.part = 'after') AS once
  UNION ALL
  SELECT 'runs_nightly_read' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."Purpose" = 'NIGHTLY_READ'
  UNION ALL
  SELECT 'runs_nightly_verify' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."Purpose" = 'NIGHTLY_VERIFY'
  UNION ALL
  SELECT 'runs_offer_prices' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."Purpose" = 'OFFER_PRICES'
  UNION ALL
  SELECT 'runs_manual' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."Purpose" IS NULL
  UNION ALL
  SELECT 'after_total_listingsread' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."ListingsRead" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_same' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."Same" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_different' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."Different" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_unmatched' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."Unmatched" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_missing' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."Missing" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_skipped' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."Skipped" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_unreadable' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."Unreadable" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_listshifts' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."ListShifts" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_passiveoffer' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."PassiveOffer" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'after_total_secondlisting' AS kind FROM catalog.marketplace_comparison_runs u JOIN integration.platform_connections c ON c."TenantId" = u."TenantId" AND c."Id" = u."ConnectionId" CROSS JOIN LATERAL generate_series(1, CAST(u."SecondListing" AS integer)) AS one(n) WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND u."CreatedAt" > (SELECT max(m."HealthChangedAt") FROM catalog.marketplace_variant_links m WHERE m."TenantId" = c."TenantId" AND m."ConnectionId" = c."Id" AND m."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'typed_before_listed_same_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED'))
  UNION ALL
  SELECT 'typed_before_listed_other_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" <> k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED'))
  UNION ALL
  SELECT 'typed_before_listed_unmatched' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED')
  UNION ALL
  SELECT 'typed_before_not_on_marketplace' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'MISSING')
  UNION ALL
  SELECT 'typed_before_code_never_read' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")))
  UNION ALL
  SELECT 'untouched_before_listed_same_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED'))
  UNION ALL
  SELECT 'untouched_before_listed_other_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" <> k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED'))
  UNION ALL
  SELECT 'untouched_before_listed_unmatched' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED')
  UNION ALL
  SELECT 'untouched_before_not_on_marketplace' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'MISSING')
  UNION ALL
  SELECT 'untouched_before_code_never_read' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND NOT EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")))
  UNION ALL
  SELECT 'typed_after_listed_same_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED'))
  UNION ALL
  SELECT 'typed_after_listed_other_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" <> k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED'))
  UNION ALL
  SELECT 'typed_after_listed_unmatched' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED')
  UNION ALL
  SELECT 'typed_after_not_on_marketplace' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'MISSING')
  UNION ALL
  SELECT 'typed_after_code_never_read' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")))
  UNION ALL
  SELECT 'typed_after_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'SAME')
  UNION ALL
  SELECT 'typed_after_different' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'DIFFERENT')
  UNION ALL
  SELECT 'typed_after_skipped' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'SKIPPED')
  UNION ALL
  SELECT 'typed_after_unreadable' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'UNREADABLE')
  UNION ALL
  SELECT 'typed_after_passive_offer' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'PASSIVE_OFFER')
  UNION ALL
  SELECT 'typed_after_second_listing' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'SECOND_LISTING')
  UNION ALL
  SELECT 'typed_after_not_approved' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'NOT_APPROVED')
  UNION ALL
  SELECT 'untouched_after_listed_same_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED'))
  UNION ALL
  SELECT 'untouched_after_listed_other_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" <> k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED'))
  UNION ALL
  SELECT 'untouched_after_listed_unmatched' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED')
  UNION ALL
  SELECT 'untouched_after_not_on_marketplace' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'MISSING')
  UNION ALL
  SELECT 'untouched_after_code_never_read' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND NOT EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")))
  UNION ALL
  SELECT 'untouched_after_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'SAME')
  UNION ALL
  SELECT 'untouched_after_different' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'DIFFERENT')
  UNION ALL
  SELECT 'untouched_after_skipped' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'SKIPPED')
  UNION ALL
  SELECT 'untouched_after_unreadable' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'UNREADABLE')
  UNION ALL
  SELECT 'untouched_after_passive_offer' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'PASSIVE_OFFER')
  UNION ALL
  SELECT 'untouched_after_second_listing' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'SECOND_LISTING')
  UNION ALL
  SELECT 'untouched_after_not_approved' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s."VariantId" = k."VariantId" AND s."Outcome" = 'NOT_APPROVED')
  UNION ALL
  SELECT 'typed_before_unmatched_seller_code_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND (upper(btrim(s."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(s."Sku")) = upper(btrim(v."Barcode"))))
  UNION ALL
  SELECT 'typed_before_unmatched_barcode_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND (upper(btrim(s."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(s."Barcode")) = upper(btrim(v."Sku"))))
  UNION ALL
  SELECT 'typed_before_unmatched_barcode_missing' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND s."Barcode" IS NULL)
  UNION ALL
  SELECT 'typed_before_unmatched_codes_name_another_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND (upper(btrim(s."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(s."Sku")) = upper(btrim(v."Barcode"))) IS NOT TRUE AND (upper(btrim(s."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(s."Barcode")) = upper(btrim(v."Sku"))) IS NOT TRUE AND EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND (upper(btrim(y."Sku")) IN (upper(btrim(s."Sku")), upper(btrim(s."Barcode"))) OR upper(btrim(y."Barcode")) IN (upper(btrim(s."Sku")), upper(btrim(s."Barcode"))))))
  UNION ALL
  SELECT 'typed_before_unmatched_codes_name_none' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND (upper(btrim(s."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(s."Sku")) = upper(btrim(v."Barcode"))) IS NOT TRUE AND (upper(btrim(s."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(s."Barcode")) = upper(btrim(v."Sku"))) IS NOT TRUE AND NOT EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND (upper(btrim(y."Sku")) IN (upper(btrim(s."Sku")), upper(btrim(s."Barcode"))) OR upper(btrim(y."Barcode")) IN (upper(btrim(s."Sku")), upper(btrim(s."Barcode"))))))
  UNION ALL
  SELECT 'typed_before_unmatched_size_known' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND s."Size" IS NOT NULL)
  UNION ALL
  SELECT 'typed_before_unmatched_size_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND position(upper(btrim(s."Size")) IN upper(v."OptionSignature")) > 0)
  UNION ALL
  SELECT 'typed_before_unmatched_colour_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND position(upper(btrim(s."Colour")) IN upper(v."OptionSignature")) > 0)
  UNION ALL
  SELECT 'typed_after_unmatched_seller_code_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND (upper(btrim(s."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(s."Sku")) = upper(btrim(v."Barcode"))))
  UNION ALL
  SELECT 'typed_after_unmatched_barcode_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND (upper(btrim(s."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(s."Barcode")) = upper(btrim(v."Sku"))))
  UNION ALL
  SELECT 'typed_after_unmatched_barcode_missing' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND s."Barcode" IS NULL)
  UNION ALL
  SELECT 'typed_after_unmatched_codes_name_another_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND (upper(btrim(s."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(s."Sku")) = upper(btrim(v."Barcode"))) IS NOT TRUE AND (upper(btrim(s."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(s."Barcode")) = upper(btrim(v."Sku"))) IS NOT TRUE AND EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND (upper(btrim(y."Sku")) IN (upper(btrim(s."Sku")), upper(btrim(s."Barcode"))) OR upper(btrim(y."Barcode")) IN (upper(btrim(s."Sku")), upper(btrim(s."Barcode"))))))
  UNION ALL
  SELECT 'typed_after_unmatched_codes_name_none' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND (upper(btrim(s."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(s."Sku")) = upper(btrim(v."Barcode"))) IS NOT TRUE AND (upper(btrim(s."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(s."Barcode")) = upper(btrim(v."Sku"))) IS NOT TRUE AND NOT EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND (upper(btrim(y."Sku")) IN (upper(btrim(s."Sku")), upper(btrim(s."Barcode"))) OR upper(btrim(y."Barcode")) IN (upper(btrim(s."Sku")), upper(btrim(s."Barcode"))))))
  UNION ALL
  SELECT 'typed_after_unmatched_size_known' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND s."Size" IS NOT NULL)
  UNION ALL
  SELECT 'typed_after_unmatched_size_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND position(upper(btrim(s."Size")) IN upper(v."OptionSignature")) > 0)
  UNION ALL
  SELECT 'typed_after_unmatched_colour_same' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'after' AND s.code = upper(btrim(k."ExternalId")) AND s."Outcome" = 'UNMATCHED' AND position(upper(btrim(s."Colour")) IN upper(v."OptionSignature")) > 0)
  UNION ALL
  SELECT 'typed_before_other_same_options' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" <> k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED') AND EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" = s."VariantId" AND y."OptionSignature" = v."OptionSignature"))
  UNION ALL
  SELECT 'typed_before_other_same_model' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" <> k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED') AND EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" = s."VariantId" AND y."ModelCode" = v."ModelCode"))
  UNION ALL
  SELECT 'typed_before_other_same_product' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s.code = upper(btrim(k."ExternalId")) AND s."VariantId" <> k."VariantId" AND s."Outcome" NOT IN ('MISSING', 'UNMATCHED') AND EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" = s."VariantId" AND y."ProductId" = v."ProductId"))
  UNION ALL
  SELECT 'typed_had_another_code' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('SECOND_LISTING') AND s.code <> upper(btrim(k."ExternalId")))
  UNION ALL
  SELECT 'typed_had_no_code_read' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s."VariantId" = k."VariantId" AND s.code IS NOT NULL)
  UNION ALL
  SELECT 'typed_old_code_now_on_another_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('SECOND_LISTING') AND s.code <> upper(btrim(k."ExternalId")) AND EXISTS (SELECT 1 FROM catalog.marketplace_variant_links z WHERE z."TenantId" = k."TenantId" AND z."ConnectionId" = k."ConnectionId" AND upper(btrim(z."ExternalId")) = s.code AND z."VariantId" <> k."VariantId"))
  UNION ALL
  SELECT 'typed_old_code_now_on_none' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('SECOND_LISTING') AND s.code <> upper(btrim(k."ExternalId")) AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links z WHERE z."TenantId" = k."TenantId" AND z."ConnectionId" = k."ConnectionId" AND upper(btrim(z."ExternalId")) = s.code AND z."VariantId" <> k."VariantId"))
  UNION ALL
  SELECT 'typed_old_code_still_listed_unmatched' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('SECOND_LISTING') AND s.code <> upper(btrim(k."ExternalId")) AND EXISTS (SELECT 1 FROM seen AS a WHERE a."ConnectionId" = k."ConnectionId" AND a.part = 'after' AND a.code = s.code AND a."Outcome" = 'UNMATCHED'))
  UNION ALL
  SELECT 'typed_old_code_hbcv' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('SECOND_LISTING') AND s.code <> upper(btrim(k."ExternalId")) AND s.code LIKE 'HBCV%')
  UNION ALL
  SELECT 'typed_old_code_hbv' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM seen AS s WHERE s."ConnectionId" = k."ConnectionId" AND s.part = 'before' AND s."VariantId" = k."VariantId" AND s."Outcome" NOT IN ('SECOND_LISTING') AND s.code <> upper(btrim(k."ExternalId")) AND s.code LIKE 'HBV%')
  UNION ALL
  SELECT 'after_listing_no_variant' AS kind FROM (SELECT DISTINCT s."ConnectionId", s.code FROM seen AS s WHERE s.part = 'after' AND s."Outcome" = 'UNMATCHED') AS once
  UNION ALL
  SELECT 'after_listing_no_variant_in_stock' AS kind FROM (SELECT DISTINCT s."ConnectionId", s.code FROM seen AS s WHERE s.part = 'after' AND s."Outcome" = 'UNMATCHED' AND s."MarketplaceValue" NOT IN ('0', '0.0000')) AS once
  UNION ALL
  SELECT 'before_listing_no_variant' AS kind FROM (SELECT DISTINCT s."ConnectionId", s.code FROM seen AS s WHERE s.part = 'before' AND s."Outcome" = 'UNMATCHED') AS once
  UNION ALL
  SELECT 'typed_note' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM ops.operational_issues i WHERE i."TenantId" = k."TenantId" AND upper(i."DedupeKey") = upper('product-mapping-unmatched:' || CAST(k."ConnectionId" AS text) || ':' || btrim(k."ExternalId")))
  UNION ALL
  SELECT 'typed_note_names_variant' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM ops.operational_issues i WHERE i."TenantId" = k."TenantId" AND upper(i."DedupeKey") = upper('product-mapping-unmatched:' || CAST(k."ConnectionId" AS text) || ':' || btrim(k."ExternalId")) AND (position(v."Sku" IN i."Summary") > 0 OR position(v."Barcode" IN i."Summary") > 0))
  UNION ALL
  SELECT 'typed_offer_active' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM inventory.channel_offers f WHERE f."TenantId" = k."TenantId" AND f."ConnectionId" = k."ConnectionId" AND f."VariantId" = k."VariantId" AND f."Status" = 'ACTIVE')
  UNION ALL
  SELECT 'typed_offer_not_active' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND EXISTS (SELECT 1 FROM inventory.channel_offers f WHERE f."TenantId" = k."TenantId" AND f."ConnectionId" = k."ConnectionId" AND f."VariantId" = k."VariantId" AND f."Status" <> 'ACTIVE')
  UNION ALL
  SELECT 'typed_offer_none' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM inventory.channel_offers f WHERE f."TenantId" = k."TenantId" AND f."ConnectionId" = k."ConnectionId" AND f."VariantId" = k."VariantId")
  UNION ALL
  SELECT 'untouched_offer_active' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM inventory.channel_offers f WHERE f."TenantId" = k."TenantId" AND f."ConnectionId" = k."ConnectionId" AND f."VariantId" = k."VariantId" AND f."Status" = 'ACTIVE')
  UNION ALL
  SELECT 'untouched_offer_not_active' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND EXISTS (SELECT 1 FROM inventory.channel_offers f WHERE f."TenantId" = k."TenantId" AND f."ConnectionId" = k."ConnectionId" AND f."VariantId" = k."VariantId" AND f."Status" <> 'ACTIVE')
  UNION ALL
  SELECT 'untouched_offer_none' AS kind FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND NOT EXISTS (SELECT 1 FROM inventory.channel_offers f WHERE f."TenantId" = k."TenantId" AND f."ConnectionId" = k."ConnectionId" AND f."VariantId" = k."VariantId")
  UNION ALL
  SELECT 'offer_without_link' AS kind FROM inventory.channel_offers f JOIN integration.platform_connections c ON c."TenantId" = f."TenantId" AND c."Id" = f."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA' AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links z WHERE z."TenantId" = f."TenantId" AND z."ConnectionId" = f."ConnectionId" AND z."VariantId" = f."VariantId")
  UNION ALL
  SELECT 'published_listing_records' AS kind FROM catalog.channel_listing_profiles g JOIN integration.platform_connections c ON c."TenantId" = g."TenantId" AND c."Id" = g."ConnectionId" WHERE c."TenantId" <> (SELECT b."TenantId" FROM iam.bootstrap_state b WHERE b."Key" = 'initial-owner') AND c."Status" <> 'DELETED' AND c."PlatformCode" = 'HEPSIBURADA'
  UNION ALL
  SELECT 'order_lines' AS kind FROM lines AS l
  UNION ALL
  SELECT 'order_lines_code_read' AS kind FROM lines AS l WHERE l.code IS NOT NULL
  UNION ALL
  SELECT 'order_lines_no_variant' AS kind FROM lines AS l WHERE l."VariantId" IS NULL
  UNION ALL
  SELECT 'order_typed' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED'
  UNION ALL
  SELECT 'order_typed_variant_same' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND l."VariantId" = k."VariantId"
  UNION ALL
  SELECT 'order_typed_variant_other' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND l."VariantId" <> k."VariantId"
  UNION ALL
  SELECT 'order_typed_seller_code_same' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND (upper(btrim(l."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(l."Sku")) = upper(btrim(v."Barcode")))
  UNION ALL
  SELECT 'order_typed_barcode_same' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND (upper(btrim(l."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(l."Barcode")) = upper(btrim(v."Sku")))
  UNION ALL
  SELECT 'order_typed_names_another_variant' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND (upper(btrim(l."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(l."Sku")) = upper(btrim(v."Barcode"))) IS NOT TRUE AND (upper(btrim(l."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(l."Barcode")) = upper(btrim(v."Sku"))) IS NOT TRUE AND EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND (upper(btrim(y."Sku")) IN (upper(btrim(l."Sku")), upper(btrim(l."Barcode"))) OR upper(btrim(y."Barcode")) IN (upper(btrim(l."Sku")), upper(btrim(l."Barcode")))))
  UNION ALL
  SELECT 'order_typed_names_none' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND (upper(btrim(l."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(l."Sku")) = upper(btrim(v."Barcode"))) IS NOT TRUE AND (upper(btrim(l."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(l."Barcode")) = upper(btrim(v."Sku"))) IS NOT TRUE AND NOT EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND (upper(btrim(y."Sku")) IN (upper(btrim(l."Sku")), upper(btrim(l."Barcode"))) OR upper(btrim(y."Barcode")) IN (upper(btrim(l."Sku")), upper(btrim(l."Barcode")))))
  UNION ALL
  SELECT 'order_typed_codes' AS kind FROM (SELECT DISTINCT k."Id" FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED') AS once
  UNION ALL
  SELECT 'order_untouched' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL
  UNION ALL
  SELECT 'order_untouched_variant_same' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND l."VariantId" = k."VariantId"
  UNION ALL
  SELECT 'order_untouched_variant_other' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND l."VariantId" <> k."VariantId"
  UNION ALL
  SELECT 'order_untouched_seller_code_same' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND (upper(btrim(l."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(l."Sku")) = upper(btrim(v."Barcode")))
  UNION ALL
  SELECT 'order_untouched_barcode_same' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND (upper(btrim(l."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(l."Barcode")) = upper(btrim(v."Sku")))
  UNION ALL
  SELECT 'order_untouched_names_another_variant' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND (upper(btrim(l."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(l."Sku")) = upper(btrim(v."Barcode"))) IS NOT TRUE AND (upper(btrim(l."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(l."Barcode")) = upper(btrim(v."Sku"))) IS NOT TRUE AND EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND (upper(btrim(y."Sku")) IN (upper(btrim(l."Sku")), upper(btrim(l."Barcode"))) OR upper(btrim(y."Barcode")) IN (upper(btrim(l."Sku")), upper(btrim(l."Barcode")))))
  UNION ALL
  SELECT 'order_untouched_names_none' AS kind FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL AND (upper(btrim(l."Sku")) = upper(btrim(v."Sku")) OR upper(btrim(l."Sku")) = upper(btrim(v."Barcode"))) IS NOT TRUE AND (upper(btrim(l."Barcode")) = upper(btrim(v."Barcode")) OR upper(btrim(l."Barcode")) = upper(btrim(v."Sku"))) IS NOT TRUE AND NOT EXISTS (SELECT 1 FROM catalog.product_variants y WHERE y."TenantId" = v."TenantId" AND y."Id" <> v."Id" AND (upper(btrim(y."Sku")) IN (upper(btrim(l."Sku")), upper(btrim(l."Barcode"))) OR upper(btrim(y."Barcode")) IN (upper(btrim(l."Sku")), upper(btrim(l."Barcode")))))
  UNION ALL
  SELECT 'order_untouched_codes' AS kind FROM (SELECT DISTINCT k."Id" FROM lines AS l JOIN links k ON k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL) AS once
  UNION ALL
  SELECT 'order_code_no_link' AS kind FROM lines AS l WHERE l.code IS NOT NULL AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links k WHERE k."TenantId" = l."TenantId" AND k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code)
  UNION ALL
  SELECT 'order_lines_since' AS kind FROM lines AS l WHERE l."CreatedAt" > l.typed_from
  UNION ALL
  SELECT 'order_lines_since_no_variant' AS kind FROM lines AS l WHERE l."CreatedAt" > l.typed_from AND l."VariantId" IS NULL
  UNION ALL
  SELECT 'stock_moves_since' AS kind FROM inventory.stock_ledger_entries e JOIN lines AS l ON l."TenantId" = e."TenantId" AND e."SourceId" = CAST(l."Id" AS text) WHERE e."SourceType" = 'ORDER_LINE' AND e."RecordedAt" > l.typed_from
  UNION ALL
  SELECT 'stock_moves_since_older_order' AS kind FROM inventory.stock_ledger_entries e JOIN lines AS l ON l."TenantId" = e."TenantId" AND e."SourceId" = CAST(l."Id" AS text) WHERE e."SourceType" = 'ORDER_LINE' AND e."RecordedAt" > l.typed_from AND l."CreatedAt" < l.typed_from
  UNION ALL
  SELECT 'stock_moves_since_out' AS kind FROM inventory.stock_ledger_entries e JOIN lines AS l ON l."TenantId" = e."TenantId" AND e."SourceId" = CAST(l."Id" AS text) WHERE e."SourceType" = 'ORDER_LINE' AND e."RecordedAt" > l.typed_from AND e."QuantityDelta" < 0
  UNION ALL
  SELECT 'stock_moves_since_other_variant' AS kind FROM inventory.stock_ledger_entries e JOIN lines AS l ON l."TenantId" = e."TenantId" AND e."SourceId" = CAST(l."Id" AS text) JOIN inventory.inventory_items t ON t."TenantId" = e."TenantId" AND t."Id" = e."InventoryItemId" WHERE e."SourceType" = 'ORDER_LINE' AND e."RecordedAt" > l.typed_from AND t."VariantId" IS DISTINCT FROM l."VariantId"
  UNION ALL
  SELECT 'pair' AS kind FROM pairs q
  UNION ALL
  SELECT 'pair_same_colour_other_size' AS kind FROM pairs q WHERE q.vc IS NOT DISTINCT FROM q.xc AND q.vs IS DISTINCT FROM q.xs
  UNION ALL
  SELECT 'pair_same_size_other_colour' AS kind FROM pairs q WHERE q.vc IS DISTINCT FROM q.xc AND q.vs IS NOT DISTINCT FROM q.xs
  UNION ALL
  SELECT 'pair_both_other' AS kind FROM pairs q WHERE q.vc IS DISTINCT FROM q.xc AND q.vs IS DISTINCT FROM q.xs
  UNION ALL
  SELECT 'pair_no_options' AS kind FROM pairs q WHERE q.vc IS NULL AND q.vs IS NULL
  UNION ALL
  SELECT 'pair_two_way' AS kind FROM pairs q JOIN pairs r ON r.v = q.x AND r.x = q.v AND r."ConnectionId" = q."ConnectionId"
  UNION ALL
  SELECT 'pair_other_side_typed_too' AS kind FROM pairs q WHERE EXISTS (SELECT 1 FROM links z WHERE z."VariantId" = q.x AND z."ConnectionId" = q."ConnectionId" AND z."HealthStatus" = 'UNVERIFIED')
  UNION ALL
  SELECT 'pair_models' AS kind FROM (SELECT DISTINCT q.model FROM pairs q) AS once
  UNION ALL
  SELECT 'pair_variant_changed_that_evening' AS kind FROM pairs q WHERE q.vu > q.at - interval '2 hours'
  UNION ALL
  SELECT 'typed_code_order_is_list_order' AS kind FROM (SELECT row_number() OVER (PARTITION BY v."ModelCode" ORDER BY v."SortOrder", v."Id") AS a, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY upper(v."Sku")) AS b, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1), (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1)) AS d, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY upper(btrim(k."ExternalId"))) AS n FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED') AS z WHERE z.a = z.n
  UNION ALL
  SELECT 'typed_code_order_is_stock_code_order' AS kind FROM (SELECT row_number() OVER (PARTITION BY v."ModelCode" ORDER BY v."SortOrder", v."Id") AS a, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY upper(v."Sku")) AS b, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1), (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1)) AS d, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY upper(btrim(k."ExternalId"))) AS n FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED') AS z WHERE z.b = z.n
  UNION ALL
  SELECT 'typed_code_order_is_size_order' AS kind FROM (SELECT row_number() OVER (PARTITION BY v."ModelCode" ORDER BY v."SortOrder", v."Id") AS a, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY upper(v."Sku")) AS b, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1), (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1)) AS d, row_number() OVER (PARTITION BY v."ModelCode" ORDER BY upper(btrim(k."ExternalId"))) AS n FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED') AS z WHERE z.d = z.n
  UNION ALL
  SELECT 'typed_models' AS kind FROM (SELECT DISTINCT v."ModelCode" FROM links k JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED') AS once
  UNION ALL
  SELECT 'pair_order' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w
  UNION ALL
  SELECT 'pair_order_attributes' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.raw LIKE '%"PROPERTIES"%' OR w.raw LIKE '%ATTRIBUTE%'
  UNION ALL
  SELECT 'pair_order_barcode_of_read_variant' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE upper(btrim(w."Barcode")) = upper(btrim(w.xb))
  UNION ALL
  SELECT 'pair_order_barcode_of_typed_variant' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE upper(btrim(w."Barcode")) = upper(btrim(w.vb))
  UNION ALL
  SELECT 'pair_order_title_colour_read' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vc <> w.xc AND position(w.xc IN w.title) > 0 AND NOT position(w.vc IN w.title) > 0
  UNION ALL
  SELECT 'pair_order_title_colour_typed' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vc <> w.xc AND position(w.vc IN w.title) > 0 AND NOT position(w.xc IN w.title) > 0
  UNION ALL
  SELECT 'pair_order_title_colour_silent' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vc <> w.xc AND NOT position(w.vc IN w.title) > 0 AND NOT position(w.xc IN w.title) > 0
  UNION ALL
  SELECT 'pair_order_title_size_read' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vs <> w.xs AND (' ' || translate(w.title, '",:-/()', '        ') || ' ') LIKE ('% ' || w.xs || ' %') AND NOT (' ' || translate(w.title, '",:-/()', '        ') || ' ') LIKE ('% ' || w.vs || ' %')
  UNION ALL
  SELECT 'pair_order_title_size_typed' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vs <> w.xs AND (' ' || translate(w.title, '",:-/()', '        ') || ' ') LIKE ('% ' || w.vs || ' %') AND NOT (' ' || translate(w.title, '",:-/()', '        ') || ' ') LIKE ('% ' || w.xs || ' %')
  UNION ALL
  SELECT 'pair_order_title_size_silent' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vs <> w.xs AND NOT (' ' || translate(w.title, '",:-/()', '        ') || ' ') LIKE ('% ' || w.vs || ' %') AND NOT (' ' || translate(w.title, '",:-/()', '        ') || ' ') LIKE ('% ' || w.xs || ' %')
  UNION ALL
  SELECT 'pair_order_record_colour_read' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vc <> w.xc AND position(w.xc IN w.raw) > 0 AND NOT position(w.vc IN w.raw) > 0
  UNION ALL
  SELECT 'pair_order_record_colour_typed' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vc <> w.xc AND position(w.vc IN w.raw) > 0 AND NOT position(w.xc IN w.raw) > 0
  UNION ALL
  SELECT 'pair_order_record_colour_silent' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vc <> w.xc AND NOT position(w.vc IN w.raw) > 0 AND NOT position(w.xc IN w.raw) > 0
  UNION ALL
  SELECT 'pair_order_record_size_read' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vs <> w.xs AND (' ' || translate(w.raw, '",:-/()', '        ') || ' ') LIKE ('% ' || w.xs || ' %') AND NOT (' ' || translate(w.raw, '",:-/()', '        ') || ' ') LIKE ('% ' || w.vs || ' %')
  UNION ALL
  SELECT 'pair_order_record_size_typed' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vs <> w.xs AND (' ' || translate(w.raw, '",:-/()', '        ') || ' ') LIKE ('% ' || w.vs || ' %') AND NOT (' ' || translate(w.raw, '",:-/()', '        ') || ' ') LIKE ('% ' || w.xs || ' %')
  UNION ALL
  SELECT 'pair_order_record_size_silent' AS kind FROM (SELECT q.*, l."Barcode", upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, l."VariantId" FROM lines l JOIN pairs q ON q."ConnectionId" = l."ConnectionId" AND q.code = l.code) AS w WHERE w.vs <> w.xs AND NOT (' ' || translate(w.raw, '",:-/()', '        ') || ' ') LIKE ('% ' || w.vs || ' %') AND NOT (' ' || translate(w.raw, '",:-/()', '        ') || ' ') LIKE ('% ' || w.xs || ' %')
  UNION ALL
  SELECT 'untouched_order' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL) AS w WHERE true
  UNION ALL
  SELECT 'untouched_order_title_colour_own' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL) AS w WHERE position(w.c IN w.title) > 0
  UNION ALL
  SELECT 'untouched_order_title_size_own' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL) AS w WHERE (' ' || translate(w.title, '",:-/()', '        ') || ' ') LIKE ('% ' || w.s || ' %')
  UNION ALL
  SELECT 'untouched_order_raw_colour_own' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL) AS w WHERE position(w.c IN w.raw) > 0
  UNION ALL
  SELECT 'untouched_order_raw_size_own' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" IS NULL) AS w WHERE (' ' || translate(w.raw, '",:-/()', '        ') || ' ') LIKE ('% ' || w.s || ' %')
  UNION ALL
  SELECT 'added_order' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM pairs q WHERE q."Id" = k."Id")) AS w WHERE true
  UNION ALL
  SELECT 'added_order_title_colour_own' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM pairs q WHERE q."Id" = k."Id")) AS w WHERE position(w.c IN w.title) > 0
  UNION ALL
  SELECT 'added_order_title_size_own' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM pairs q WHERE q."Id" = k."Id")) AS w WHERE (' ' || translate(w.title, '",:-/()', '        ') || ' ') LIKE ('% ' || w.s || ' %')
  UNION ALL
  SELECT 'added_order_raw_colour_own' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM pairs q WHERE q."Id" = k."Id")) AS w WHERE position(w.c IN w.raw) > 0
  UNION ALL
  SELECT 'added_order_raw_size_own' AS kind FROM (SELECT upper(l."TitleSnapshot") AS title, upper(l.raw) AS raw, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) LIKE '%RENK%' OR upper(split_part(p, ': ', 1)) LIKE '%COLO%' LIMIT 1) AS c, (SELECT upper(btrim(split_part(p, ': ', 2))) FROM unnest(string_to_array(v."OptionSignature", ' | ')) AS p WHERE upper(split_part(p, ': ', 1)) NOT LIKE '%RENK%' AND upper(split_part(p, ': ', 1)) NOT LIKE '%COLO%' LIMIT 1) AS s FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code JOIN catalog.product_variants v ON v."TenantId" = k."TenantId" AND v."Id" = k."VariantId" WHERE k."HealthStatus" = 'UNVERIFIED' AND NOT EXISTS (SELECT 1 FROM pairs q WHERE q."Id" = k."Id")) AS w WHERE (' ' || translate(w.raw, '",:-/()', '        ') || ' ') LIKE ('% ' || w.s || ' %')
  UNION ALL
  SELECT 'stock_moves_since_order_stock_baseline' AS kind FROM inventory.stock_ledger_entries e JOIN lines AS l ON l."TenantId" = e."TenantId" AND e."SourceId" = CAST(l."Id" AS text) WHERE e."SourceType" = 'ORDER_LINE' AND e."RecordedAt" > l.typed_from AND e."MovementType" = 'ORDER_STOCK_BASELINE'
  UNION ALL
  SELECT 'stock_moves_since_order_received' AS kind FROM inventory.stock_ledger_entries e JOIN lines AS l ON l."TenantId" = e."TenantId" AND e."SourceId" = CAST(l."Id" AS text) WHERE e."SourceType" = 'ORDER_LINE' AND e."RecordedAt" > l.typed_from AND e."MovementType" = 'ORDER_RECEIVED'
  UNION ALL
  SELECT 'stock_moves_since_not_zero' AS kind FROM inventory.stock_ledger_entries e JOIN lines AS l ON l."TenantId" = e."TenantId" AND e."SourceId" = CAST(l."Id" AS text) WHERE e."SourceType" = 'ORDER_LINE' AND e."RecordedAt" > l.typed_from AND e."QuantityDelta" <> 0
  UNION ALL
  SELECT 'order_typed_open' AS kind FROM lines l JOIN links k ON k."ConnectionId" = l."ConnectionId" AND upper(btrim(k."ExternalId")) = l.code WHERE k."HealthStatus" = 'UNVERIFIED' AND l.state NOT IN ('DELIVERED', 'CANCELLED', 'RETURNED', 'SHIPPED', 'RETURN_IN_TRANSIT', 'UNDELIVERED')
) AS counted;
