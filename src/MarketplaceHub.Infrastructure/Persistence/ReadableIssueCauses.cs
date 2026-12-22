using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// Owner rule (2 Dec 2026): an old problem drops when a later success shows its cause is gone; its age proves nothing. The
// daily retention closed every record not seen for 30 days, so a record written once ("Fatura Düzeltme Gerekli", an order
// that could not take its stock) disappeared while its invoice or its stock still waited (live, 19 Dec 2026).
// These are the records whose cause the panel can read from its own rows. Age never closes one of them. When one has not been
// seen for the stale time its cause is read again (OperationalIssueRetentionService.ReviewCausesAsync):
//   Gone    the cause is over: closed as AUTO;
//   Present the cause is seen now: it stays open, and "last seen" is today;
//   neither (or no condition here): it stays open as it is. Its own writer or OrphanedOperationalIssues closes it.
// A code that is not listed is still closed by age: its cause is a past event no row holds any more, or a job reads it again
// every day and would record it anew.
internal static class ReadableIssueCauses
{
    // Applies: which records the entry is about. A record of the code whose key does not name what must be read is not
    // covered: nothing could ever close it, so age still does.
    internal sealed record Cause(string Name, string Applies, string? Gone, string? Present);

    private static readonly string Subject = OrphanedOperationalIssues.Uuid(OrphanedOperationalIssues.Part(2));
    private const string OpenIssue = """i."Status" <> 'Resolved' AND i."TenantId" IS NOT NULL""";

    private static string Code(params string[] codes) => $"""i."Code" IN ({string.Join(", ", codes.Select(code => $"'{code}'"))})""";

    private static string Invoice(params InvoiceStatus[] statuses) => $"""
        EXISTS (SELECT 1 FROM billing.invoices v WHERE v."TenantId" = i."TenantId" AND v."Id" = {Subject}
          AND v."Status" IN ({string.Join(", ", statuses.Select(status => $"'{status}'"))}))
        """;

    // No invoice row left, or the invoice was cancelled: there is nothing to adjust or document any more.
    private static readonly string InvoiceOver = $"""
        NOT EXISTS (SELECT 1 FROM billing.invoices v WHERE v."TenantId" = i."TenantId" AND v."Id" = {Subject}
          AND v."Status" NOT IN ('{nameof(InvoiceStatus.Cancelled)}', '{nameof(InvoiceStatus.CancelledLocal)}'))
        """;

    private static readonly string LinkToRemove = $"""
        EXISTS (SELECT 1 FROM billing.marketplace_delivery_states d WHERE d."TenantId" = i."TenantId" AND d."InvoiceId" = {Subject}
          AND d."Status" IN ('{MarketplaceInvoiceLinkRevocationPolicy.Required}', '{MarketplaceInvoiceLinkRevocationPolicy.Started}', '{MarketplaceInvoiceLinkRevocationPolicy.Unknown}'))
        """;

    private static string BrokenLink(string health) => $"""
        EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Subject} AND l."HealthStatus" = '{health}')
        """;

    private static readonly string ConnectionLives = $"""
        EXISTS (SELECT 1 FROM integration.platform_connections c WHERE c."TenantId" = i."TenantId" AND c."Id" = {Subject} AND c."Status" <> 'DELETED')
        """;

    // price-inventory:{connection}:{code}:{reason}: the record names this marketplace code.
    private static string NamesCode(string column) => $"""starts_with(i."DedupeKey", 'price-inventory:' || {OrphanedOperationalIssues.Part(2)} || ':' || {column} || ':')""";

    public static readonly IReadOnlyList<Cause> All =
    [
        new("invoice-adjustment", Code(InvoiceAdjustmentTracking.AdjustmentRequiredCode), InvoiceOver,
            Invoice(InvoiceStatus.AdjustmentRequired, InvoiceStatus.ManualReview, InvoiceStatus.CancellationPending, InvoiceStatus.CancellationRejected)),
        // The invoice scan closes the note itself once no returned part is left.
        new("return-document", Code(InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode), InvoiceOver,
            Invoice(InvoiceStatus.Accepted, InvoiceStatus.MarketplacePending, InvoiceStatus.MarketplaceFailed, InvoiceStatus.Completed, InvoiceStatus.ManualReview)),
        new("invoice-link-revocation", Code(InvoiceAdjustmentTracking.LinkRevocationRequiredCode), $"NOT {LinkToRemove}", LinkToRemove),
        // A count or a cancellation closes it (StockShortfallNotices); a line or shortfall that is gone, OrphanedOperationalIssues.
        new("stock-shortfall", Code(StockShortfallNotices.IssueCode), null, OrphanedOperationalIssues.ShortfallStands),
        new("listing-not-found", $"{Code("LISTING_NOT_FOUND", "VARIANT_LINK_NOT_FOUND")} AND {Subject} IS NOT NULL",
            $"NOT {BrokenLink(MarketplaceVariantLinkHealth.NotFound)}", BrokenLink(MarketplaceVariantLinkHealth.NotFound)),
        new("variant-link-rejected", $"{Code("VARIANT_LINK_REJECTED")} AND {Subject} IS NOT NULL",
            $"NOT {BrokenLink(MarketplaceVariantLinkHealth.Rejected)}", BrokenLink(MarketplaceVariantLinkHealth.Rejected)),
        // A return whose order the panel does not have: over once the order is here (or its connection is deleted).
        new("return-order", $"{Code("RETURN_ORDER_NOT_FOUND")} AND {Subject} IS NOT NULL",
            $"""
            NOT {ConnectionLives} OR EXISTS (SELECT 1 FROM sales.orders o WHERE o."TenantId" = i."TenantId" AND o."ConnectionId" = {Subject}
              AND i."DedupeKey" = 'return-order:' || {OrphanedOperationalIssues.Part(2)} || ':' || o."ExternalOrderId")
            """, null),
        // Its own pass closes it when the line is linked (ResolveLinkedReturnLineIssuesAsync); here, when the claim is gone.
        new("return-line-unlinked", $"{Code("RETURN_LINE_ORDER_LINE_NOT_FOUND")} AND {Subject} IS NOT NULL",
            $"""
            NOT EXISTS (SELECT 1 FROM sales.return_claims r WHERE r."TenantId" = i."TenantId" AND r."ConnectionId" = {Subject}
              AND starts_with(i."DedupeKey", 'return-line-unlinked:' || {OrphanedOperationalIssues.Part(2)} || ':' || r."ExternalClaimId" || ':'))
            """, null),
        // A marketplace write whose result was never confirmed, while its record is kept (JobRetentionService purges it after
        // its own retention; from then on nothing says what became of it and age closes the problem).
        new("external-effect", $"""
            {Code("EXTERNAL_EFFECT_UNRESOLVED")} AND EXISTS (SELECT 1 FROM integration.external_effect_records e WHERE e."TenantId" = i."TenantId" AND e."Id" = {Subject})
            """,
            $"""
            EXISTS (SELECT 1 FROM integration.external_effect_records e WHERE e."TenantId" = i."TenantId" AND e."Id" = {Subject}
              AND (e."Outcome" = '{ExternalEffectReconcilePolicy.AppliedOutcome}' OR EXISTS (SELECT 1 FROM integration.external_effect_records later
                WHERE later."TenantId" = e."TenantId" AND later."TargetId" = e."TargetId" AND later."Action" = e."Action" AND later."EffectType" = e."EffectType"
                  AND later."CreatedAt" > e."CreatedAt" AND later."Outcome" = '{ExternalEffectReconcilePolicy.AppliedOutcome}')))
            """,
            $"""
            EXISTS (SELECT 1 FROM integration.external_effect_records e WHERE e."TenantId" = i."TenantId" AND e."Id" = {Subject}
              AND e."Outcome" = '{ExternalEffectReconcilePolicy.UnresolvedOutcome}')
            """),
        // The end-state conflict put its package in manual review; the owner settles it there. A refused status has its own
        // rules (OrphanedOperationalIssues), which compare the last sighting with later statuses: it is never refreshed here.
        new("package-conflict", Code(PackageIngestionSafety.TerminalConflictCode),
            $"""NOT EXISTS (SELECT 1 FROM sales.shipment_packages p WHERE p."TenantId" = i."TenantId" AND p."Id" = {Subject} AND p."Status" = '{nameof(ShipmentPackageStatus.ManualReview)}')""",
            $"""EXISTS (SELECT 1 FROM sales.shipment_packages p WHERE p."TenantId" = i."TenantId" AND p."Id" = {Subject} AND p."Status" = '{nameof(ShipmentPackageStatus.ManualReview)}')"""),
        new("package-refused-status", Code(PackageIngestionSafety.TransitionRejectedCode), null, null),
        // The provider keeps invoices of this connection under its own number: the invoice checks read this record
        // (InvoiceReconcileJob, InvoiceOwnerStatements), so it lasts as long as the connection.
        new("invoice-uuid", Code(InvoiceProviderIdentityPolicy.UuidMismatchIssueCode), $"NOT {ConnectionLives}", ConnectionLives),
        // A price/stock line the marketplace refused: over once a later send of the same code was taken, or once nothing on
        // the connection is sent under that code. Silence proves neither.
        new("price-stock-line", $"""i."DedupeKey" LIKE 'price-inventory:%' AND {Subject} IS NOT NULL""",
            $"""
            EXISTS (SELECT 1 FROM integration.price_stock_send_log s WHERE s."TenantId" = i."TenantId" AND s."ConnectionId" = {Subject}
              AND s."CreatedAt" > i."LastSeenAt" AND s."Result" IN ('{PriceStockSendResults.Applied}', '{PriceStockSendResults.Unchanged}') AND {NamesCode("s.\"Barcode\"")})
            OR NOT (EXISTS (SELECT 1 FROM catalog.marketplace_variant_links l LEFT JOIN catalog.product_variants v ON v."TenantId" = l."TenantId" AND v."Id" = l."VariantId"
                WHERE l."TenantId" = i."TenantId" AND l."ConnectionId" = {Subject}
                  AND ({NamesCode("l.\"ExternalId\"")} OR {NamesCode("l.\"ExternalBarcode\"")} OR {NamesCode("l.\"ExternalSku\"")} OR {NamesCode("v.\"Barcode\"")} OR {NamesCode("v.\"Sku\"")}))
              OR EXISTS (SELECT 1 FROM catalog.channel_listing_profiles p JOIN catalog.channel_listing_variants lv ON lv."TenantId" = p."TenantId" AND lv."ProfileId" = p."Id"
                WHERE p."TenantId" = i."TenantId" AND p."ConnectionId" = {Subject} AND ({NamesCode("lv.\"ExternalBarcode\"")} OR {NamesCode("lv.\"ExternalSku\"")})))
            """, null),
        // An offer the automatic send leaves out, and a marketplace product the panel has no card for: their writers and
        // OrphanedOperationalIssues close them on evidence. A new product import may be months away.
        new("offer-unsendable", Code([.. PriceStockOfferIssueCodes.All]), null, null),
        new("product-unmatched", Code(OrphanedOperationalIssues.MappingUnmatchedCode), null, null),
        // An order the import refused stays until it is imported (owner, 14 Nov 2026).
        new("order-not-imported", Code(OperationalIssueRetentionService.OrderNotImportedCode), null, null),
        // A refused Trendyol price is state, not a sighting: while it is open the row goes stock-only. Closed by age, the
        // refused price would go again with the stock and the stock would be refused with it.
        new("trendyol-price-refused", Code(TrendyolPriceRefusal.Code), null, null)
    ];

    // What age still closes: a record no entry covers and whose state the issue sync does not derive.
    public static readonly string StaleSql = Raw($"""
        UPDATE ops.operational_issues i SET "Status" = 'Resolved', "ResolutionKind" = '{OperationalIssueKinds.ResolvedStale}', "ResolvedAt" = @now
        WHERE i."Status" = 'Open' AND i."LastSeenAt" < @cutoff
          AND (i."Kind" IS NULL OR i."Kind" NOT IN ({string.Join(", ", OperationalIssueKinds.StateDerived.Select(kind => $"'{kind}'"))}))
          AND NOT ({string.Join(" OR ", All.Select(cause => $"({cause.Applies})"))})
        """);

    public static string CloseSql(Cause cause) => Raw($"""
        UPDATE ops.operational_issues i SET "Status" = 'Resolved', "ResolutionKind" = '{OperationalIssueKinds.ResolvedAuto}', "ResolvedAt" = @now
        WHERE {OpenIssue} AND i."LastSeenAt" < @cutoff AND ({cause.Applies}) AND ({cause.Gone})
        """);

    public static string KeepSql(Cause cause) => Raw($"""
        UPDATE ops.operational_issues i SET "LastSeenAt" = @now
        WHERE {OpenIssue} AND i."LastSeenAt" < @cutoff AND ({cause.Applies}) AND ({cause.Present})
        """);

    // EF reads raw SQL as a composite format string; the uuid pattern's braces are text.
    private static string Raw(string sql) => sql.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);

    public static object[] Times(DateTimeOffset now, DateTimeOffset cutoff) =>
        [new NpgsqlParameter<DateTimeOffset>("now", now.ToUniversalTime()), new NpgsqlParameter<DateTimeOffset>("cutoff", cutoff.ToUniversalTime())];
}
