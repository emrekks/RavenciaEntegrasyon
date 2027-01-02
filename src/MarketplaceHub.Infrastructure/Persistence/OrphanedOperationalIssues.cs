using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// Y5/O7 (scan 23 Nov 2026): the owner deleted every product on 17 Nov and imported again under new ids; the issues keyed by
// the old variant ids were never named again, so about 1,350 of them stayed open beside the real work (1,041 Web Color,
// 309 PttAVM variants) until the 30-day stale pass.
//
// The rule (review 23 Nov 2026, after a first version closed real warnings): an issue is resolved here in two cases only.
// SubjectGone: the thing its key names (a panel variant, a connection) is no longer in the database. ConditionCleared: the
// guard the writer itself checks before it raises the warning no longer holds (the model product it named has its product
// link; the listing check's observe-only runs are over). Nothing is inferred from age, from a missing field, or from a
// guess that it is "probably fixed". Every rule names one issue code (the one ByKey rule excepted: a price or stock refusal's code is the
// marketplace's own sentence, so its key names it); a code without a rule here is never touched,
// whatever its key looks like, and a new code stays out until a rule and its test are written. Warnings whose condition
// only the marketplace's data can judge (a code clash over a listing's whole code set, a listing linked to the wrong panel
// variant, a failed import, a colour PttAVM does not list for a variant that still exists) are left to their producers,
// which resolve them on the next import of that listing.
//
// History is kept: the issue is resolved with the reason and the actor added to its summary, never deleted (the retention
// removes resolved issues a month later, as before). A later occurrence under the same key reopens it: IssueRecorder sets
// it Open with the writer's own summary again.
public static class OrphanedOperationalIssues
{
    public const string ResolvedStatus = nameof(IssueStatus.Resolved);

    // The two reasons a rule may give.
    public const string SubjectGone = "SUBJECT_GONE";
    public const string ConditionCleared = "CONDITION_CLEARED";

    public static string ReasonLabel(string reason) => reason == SubjectGone ? "konu artık yok" : "koşul artık geçerli değil";

    // The actors that run the pass: the worker's daily step, and the owner's deletes (a product, a connection, a reset).
    public const string MaintenanceActor = "sistem, günlük bakım";
    public const string DeleteActor = "sistem, silme sonrası";
    // A product import that closes a Web Color warning of a live variant writes the same words (WebColorIssues).
    internal const string ImportActor = "sistem, ürün çekme";

    // A uuid in the D or N form (the writers use both), else NULL: the CASE keeps a key that does not hold one from the cast.
    private static string Uuid(string text) =>
        $$"""(CASE WHEN {{text}} ~ '^[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$' THEN CAST({{text}} AS uuid) END)""";

    private static string Part(int index) => $"""split_part(i."DedupeKey", ':', {index})""";

    // What follows "<prefix><connection>:" in a key: the marketplace id the writer put there (it may hold ':' itself).
    private static string AfterConnection(string prefix) => $"""substring(i."DedupeKey" from {prefix.Length + 2} + length({Part(2)}))""";

    private static readonly string Connection = Uuid(Part(2));
    private static readonly string VariantAtThree = Uuid(Part(3));
    // A key whose third part is a variant id in the N form and nothing after it ({prefix}{connection}:{variant:N}).
    private const string Hex32AtThreeAlone = """split_part(i."DedupeKey", ':', 3) ~ '^[0-9a-f]{32}$' AND split_part(i."DedupeKey", ':', 4) = ''""";
    internal const string Unmatched = "product-mapping-unmatched:";
    private const string PttAvmProductLink = "pttavm-product-link:";
    private static readonly string UnmatchedListing = AfterConnection(Unmatched);
    private static readonly string VariantGone = $"""
        {VariantAtThree} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM catalog.product_variants v WHERE v."TenantId" = i."TenantId" AND v."Id" = {VariantAtThree})
        """;
    private static readonly string ConnectionGone = $"""
        {Connection} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" = i."TenantId" AND c."Id" = {Connection} AND c."Status" <> 'DELETED')
        """;

    // package-transition:{package}:{raw}: the package id, and the raw status after it (it may hold ':' itself).
    private static readonly string TransitionPackage = Uuid(Part(2));
    private static readonly string TransitionRaw = AfterConnection(PackageIngestionSafety.TransitionIssueKeyPrefix);
    private static readonly string PackageGone = $"""
        {KeyStarts(PackageIngestionSafety.TransitionIssueKeyPrefix)} AND {TransitionPackage} IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM sales.shipment_packages p WHERE p."TenantId" = i."TenantId" AND p."Id" = {TransitionPackage})
        """;

    // stock-order-consumption:{line:N}: the order line (the key's second part, nothing after it).
    private static readonly string ShortfallLine = $"""(CASE WHEN {Part(3)} = '' THEN {Uuid(Part(2))} END)""";

    // The links a price or stock refusal's key names: by the barcode or the id the send used, or by the variant's own barcode where the link
    // keeps none. starts_with, not LIKE: a code may hold "_" or "%".
    private static readonly string RefusedCodeLink = $"""
        l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection} AND (
          starts_with(i."DedupeKey", 'price-inventory:' || {Part(2)} || ':' || l."ExternalBarcode" || ':')
          OR starts_with(i."DedupeKey", 'price-inventory:' || {Part(2)} || ':' || l."ExternalId" || ':')
          OR starts_with(i."DedupeKey", 'price-inventory:' || {Part(2)} || ':' || l."ExternalSku" || ':')
          OR l."ExternalBarcode" IS NULL AND EXISTS (SELECT 1 FROM catalog.product_variants v WHERE v."TenantId" = l."TenantId" AND v."Id" = l."VariantId"
            AND starts_with(i."DedupeKey", 'price-inventory:' || {Part(2)} || ':' || v."Barcode" || ':')))
        """;
    private const string SilentLinks = $"'{MarketplaceVariantLinkHealth.Unlinked}', '{MarketplaceVariantLinkHealth.NotFound}'";

    private static string KeyStarts(params string[] prefixes) => "(" + string.Join(" OR ", prefixes.Select(prefix => $"""i."DedupeKey" LIKE '{prefix}%'""")) + ")";

    public const string MappingUnmatchedCode = "PRODUCT_MAPPING_UNMATCHED";
    public const string ImportFailedCode = "PRODUCT_IMPORT_FAILED";
    public const string BarcodeConflictCode = "PRODUCT_BARCODE_CONFLICT";
    public const string ListingObserveCode = "LISTING_VERIFY_OBSERVE";
    public const string OfferVatUnknownCode = "OFFER_VAT_UNKNOWN";
    public const string PttAvmCodeNotModelCode = "PTTAVM_PRODUCT_CODE_NOT_MODEL";
    public const string PttAvmProfileModelAmbiguousCode = "PTTAVM_LISTING_PROFILE_MODEL_AMBIGUOUS";

    // The name the pass counts the price and stock refusals under: their own code is the marketplace's sentence, another one per record.
    public const string PriceStockRefusedCode = "PRICE_INVENTORY_LINE_REFUSED";

    // ByKey: the rule's records are told by their key and not by a code (Code is then only the name they are counted under).
    public sealed record Rule(string Name, string Code, string Reason, string Detail, string Where, bool ByKey = false)
    {
        // The whole match of the rule, the same text in the pass and in the prediction query: its one code, its condition.
        public string Match => ByKey ? $"({Where})" : $"""i."Code" = '{Code}' AND ({Where})""";

        // One bounded batch: the oldest open issues the rule matches (@tenant: one tenant, NULL: every tenant), resolved
        // with the reason and actor added to the summary; how many it resolved comes back. Built from constants only. EF
        // formats raw SQL as a composite format string, so the regex quantifiers' braces are doubled.
        public string UpdateSql => $"""
            WITH doomed AS (
                SELECT i."Id" FROM ops.operational_issues i
                WHERE i."Status" <> '{ResolvedStatus}' AND i."TenantId" IS NOT NULL
                  AND (CAST(@tenant AS uuid) IS NULL OR i."TenantId" = @tenant)
                  AND {Match.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal)}
                ORDER BY i."Id"
                LIMIT @batch
                FOR UPDATE SKIP LOCKED)
            UPDATE ops.operational_issues i SET "Status" = '{ResolvedStatus}', "ResolvedAt" = @now, "Summary" = i."Summary" || @suffix
            FROM doomed WHERE i."Id" = doomed."Id"
            RETURNING i."Code" AS "Value"
            """;

        // What the resolved issue's summary gains: " · Otomatik kapatıldı (sistem, günlük bakım): konu artık yok — …".
        public string Suffix(string actor) => SuffixOf(Reason, Detail, actor);
    }

    internal static string SuffixOf(string reason, string detail, string actor) => $" · Otomatik kapatıldı ({actor}): {ReasonLabel(reason)} — {detail}";

    private static Rule VariantGoneRule(string name, string code, string keyCondition) =>
        new(name, code, SubjectGone, "kaydın panel varyantı silinmiş.", $"{keyCondition} AND {VariantGone}");

    private static Rule ConnectionGoneRule(string code, params string[] prefixes) =>
        new($"connection-gone:{code}", code, SubjectGone, "kaydın pazaryeri bağlantısı silinmiş.", $"{KeyStarts(prefixes)} AND {ConnectionGone}");

    // The codes a record under PriceInventoryOfferIssues.Key carries: the send's refusals, and the surplus the panel sends no
    // stock to, which has no offer by nature and so is not in the offer-gone rule.
    private static IEnumerable<string> OfferRecordCodes => [.. PriceStockOfferIssueCodes.All, PriceStockOfferIssueCodes.MarketplaceStockUnsent];

    // In order: a rule resolves what it matches before the next one runs, and the prediction query attributes each issue to
    // the first rule that matches it, the same way.
    public static readonly IReadOnlyList<Rule> Rules =
    [
        // product-web-color-mapping / product-web-color-value / product-attribute-value:{product}:{variant}:… (CatalogAttributeService):
        // the panel variant the colour or attribute value was to be set on.
        VariantGoneRule("variant-gone", WebColorIssues.MappingRequiredCode, KeyStarts("product-web-color-mapping:")),
        VariantGoneRule("variant-gone", WebColorIssues.ValueUnmappedCode, KeyStarts("product-web-color-value:")),
        VariantGoneRule("variant-gone", "PRODUCT_ATTRIBUTE_VALUE_UNMAPPED", KeyStarts("product-attribute-value:")),
        // stock-projection-offer-invalid:{connection:N}:{variant:N} (PriceInventoryOfferIssues.Key): the variant whose offer
        // the automatic send left out.
        .. OfferRecordCodes.Select(code => VariantGoneRule("variant-gone", code, $"{KeyStarts(PriceInventoryOfferIssues.KeyPrefix)} AND {Hex32AtThreeAlone}")),
        // product-sync-model-code-conflict:{connection}:{variant:N} (CatalogImportService): the variant whose model code change clashed.
        VariantGoneRule("variant-gone", ModelCodeUniquenessPolicy.ChangeConflictCode, $"{KeyStarts("product-sync-model-code-conflict:")} AND {Hex32AtThreeAlone}"),
        // PttAVM keys its variant warnings by the panel variant (PttAvmProductMapping: no code, colour/size not listed, code taken):
        // product-mapping-unmatched:{connection}:{variant:N} on a PttAVM connection, summary written by that mapping.
        VariantGoneRule("variant-gone", MappingUnmatchedCode, $"""
            {KeyStarts(Unmatched)} AND {Hex32AtThreeAlone} AND i."Summary" LIKE 'PttAVM%'
            AND EXISTS (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" = i."TenantId" AND c."Id" = {Connection} AND c."PlatformCode" = 'PTTAVM')
            """),
        // product-mapping-unmatched:{connection}:main:… / group:… — the N11 / Pazarama model product whose variants fell on
        // several panel cards. MapExistingCatalogProduct raises it only while the listing has no product link (a variant id
        // never starts with main: or group:); the link exists now, so its own guard says it cannot hold.
        new("model-product-linked", MappingUnmatchedCode, ConditionCleared, "pazaryeri ürününün panel ürün bağlantısı artık var.", $"""
            {KeyStarts(Unmatched)} AND {Connection} IS NOT NULL AND ({UnmatchedListing} LIKE 'main:_%' OR {UnmatchedListing} LIKE 'group:_%')
            AND EXISTS (SELECT 1 FROM catalog.marketplace_product_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection} AND l."ExternalId" = {UnmatchedListing})
            """),
        // The other listing warnings of the mapping and the imports, by the text each writer gives (25 Dec 2026: they no longer close by
        // age). "Pazar yeri varyantı eşleşmedi": the listing's variant has a link that is not cut now. "Hepsiburada ürünü panelde
        // eşleşmedi" / "Pazar yeri ürününün varyantları … ayrı ürüne": the listing has its product link. A variant "linked to another
        // panel variant" keeps its own text and stays open: its link is what it warns of.
        new("variant-linked", MappingUnmatchedCode, ConditionCleared, "pazaryeri varyantının panel bağlantısı artık var.", $"""
            {KeyStarts(Unmatched)} AND {Connection} IS NOT NULL AND (i."Summary" LIKE 'Pazar yeri varyantı eşleşmedi:%' OR i."Summary" LIKE 'Hepsiburada ürünü panelde eşleşmedi:%')
            AND EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection} AND l."ExternalId" = {UnmatchedListing}
              AND l."HealthStatus" IS DISTINCT FROM '{MarketplaceVariantLinkHealth.Unlinked}')
            """),
        new("listing-linked", MappingUnmatchedCode, ConditionCleared, "pazaryeri ürününün panel ürün bağlantısı artık var.", $"""
            {KeyStarts(Unmatched)} AND {Connection} IS NOT NULL AND (i."Summary" LIKE 'Hepsiburada ürünü panelde eşleşmedi:%' OR i."Summary" LIKE 'Pazar yeri ürününün varyantları panelde %')
            AND EXISTS (SELECT 1 FROM catalog.marketplace_product_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection} AND l."ExternalId" = {UnmatchedListing})
            """),
        // The same "… ayrı ürüne düştü" of a listing that holds one panel model (catalog.marketplace_model_links, written when every card of
        // its variants is that model's): a listing with the model's colours is the normal shape, its variants are linked one by one, and no
        // product link is made. Nothing writes it for such a listing since 31 Dec 2026; the rows from before closed only at the next Ürün Eşleme.
        new("listing-of-one-model", MappingUnmatchedCode, ConditionCleared, "ilandaki renkler panelde tek modelin kartları; varyantları tek tek bağlanıyor.", $"""
            {KeyStarts(Unmatched)} AND {Connection} IS NOT NULL AND i."Summary" LIKE 'Pazar yeri ürününün varyantları panelde %'
            AND EXISTS (SELECT 1 FROM catalog.marketplace_model_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection} AND l."ExternalId" = {UnmatchedListing})
            """),
        // product-mapping-unmatched:{connection}:ptt:{product} and pttavm-product-link:{connection}:{product} (PttAvmProductMapping):
        // the PttAVM product has its product link now.
        new("pttavm-linked", MappingUnmatchedCode, ConditionCleared, "PttAVM ürününün panel ürün bağlantısı artık var.", $"""
            {KeyStarts(Unmatched, PttAvmProductLink)} AND {Connection} IS NOT NULL
            AND EXISTS (SELECT 1 FROM catalog.marketplace_product_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection}
              AND i."DedupeKey" IN ('{Unmatched}' || {Part(2)} || ':ptt:' || l."ExternalId", '{PttAvmProductLink}' || {Part(2)} || ':' || l."ExternalId"))
            """),
        // product-web-color-…:{product}:{variant}:…: the owner chose the card's Web Color himself, which every send takes first.
        .. WebColorIssues.Codes.Select(code => new Rule("web-color-chosen", code, ConditionCleared, "ürün kartında Web Color seçildi.", $"""
            {KeyStarts(WebColorIssues.MappingPrefix, WebColorIssues.ValuePrefix)}
            AND EXISTS (SELECT 1 FROM catalog.products p WHERE p."TenantId" = i."TenantId" AND p."Id" = {Uuid(Part(2))} AND p."TrendyolWebColorValueId" IS NOT NULL)
            """)),
        // product-web-color-value:{product}:{variant}:{colour}: the panel has a colour value of that name now.
        new("panel-colour-known", WebColorIssues.ValueUnmappedCode, ConditionCleared, "bu renk artık panelde var.", $"""
            {KeyStarts(WebColorIssues.ValuePrefix)} AND {Part(4)} <> ''
            AND EXISTS (SELECT 1 FROM catalog.attribute_values v JOIN catalog.attribute_definitions d ON d."TenantId" = v."TenantId" AND d."Id" = v."AttributeId"
              WHERE v."TenantId" = i."TenantId" AND v."IsActive" AND v."NormalizedValue" = {Part(4)} AND upper(d."Name") IN ('RENK', 'COLOR', 'COLOUR'))
            """),
        // listing-verify-observe:{connection}: ListingVerificationPolicy.ObservesOnly(platform, completedRuns) is false for
        // every run after the observe-only ones, and at least one such run has completed (completedRuns above the limit).
        new("observe-period-over", ListingObserveCode, ConditionCleared, "gözlem dönemi bitti; tarama durumları artık kendisi işaretliyor.", $$"""
            {{KeyStarts("listing-verify-observe:")}} AND {{Connection}} IS NOT NULL AND {{Part(3)}} = ''
            AND EXISTS (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" = i."TenantId" AND c."Id" = {{Connection}} AND c."PlatformCode" IN ('N11', 'PAZARAMA', 'PTTAVM'))
            AND EXISTS (SELECT 1 FROM integration.sync_cursors s WHERE s."TenantId" = i."TenantId" AND s."ConnectionId" = {{Connection}}
              AND s."ResourceType" = '{{ListingVerificationPolicy.StateCursorResource}}'
              AND COALESCE(CAST(substring(s."OpaqueCursor" from '"completedRuns":([0-9]{1,9})') AS int), 0) > {{ListingVerificationPolicy.ObserveOnlyRuns}})
            """),
        // offer-vat-unknown:{connection:N} (CatalogImportService): offers opened without a VAT rate because neither the marketplace
        // nor the model gave one. The sends read the model's (OfferModelVat), so it is over once no such offer's model lacks a rate.
        new("offer-vat-known", OfferVatUnknownCode, ConditionCleared, "KDV'si bilinmeyen tekliflerin modellerinde artık KDV oranı var.", $"""
            {KeyStarts("offer-vat-unknown:")} AND {Connection} IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM inventory.channel_offers o
              JOIN catalog.product_variants v ON v."TenantId" = o."TenantId" AND v."Id" = o."VariantId"
              JOIN catalog.products p ON p."TenantId" = v."TenantId" AND p."Id" = v."ProductId"
              LEFT JOIN catalog.product_models m ON m."TenantId" = p."TenantId" AND m."Id" = p."FamilyId"
              WHERE o."TenantId" = i."TenantId" AND o."ConnectionId" = {Connection} AND o."VatRate" IS NULL AND m."VatRate" IS NULL)
            """),
        // An issue about one connection's listings whose connection is gone (Bağlantıyı Sil keeps the row as DELETED).
        ConnectionGoneRule(MappingUnmatchedCode, Unmatched, PttAvmProductLink),
        ConnectionGoneRule(ImportFailedCode, "product-sync-import:"),
        ConnectionGoneRule(BarcodeConflictCode, "product-sync-barcode-conflict:"),
        ConnectionGoneRule(OfferVatUnknownCode, "offer-vat-unknown:"),
        ConnectionGoneRule(UnmatchedOrderLineNotices.IssueCode, UnmatchedOrderLineNotices.KeyPrefix),
        ConnectionGoneRule(HepsiburadaStatuslessOrders.MissingLineCode, HepsiburadaStatuslessOrders.MissingLinePrefix),
        ConnectionGoneRule(ListingObserveCode, "listing-verify-observe:"),
        .. OfferRecordCodes.Select(code => ConnectionGoneRule(code, PriceInventoryOfferIssues.KeyPrefix)),
        ConnectionGoneRule(ModelCodeUniquenessPolicy.ChangeConflictCode, "product-sync-model-code-conflict:"),
        ConnectionGoneRule(PttAvmCodeNotModelCode, "pttavm-product-code:"),
        // pttavm-listing-profile-model:{connection}:{model code} (CatalogImportService.PttAvmModelProfileProductIdsAsync); the
        // scan resolves it itself once the model is no longer ambiguous.
        ConnectionGoneRule(PttAvmProfileModelAmbiguousCode, "pttavm-listing-profile-model:"),
        // trendyol-price-refused:{connection:N}:{variant:N} (TrendyolPriceRefusal, 27 Nov 2026): the refused price of a row
        // that goes stock-only. Its variant, its connection, its offer or every code the send could address it by is gone:
        // no send carries the row any more, so the mark is not left behind.
        VariantGoneRule("variant-gone", TrendyolPriceRefusal.Code, $"{KeyStarts(TrendyolPriceRefusal.KeyPrefix)} AND {Hex32AtThreeAlone}"),
        ConnectionGoneRule(TrendyolPriceRefusal.Code, TrendyolPriceRefusal.KeyPrefix),
        new("offer-gone", TrendyolPriceRefusal.Code, SubjectGone, "kaydın bu bağlantıdaki teklifi artık yok.", $"""
            {KeyStarts(TrendyolPriceRefusal.KeyPrefix)} AND {Hex32AtThreeAlone} AND {Connection} IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM inventory.channel_offers o WHERE o."TenantId" = i."TenantId" AND o."ConnectionId" = {Connection} AND o."VariantId" = {VariantAtThree})
            """),
        // The send reads a Trendyol row's code from its variant link or from its listing row (PriceInventoryComposer); with
        // neither left on the connection the row is never sent.
        new("code-gone", TrendyolPriceRefusal.Code, SubjectGone, "kaydın bu bağlantıdaki pazaryeri kodu artık yok.", $"""
            {KeyStarts(TrendyolPriceRefusal.KeyPrefix)} AND {Hex32AtThreeAlone} AND {Connection} IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection} AND l."VariantId" = {VariantAtThree})
            AND NOT EXISTS (SELECT 1 FROM catalog.channel_listing_profiles p JOIN catalog.channel_listing_variants lv ON lv."TenantId" = p."TenantId" AND lv."ProfileId" = p."Id"
                WHERE p."TenantId" = i."TenantId" AND p."ConnectionId" = {Connection} AND lv."VariantId" = {VariantAtThree} AND lv."ExternalBarcode" IS NOT NULL)
            """),
        // package-transition:{package}:{raw} (OrderIngestionService, 28 Nov 2026): a marketplace status the panel refused. The
        // package is gone (an order delete or reset): nothing is left to disagree about, for the refusal and the end-state
        // conflict alike.
        new("package-gone", PackageIngestionSafety.TransitionRejectedCode, SubjectGone, "kaydın paketi artık yok.", PackageGone),
        new("package-gone", PackageIngestionSafety.TerminalConflictCode, SubjectGone, "kaydın paketi artık yok.", PackageGone),
        // A refused status stops being true once the panel accepted a later marketplace status of the same package, recorded
        // after the refusal and with an event time strictly newer than the latest refusal: its newest TRANSITION_REJECTED
        // history row and the issue's last sighting, whichever is later (a refused status observation writes no history row
        // and may re-open the issue after an old one; an equal time leaves the order unknown, so it stays open). The panel
        // then follows the marketplace again. Panel-written rows (instant picking, a local unpack) prove nothing about the marketplace, and a
        // package in manual review still waits for the owner. The end-state conflict is never closed here: it put the
        // package in manual review, which the owner settles.
        new("later-status-accepted", PackageIngestionSafety.TransitionRejectedCode, ConditionCleared, "pazaryerinden sonra gelen daha yeni bir durum panelde kabul edildi.", $"""
            {KeyStarts(PackageIngestionSafety.TransitionIssueKeyPrefix)} AND {TransitionPackage} IS NOT NULL
            AND EXISTS (SELECT 1 FROM sales.shipment_packages p WHERE p."TenantId" = i."TenantId" AND p."Id" = {TransitionPackage} AND p."Status" <> '{nameof(ShipmentPackageStatus.ManualReview)}')
            AND EXISTS (SELECT 1 FROM sales.order_status_history h
                WHERE h."TenantId" = i."TenantId" AND h."PackageId" = {TransitionPackage}
                  AND h."CanonicalStatus" <> '{PackageIngestionSafety.TransitionRejectedCanonicalStatus}'
                  AND h."SourceEventId" NOT LIKE 'panel-%' AND h."SourceEventId" NOT LIKE 'instant-picking:%'
                  AND h."RecordedAt" > i."LastSeenAt"
                  AND h."OccurredAt" > GREATEST(COALESCE(
                      (SELECT max(r."OccurredAt") FROM sales.order_status_history r
                       WHERE r."TenantId" = i."TenantId" AND r."PackageId" = {TransitionPackage}
                         AND r."CanonicalStatus" = '{PackageIngestionSafety.TransitionRejectedCanonicalStatus}' AND r."RawStatus" = left({TransitionRaw}, 96)),
                      i."LastSeenAt"), i."LastSeenAt"))
            """),
        // stock-order-consumption:{line:N} (StockShortfallNotices, audit QA-005, 6 Dec 2026): the line's shortfall is what the
        // notice asks the owner to count. The owner's rule stands (30 Oct 2026: the missing units are never taken later; a
        // count or a cancellation closes it). Two cases close it here, both read from stored rows: the order line is gone
        // (an order delete or reset), or the line no longer carries any ORDER_STOCK_SHORTFALL units on any stock item, the
        // marker the notice was raised with. That happens when the product was deleted (its stock item and ledger rows go
        // with it) and imported again: the line's stock is taken over with a new baseline and no shortfall (live 17 Nov 2026,
        // 22 of 37 open notices). Such a notice can never close by a count either, as a count closes the notices of the
        // items holding the line's shortfall marker.
        new("line-gone", StockShortfallNotices.IssueCode, SubjectGone, "kaydın sipariş satırı artık yok.", $"""
            {KeyStarts("stock-order-consumption:")} AND {ShortfallLine} IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM sales.order_lines ol WHERE ol."TenantId" = i."TenantId" AND ol."Id" = {ShortfallLine})
            """),
        new("shortfall-gone", StockShortfallNotices.IssueCode, ConditionCleared, "sipariş satırında kayıtlı eksik birim artık yok (ürün silinip yeniden aktarıldı; stok yeni sayımla başladı).", $"""
            {KeyStarts("stock-order-consumption:")} AND {ShortfallLine} IS NOT NULL
            AND EXISTS (SELECT 1 FROM sales.order_lines ol WHERE ol."TenantId" = i."TenantId" AND ol."Id" = {ShortfallLine})
            AND COALESCE((SELECT sum(l."QuantityDelta") FROM inventory.stock_ledger_entries l
                WHERE l."TenantId" = i."TenantId" AND l."SourceType" = 'ORDER_LINE' AND l."SourceId" = CAST({ShortfallLine} AS text)
                  AND l."MovementType" = '{OrderInventoryStockPolicy.ShortfallMovementType}'), 0) <= 0
            """),
        // stock-projection-offer-invalid:{connection:N}:{variant:N} whose variant and connection exist but the connection holds
        // no offer of the variant any more: the send it was left out of has no offer to carry (24 Nov 2026).
        .. PriceStockOfferIssueCodes.All.Select(code => new Rule("offer-gone", code, SubjectGone, "kaydın bu bağlantıdaki teklifi artık yok.", $"""
            {KeyStarts(PriceInventoryOfferIssues.KeyPrefix)} AND {Hex32AtThreeAlone} AND {Connection} IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM inventory.channel_offers o WHERE o."TenantId" = i."TenantId" AND o."ConnectionId" = {Connection} AND o."VariantId" = {VariantAtThree})
            """)),
        // L26-3: warnings whose condition the stored rows answer, which only their age closed until now.
        // product-attribute-value:{product}:{variant}:{attribute}:{value}: the panel attribute has a value of that name now and the variant
        // holds it: on a row of its own, or on the card's shared one (an import moves a value every size has there) while it has none of
        // its own. The value alone is not enough: the warning says it was not assigned. A name with a digit is left out: two sizes may
        // share a key (SizeMarks), so the name does not prove the match.
        new("attribute-value-known", "PRODUCT_ATTRIBUTE_VALUE_UNMAPPED", ConditionCleared, "bu değer artık panelde var ve varyanta atandı.", $"""
            {KeyStarts("product-attribute-value:")} AND {Part(5)} <> '' AND {Part(5)} !~ '[0-9]'
            AND EXISTS (SELECT 1 FROM catalog.attribute_values v
              JOIN catalog.product_attribute_assignments a ON a."TenantId" = v."TenantId" AND a."AttributeId" = v."AttributeId" AND a."ValueId" = v."Id"
              WHERE v."TenantId" = i."TenantId" AND v."IsActive" AND v."AttributeId" = {Uuid(Part(4))} AND v."NormalizedValue" = {Part(5)}
                AND a."ProductId" = {Uuid(Part(2))}
                AND (a."VariantId" = {VariantAtThree} OR a."VariantId" IS NULL AND NOT EXISTS (SELECT 1 FROM catalog.product_attribute_assignments own
                  WHERE own."TenantId" = a."TenantId" AND own."ProductId" = a."ProductId" AND own."VariantId" = {VariantAtThree} AND own."AttributeId" = a."AttributeId")))
            """),
        // category-mapping-unusable:{connection}:{category}: the store's category is no longer matched to this panel category, or the
        // category is an active leaf again.
        new("category-usable", "CATEGORY_MAPPING_UNUSABLE", ConditionCleared, "kategori eşleştirmesi artık kullanılabilir ya da değiştirildi.", $"""
            {KeyStarts("category-mapping-unusable:")} AND {Connection} IS NOT NULL AND {VariantAtThree} IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM catalog.category_mappings m JOIN catalog.categories c ON c."TenantId" = m."TenantId" AND c."Id" = m."LocalId"
              WHERE m."TenantId" = i."TenantId" AND m."ConnectionId" = {Connection} AND m."LocalId" = {VariantAtThree} AND m."Status" = 'VERIFIED' AND NOT (c."IsActive" AND c."IsLeaf"))
            """),
        // variant-link-rejected:{connection}: the store has no variant link the marketplace refused any more (each one has its own
        // LISTING_MISSING record while it does).
        new("no-rejected-link", "VARIANT_LINK_REJECTED", ConditionCleared, "mağazada kodu reddedilen varyant kalmadı.", $"""
            {KeyStarts("variant-link-rejected:")} AND {Connection} IS NOT NULL AND {Part(3)} = ''
            AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection} AND l."HealthStatus" = '{MarketplaceVariantLinkHealth.Rejected}')
            """),
        // order-contract / order-lines / order-coverage:{connection}:{order}:... (a stored order's read refused whole) has no rule: the order
        // row's date also moves with a sibling package's read or a status read without lines, so nothing stored proves that what was
        // refused was taken since. The read that takes it closes it, by the packages its key names (OrderRefusalNotes.Takes).
        // The first of two PttAVM variants with one name no longer goes with its product (its link is gone, cut by the owner, or
        // its code is not found or refused; MarketplaceVariantLinkHealth.SkipsPush): the send without it cannot close its issue.
        new("name-link-gone", PriceStockOfferIssueCodes.PttAvmVariantNameRepeated, ConditionCleared, "kaydın varyantı artık bu bağlantıdan toplu gönderime girmiyor.", $"""
            {KeyStarts(PriceInventoryOfferIssues.KeyPrefix)} AND {Hex32AtThreeAlone} AND {Connection} IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Connection} AND l."VariantId" = {VariantAtThree}
              AND (l."HealthStatus" IS NULL OR l."HealthStatus" NOT IN ('{MarketplaceVariantLinkHealth.Unlinked}', '{MarketplaceVariantLinkHealth.NotFound}', '{MarketplaceVariantLinkHealth.Rejected}')))
            """),
        // price-inventory:{connection}:{code}:{reason}: a later send the marketplace takes closes the refusal (PriceStockLineIssues), but no
        // send of any kind carries a code whose link is cut by the owner or not found there (MarketplaceVariantLinkHealth.SkipsPush; a
        // twice-refused one still goes with a send for its variant alone, so its refusal stays). Live 1 Jan 2027: 31 refusals of 21 Dec.
        // Every link the code names must be such a one, and there must be one: a code no link names is unknown and stays open. A send may
        // also name the code by the listing row's own barcode (Hepsiburada always), so no variant still sent may keep it there. The records of
        // an answer that was never read (unconfirmed, upload failed) share the key and close the same way. The missing
        // listing keeps its own LISTING_MISSING record. "Not sent" records have their own closing and are left out.
        new("refusal-link-gone", PriceStockRefusedCode, ConditionCleared, "bu kodun pazaryerindeki ilanı artık yok ya da eşleştirmesi kaldırıldı; panel bu koda fiyat ve stok göndermiyor.", $"""
            {KeyStarts("price-inventory:")} AND i."Kind" IS NULL AND i."Code" <> '{PriceStockService.NotSentRowCode}' AND {Connection} IS NOT NULL
            AND EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l WHERE {RefusedCodeLink} AND l."HealthStatus" IN ({SilentLinks}))
            AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l WHERE {RefusedCodeLink} AND (l."HealthStatus" IS NULL OR l."HealthStatus" NOT IN ({SilentLinks})))
            AND NOT EXISTS (SELECT 1 FROM catalog.channel_listing_variants r JOIN catalog.channel_listing_profiles p ON p."TenantId" = r."TenantId" AND p."Id" = r."ProfileId"
              WHERE r."TenantId" = i."TenantId" AND p."ConnectionId" = {Connection} AND starts_with(i."DedupeKey", 'price-inventory:' || {Part(2)} || ':' || r."ExternalBarcode" || ':')
                AND NOT EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l WHERE l."TenantId" = r."TenantId" AND l."ConnectionId" = p."ConnectionId" AND l."VariantId" = r."VariantId" AND l."HealthStatus" IN ({SilentLinks})))
            """, ByKey: true)
    ];

    // An offer issue whose offer the send would take now (24 Nov 2026). The checks are the send's own C# functions
    // (PriceInventoryComposer), not copies, so this is not SQL like the rules above. Review of 24 Nov 2026: an issue closes
    // only when the offer passes EVERY check its marketplace's send runs, in the send's order, not only the one that wrote
    // it (a fixed barcode with the offer no longer in TRY is still refused); a check this pass cannot judge keeps it open.
    //   Trendyol, Shopify: StandardOfferRefused (TRY; on Trendyol a price in force), the only refusal of their line.
    //   Hepsiburada: its listing-link check (merchant SKU and hbSku, read from the listing rows and links) follows the price
    //     check and is not judged here: its issues stay open.
    //   N11: N11OfferRefused (TRY), the only refusal (a missing price sends the stock alone).
    //   Pazarama: TRY, the linked barcode (PazaramaBarcodeRefused), and a price in force (PazaramaInForce), so the third
    //     refusal cannot be met whatever the stock does.
    //   PttAVM: the price in force (PttAvmPriceRefused), the linked code (PttAvmCodeRefused), a colour or size
    //     (PttAvmVariantAttributes: without one, whether the variant goes in a product with variants depends on the product
    //     links, so it stays open), and the product limits (variants, total stock), judged over the whole PttAVM product at
    //     send time: the pass takes them as unable to refuse only when the connection's every ACTIVE offer together stays
    //     within them, else the issue stays open.
    // An offer, variant, link or connection missing stays open (unknown stays unknown).
    public const string OfferPassesName = "offer-passes-send-check";
    public const string OfferPassesDetail = "teklif gönderim kontrolünden artık geçiyor.";

    private static readonly string[] ClearedCodes = [PriceStockOfferIssueCodes.ChannelOfferInvalid, PriceStockOfferIssueCodes.PazaramaBarcodeInvalid];
    private static readonly string[] ClearedPlatforms = [PlatformCodes.Trendyol, PlatformCodes.Shopify, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm];

    // Whether the send would take the offer now (see above); false when any check refuses it or cannot be judged.
    // pttAvmWithinLimits: the connection's ACTIVE offers together stay within PttAVM's product limits (PttAVM only).
    internal static bool OfferPassesNow(string platform, string code, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards, string? linkCode, bool pttAvmWithinLimits)
    {
        if (code is not (PriceStockOfferIssueCodes.ChannelOfferInvalid or PriceStockOfferIssueCodes.PazaramaBarcodeInvalid)) return false;
        if (code == PriceStockOfferIssueCodes.PazaramaBarcodeInvalid && platform != PlatformCodes.Pazarama) return false;
        return platform switch
        {
            PlatformCodes.Trendyol or PlatformCodes.Shopify => !PriceInventoryComposer.StandardOfferRefused(platform, offer, variant, cards),
            PlatformCodes.N11 => !PriceInventoryComposer.N11OfferRefused(offer),
            PlatformCodes.Pazarama => PriceInventoryComposer.IsTry(offer)
                && linkCode is not null && !PriceInventoryComposer.PazaramaBarcodeRefused(linkCode.Trim())
                && PriceInventoryComposer.PazaramaInForce(offer, variant, cards).Known,
            PlatformCodes.PttAvm => !PriceInventoryComposer.PttAvmPriceRefused(offer, PriceInventoryComposer.PttAvmPriceInForce(offer, variant, cards))
                && linkCode is not null && !PriceInventoryComposer.PttAvmCodeRefused(linkCode.Trim())
                && PriceInventoryComposer.PttAvmVariantAttributes(variant.OptionSignature).Count > 0
                && pttAvmWithinLimits,
            _ => false
        };
    }

    // Whether the connection's ACTIVE offers together stay within PttAVM's product limits: no PttAVM product built from them
    // can then hold more variants, or more stock, than PttAVM takes (the send's own quantity rule per offer).
    private static async Task<bool> PttAvmWithinLimitsAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var active = await (from offer in db.ChannelOffers.AsNoTracking()
                            join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                            from inventory in inventories.DefaultIfEmpty()
                            where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE"
                            select new { Available = inventory == null ? (decimal?)null : inventory.Available, offer.SafetyStock })
            .Take(PttAvmPriceInventoryRules.MaxVariantsPerProduct + 1)
            .ToListAsync(cancellationToken);
        return active.Count <= PttAvmPriceInventoryRules.MaxVariantsPerProduct
            && active.Sum(row => row.Available is { } available ? PttAvmPriceInventoryRules.Quantity(available - row.SafetyStock) : 0) <= PttAvmPriceInventoryRules.MaxQuantity;
    }


    private static async Task<Dictionary<string, int>> ResolveClearedOffersAsync(AppDbContext db, Guid? tenantId, DateTimeOffset resolvedAt, int batchSize, int maxBatches, string actor, CancellationToken cancellationToken)
    {
        var prefix = PriceInventoryOfferIssues.KeyPrefix;
        var suffix = SuffixOf(ConditionCleared, OfferPassesDetail, actor);
        var resolved = new Dictionary<string, int>(StringComparer.Ordinal);
        var after = Guid.Empty;
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var open = await db.OperationalIssues.AcrossTenants("OperationalIssue@OrphanedOperationalIssues.ResolveClearedOffersAsync").AsNoTracking()
                .Where(x => x.Status != IssueStatus.Resolved && x.TenantId != null && (tenantId == null || x.TenantId == tenantId)
                    && ClearedCodes.Contains(x.Code) && x.DedupeKey.StartsWith(prefix) && x.Id > after)
                .OrderBy(x => x.Id).Take(batchSize)
                .Select(x => new { x.Id, TenantId = x.TenantId!.Value, x.DedupeKey, x.Code, x.Summary })
                .ToListAsync(cancellationToken);
            if (open.Count == 0) break;
            after = open[^1].Id;
            var keyed = open.Select(issue => (issue.Id, issue.TenantId, issue.Code, issue.Summary, Key: PriceInventoryOfferIssues.Parse(issue.DedupeKey))).Where(issue => issue.Key is not null).ToList();
            var passed = new List<(Guid Id, Guid TenantId, string Code, string Summary)>();
            foreach (var tenant in keyed.GroupBy(issue => issue.TenantId))
            {
                using var part = db.ServeTenant(tenant.Key);
                var connectionIds = tenant.Select(issue => issue.Key!.Value.ConnectionId).Distinct().ToArray();
                var variantIds = tenant.Select(issue => issue.Key!.Value.VariantId).Distinct().ToArray();
                var platforms = await db.PlatformConnections.AsNoTracking()
                    .Where(x => x.TenantId == tenant.Key && connectionIds.Contains(x.Id) && x.Status != "DELETED" && ClearedPlatforms.Contains(x.PlatformCode))
                    .ToDictionaryAsync(x => x.Id, x => x.PlatformCode, cancellationToken);
                var offers = await db.ChannelOffers.AsNoTracking()
                    .Where(x => x.TenantId == tenant.Key && connectionIds.Contains(x.ConnectionId) && variantIds.Contains(x.VariantId))
                    .ToListAsync(cancellationToken);
                // The code the send reads for the variant: its variant link on the connection (one; two links is unknown).
                var links = await db.MarketplaceVariantLinks.AsNoTracking()
                    .Where(x => x.TenantId == tenant.Key && connectionIds.Contains(x.ConnectionId) && variantIds.Contains(x.VariantId))
                    .Select(x => new { x.ConnectionId, x.VariantId, x.ExternalId })
                    .ToListAsync(cancellationToken);
                var variants = await db.ProductVariants.AsNoTracking()
                    .Where(x => x.TenantId == tenant.Key && variantIds.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, cancellationToken);
                var cards = await PriceInventoryComposer.CardPanelPricesAsync(db, tenant.Key, variants.Values.Select(x => x.ProductId), cancellationToken);
                var pttAvmLimits = new Dictionary<Guid, bool>();
                foreach (var (id, _, code, summary, key) in tenant)
                {
                    var (connectionId, variantId) = key!.Value;
                    if (!platforms.TryGetValue(connectionId, out var platform) || !variants.TryGetValue(variantId, out var variant)) continue;
                    if (offers.FirstOrDefault(x => x.ConnectionId == connectionId && x.VariantId == variantId) is not { } offer) continue;
                    var linkCode = links.Where(x => x.ConnectionId == connectionId && x.VariantId == variantId).Select(x => x.ExternalId).ToList() is [var single] ? single : null;
                    var withinLimits = platform == PlatformCodes.PttAvm && (pttAvmLimits.TryGetValue(connectionId, out var known) ? known : pttAvmLimits[connectionId] = await PttAvmWithinLimitsAsync(db, tenant.Key, connectionId, cancellationToken));
                    if (OfferPassesNow(platform, code, offer, variant, cards, linkCode, withinLimits)) passed.Add((id, tenant.Key, code, summary));
                }
            }
            // Only an issue still as it was read: one the send wrote again meanwhile (another code or text) is judged next time. On its
            // tenant as well as its id (ARC-011): the issue was read with that tenant, so the same row is written.
            foreach (var (id, issueTenant, code, summary) in passed)
            {
                using var part = db.ServeTenant(issueTenant);
                var done = await db.OperationalIssues
                    .Where(x => x.TenantId == issueTenant && x.Id == id && x.Status != IssueStatus.Resolved && x.Code == code && x.Summary == summary)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.Status, IssueStatus.Resolved)
                        .SetProperty(x => x.ResolvedAt, resolvedAt)
                        .SetProperty(x => x.Summary, x => x.Summary + suffix), cancellationToken);
                if (done > 0) resolved[code] = resolved.GetValueOrDefault(code) + done;
            }
            if (open.Count < batchSize) break;
        }
        return resolved;
    }

    // The codes the pass may touch: every other code is left alone, but for the refusals told by their key (Rule.ByKey).
    public static IReadOnlySet<string> Codes { get; } = Rules.Select(rule => rule.Code).ToHashSet(StringComparer.Ordinal);

    // Resolves the open issues the rules match, of one tenant (null: every tenant), at most batchSize x maxBatches per rule;
    // subjectGoneOnly keeps to the SubjectGone rules (a delete), onlyCode to the rules of one code. Returns how many per code and reason. Idempotent.
    public static async Task<IReadOnlyDictionary<(string Code, string Reason),
        int>> ResolveAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, int batchSize, int maxBatches, string actor,
            CancellationToken cancellationToken, bool subjectGoneOnly = false, string? onlyCode = null)
    {
        var resolvedAt = now.ToUniversalTime();
        var counts = new Dictionary<(string Code, string Reason), int>();
        foreach (var rule in Rules.Where(rule => (!subjectGoneOnly || rule.Reason == SubjectGone) && (onlyCode is null || rule.Code == onlyCode)))
        {
            for (var batch = 0; batch < maxBatches; batch++)
            {
                var codes = await db.Database.SqlQueryRaw<string>(rule.UpdateSql,
                    new NpgsqlParameter("tenant", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = tenantId is { } id ? (object)id : DBNull.Value },
                    new NpgsqlParameter<int>("batch", batchSize),
                    new NpgsqlParameter<DateTimeOffset>("now", resolvedAt),
                    new NpgsqlParameter<string>("suffix", rule.Suffix(actor))).ToListAsync(cancellationToken);
                if (codes.Count > 0) counts[(rule.Code, rule.Reason)] = counts.GetValueOrDefault((rule.Code, rule.Reason)) + codes.Count;
                if (codes.Count < batchSize) break;
            }
        }
        if (!subjectGoneOnly && onlyCode is null)
        {
            foreach (var (code, cleared) in await ResolveClearedOffersAsync(db, tenantId, resolvedAt, batchSize, maxBatches, actor, cancellationToken))
                counts[(code, ConditionCleared)] = counts.GetValueOrDefault((code, ConditionCleared)) + cleared;
            foreach (var (code, settled) in await WebColorIssues.ResolveSettledAsync(db, tenantId, resolvedAt, batchSize, maxBatches, actor, cancellationToken))
                counts[(code, ConditionCleared)] = counts.GetValueOrDefault((code, ConditionCleared)) + settled;
        }
        return counts;
    }

    // The summary mark every issue this pass resolved carries (Rule.Suffix), whoever ran it.
    public const string ResolvedMark = " · Otomatik kapatıldı (sistem, ";

    // The read-only check after a pass (.local-docs/veri-sagligi-verify.sql): every issue the pass resolved, by status, code
    // and the rule that matches it now (the same match text); one no rule matches any more is listed as such. Then the
    // issues still open, by code. An offer the send's own check passed (ResolveClearedOffersAsync, C#, not SQL) is listed
    // under that check by the detail its summary carries.
    public static string VerifySql(string? tenantCondition = null)
    {
        var cases = string.Join("\n", Rules.Select((rule, index) => $"""      WHEN {rule.Match} THEN '{index:D2} {rule.Name}|{rule.Reason}'"""))
            + $"""

                  WHEN i."Code" IN ('{PriceStockOfferIssueCodes.ChannelOfferInvalid}', '{PriceStockOfferIssueCodes.PazaramaBarcodeInvalid}') AND position('— {OfferPassesDetail}' in i."Summary") > 0 THEN '{Rules.Count:D2} {OfferPassesName}|{ConditionCleared}'
                  WHEN i."Code" = '{WebColorIssues.MappingRequiredCode}' AND position('— {WebColorIssues.MappedDetail}' in i."Summary") > 0 THEN '{Rules.Count + 1:D2} web-color-mapped|{ConditionCleared}'
                  WHEN i."Code" IN ('{WebColorIssues.MappingRequiredCode}', '{WebColorIssues.ValueUnmappedCode}') AND position('— {WebColorIssues.LiveDetail}' in i."Summary") > 0 THEN '{Rules.Count + 2:D2} web-color-live|{ConditionCleared}'
            """;
        var tenant = tenantCondition is null ? "" : $" AND {tenantCondition}";
        return $"""
            -- Generated from OrphanedOperationalIssues.Rules (OrphanedOperationalIssues.VerifySql): read only.
            -- Every issue the orphaned-issue pass resolved, by status, code and the rule that matches it now; expected: each one
            -- Resolved and matched by a rule of its own code, none listed under NO RULE MATCHES NOW. Then what stays open.
            WITH passed AS (
              SELECT i.* FROM ops.operational_issues i
              WHERE i."TenantId" IS NOT NULL AND position('{ResolvedMark}' in i."Summary") > 0{tenant}),
            classified AS (
              SELECT i."Status" AS status, i."Code" AS code, i."ResolvedAt" AS resolved_at, CASE
            {cases}
                ELSE NULL END AS rule_reason
              FROM passed i)
            SELECT 'resolved by the pass' AS kind, status, code, COALESCE(split_part(rule_reason, '|', 2), 'NO RULE MATCHES NOW') AS reason,
                   COALESCE(split_part(rule_reason, '|', 1), '') AS rule, count(*) AS issues, min(resolved_at) AS first_resolved, max(resolved_at) AS last_resolved
            FROM classified GROUP BY 1, 2, 3, 4, 5
            UNION ALL
            SELECT 'open now', CAST(i."Status" AS text), i."Code", '', '', count(*), NULL, NULL
            FROM ops.operational_issues i WHERE i."Status" <> '{ResolvedStatus}' AND i."TenantId" IS NOT NULL{tenant} GROUP BY 2, 3
            ORDER BY 1 DESC, 2, 3, 4, 5;
            """;
    }

    // The read-only prediction (.local-docs/veri-sagligi-predict.sql): every open issue of the codes above, by code, reason
    // and rule, with the rules' own match text in their own order, so it counts what the pass resolves; and the ones it
    // leaves open, by code. tenantCondition narrows it to one tenant (the tests). perRuleCap is batchSize x maxBatches.
    public static string PredictSql(int perRuleCap, string? tenantCondition = null)
    {
        var cases = string.Join("\n", Rules.Select((rule, index) => $"""      WHEN {rule.Match} THEN '{index:D2} {rule.Name}|{rule.Reason}'"""));
        return $"""
            -- Generated from OrphanedOperationalIssues.Rules (OrphanedOperationalIssues.PredictSql): read only.
            -- What the first maintenance pass resolves (code x reason x rule; at most {perRuleCap} per rule a pass) and what stays open.
            WITH open_issues AS (
              SELECT i.* FROM ops.operational_issues i
              WHERE i."Status" <> '{ResolvedStatus}' AND i."TenantId" IS NOT NULL{(tenantCondition is null ? "" : $" AND {tenantCondition}")}),
            classified AS (
              SELECT i."Code" AS code, CASE
            {cases}
                ELSE NULL END AS rule_reason
              FROM open_issues i),
            by_rule AS (
              SELECT code, split_part(rule_reason, '|', 2) AS reason, split_part(rule_reason, '|', 1) AS rule, count(*) AS matched
              FROM classified WHERE rule_reason IS NOT NULL GROUP BY 1, 2, 3)
            SELECT 'resolves' AS kind, code, reason, rule, LEAST(matched, {perRuleCap}) AS issues FROM by_rule
            UNION ALL
            SELECT 'stays open', code, '', '', count(*) FROM classified WHERE rule_reason IS NULL GROUP BY code
            ORDER BY 1, 2, 3, 4;
            """;
    }
}
