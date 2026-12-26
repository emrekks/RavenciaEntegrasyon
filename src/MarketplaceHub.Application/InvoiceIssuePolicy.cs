using System.Text.Json;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

public sealed record InvoiceIssueRefusal(string Code, string Message);

/// <summary>
/// Orders the automatic domestic SALE flow must not invoice. Each refusal is a fiscal decision:
/// the wrong document type would have to be cancelled and issued again at the tax authority.
/// </summary>
public static class InvoiceIssuePolicy
{
    public const string EInvoiceRecipientCode = "EINVOICE_RECIPIENT_REQUIRES_EFATURA";
    public const string EInvoiceRecipientReviewCode = "EINVOICE_RECIPIENT_REVIEW_REQUIRED";
    public const string AdjustmentFlowUnavailableCode = "INVOICE_ADJUSTMENT_FLOW_UNAVAILABLE";
    public const string ExportFlowRequiredCode = "INVOICE_EXPORT_FLOW_REQUIRED";
    public const string RecipientTaxIdInvalidCode = "EFATURAM_RECIPIENT_TAX_ID_INVALID";
    public const string EInvoiceTargetAliasUnresolvedCode = "EINVOICE_TARGET_ALIAS_UNRESOLVED";
    public const string EInvoiceTaxpayerConflictCode = "EINVOICE_TAXPAYER_CONFLICT";
    public const string EInvoiceTaxpayerChangedCode = "EINVOICE_TAXPAYER_STATUS_CHANGED";
    public const string RecipientKindUnknownCode = "EFATURAM_RECIPIENT_KIND_UNKNOWN";
    public const string RecipientPlaceholderForCorporateCode = "EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE";

    // L06-5: the address names a country other than Türkiye without its code (Shopify gives the name only), which the panel cannot write.
    public const string RecipientCountryUnknownCode = "EFATURAM_RECIPIENT_COUNTRY_UNKNOWN";
    public static readonly InvoiceIssueRefusal RecipientCountryUnknown = new(RecipientCountryUnknownCode,
        "Fatura adresi Türkiye dışında bir ülkede. Panel yurt dışındaki alıcıya fatura kesmez; Türkiye yazılarak fatura kesilmedi. Faturayı E-Faturam portalında doğru ülkeyle düzenleyip siparişe manuel belge olarak ekleyin.");

    // 16 Nov 2026: a Hepsiburada buyer whose kind its invoice details do not make clear waits for the owner ("unknown
    // waits"); it never goes out as an individual e-Archive.
    public static readonly InvoiceIssueRefusal RecipientKindUnknown = new(RecipientKindUnknownCode,
        "Hepsiburada alıcının bireysel mi kurumsal mı olduğunu açıkça bildirmedi: siparişin fatura bilgilerinde vergi numarası ile vergi dairesi birlikte yok ya da vergi numarası T.C. kimlik numarasıyla birlikte geldi. Alıcı türü belirsiz olduğu için fatura kesilmedi. Hepsiburada satıcı panelinde siparişin fatura bilgilerini kontrol edin; faturayı E-Faturam portalında doğru alıcıya düzenleyip siparişe manuel belge olarak ekleyin.");

    // 16 Nov 2026, every marketplace: the order holds a company's valid VKN but the invoice would go to 11111111111.
    public static readonly InvoiceIssueRefusal RecipientPlaceholderForCorporate = new(RecipientPlaceholderForCorporateCode,
        "Siparişin fatura bilgilerinde geçerli bir şirket vergi numarası (VKN) var, ancak fatura bireysel alıcı kimliği 11111111111 ile kesilecekti. Yanlış alıcıya fatura kesilmedi. Siparişin alıcı türünü pazaryeri panelinde kontrol edin; gerekirse faturayı E-Faturam portalında şirket adına düzenleyip siparişe manuel belge olarak ekleyin.");

    // Invoices stopped before the taxpayer lookup existed keep this code; no new invoice gets it.
    public static readonly InvoiceIssueRefusal EInvoiceRecipient = new(EInvoiceRecipientCode,
        "Alıcı e-Fatura mükellefi. Bu siparişe e-Arşiv fatura kesilemez; o tarihte otomatik e-Fatura kapalıydı. Önizlemeyi yeniden açın; mükellef sorgusu faturayı e-Fatura olarak hazırlar.");

    public static readonly InvoiceIssueRefusal EInvoiceRecipientReview = new(EInvoiceRecipientReviewCode,
        "Alıcı bir şirket ve E-Faturam e-Fatura mükellef sorgusu yanıt vermedi veya yanıtı doğrulanamadı. Türü bilinmeyen fatura kesilmedi. Birkaç dakika sonra önizlemeyi yeniden açın; sorun sürerse faturayı E-Faturam portalında doğru türde (mükellefse e-Fatura, değilse e-Arşiv) düzenleyip panele manuel belge olarak ekleyin.");

    public static readonly InvoiceIssueRefusal EInvoiceTargetAliasUnresolved = new(EInvoiceTargetAliasUnresolvedCode,
        "Alıcı e-Fatura mükellefi ancak birden fazla e-Fatura posta kutusu etiketi var ve varsayılan (defaultpk) etiket tek olarak seçilemedi. Fatura kesilmedi; faturayı E-Faturam portalında alıcının istediği etikete e-Fatura olarak düzenleyip panele manuel belge olarak ekleyin.");

    public static readonly InvoiceIssueRefusal EInvoiceTaxpayerConflict = new(EInvoiceTaxpayerConflictCode,
        "Pazaryeri alıcıyı e-Fatura mükellefi olarak bildirdi, ancak E-Faturam mükellef sorgusu alıcıyı e-Fatura kayıtlı kullanıcı listesinde bulamadı. Kaynaklar çeliştiği için fatura kesilmedi; alıcının durumunu kontrol edip faturayı E-Faturam portalında doğru türde düzenleyin.");

    public static readonly InvoiceIssueRefusal EInvoiceTaxpayerChanged = new(EInvoiceTaxpayerChangedCode,
        "Faturanın türü, güncel e-Fatura mükellef sorgusunun sonucuyla eşleşmiyor (alıcının mükellefiyeti değişmiş olabilir). Fatura gönderilmedi; önizlemeyi yeniden açıp güncel türle onaylayın.");

    public static readonly InvoiceIssueRefusal AdjustmentFlowUnavailable = new(AdjustmentFlowUnavailableCode,
        "Panel iade ya da düzeltme faturası kesmez (sahip kararı, 6 Kasım 2026); orijinal faturaya bağlı yeni mali belge oluşturulmadı.");

    public static readonly InvoiceIssueRefusal ExportFlowRequired = new(ExportFlowRequiredCode,
        "Bu sipariş mikro ihracat siparişi veya TRY dışı para birimiyle geldi. Yurt içi e-Arşiv satış faturası kesilemez; ihracat faturası akışı gerekli.");

    // 27 Nov 2026 (owner, finding C-11.9): an order the one micro-export rule (MicroExportRule) cannot call micro export or
    // domestic, because a field is missing or its signals disagree, gets no invoice type by guess: it waits for the owner.
    public const string MicroExportUnknownCode = "INVOICE_MICRO_EXPORT_UNKNOWN";

    /// <summary>The refusal without the order's own reason, for a stored validation code.</summary>
    public static readonly InvoiceIssueRefusal MicroExportUnknown = MicroExportUnknownFor(null);

    public static InvoiceIssueRefusal MicroExportUnknownFor(string? reason) => new(MicroExportUnknownCode,
        "Siparişin mikro ihracat mı yurt içi satış mı olduğu açık değil"
        + (string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason})")
        + ". Fatura türü tahmin edilmedi ve fatura kesilmedi; sahibin incelemesini bekliyor. Siparişi Trendyol satıcı panelinde kontrol edin: mikro ihracatsa ihracat faturasını, yurt içiyse e-Arşiv ya da e-Fatura'yı E-Faturam portalında düzenleyip siparişe manuel belge olarak ekleyin.");

    /// <summary>The first reason the automatic SALE flow must not issue this invoice, or null.</summary>
    public static InvoiceIssueRefusal? Refusal(string invoiceType, string? currency, MicroExportDecision microExport)
    {
        if (!IsTurkishLira(currency) || microExport.State == MicroExportState.MicroExport) return ExportFlowRequired;
        if (microExport.State == MicroExportState.Unknown) return MicroExportUnknownFor(microExport.Reason);
        return null;
    }

    /// <summary>
    /// <see cref="Refusal(string, string, MicroExportDecision)"/> plus the taxpayer lookup (<see cref="EInvoiceRecipientPolicy"/>):
    /// its own refusal, or an invoice whose saved type is not the type the lookup asks for now.
    /// </summary>
    public static InvoiceIssueRefusal? Refusal(string invoiceType, string? currency, MicroExportDecision microExport, EInvoiceRecipientDecision recipient)
    {
        if (Refusal(invoiceType, currency, microExport) is { } refusal) return refusal;
        if (recipient.Refusal is { } recipientRefusal) return recipientRefusal;
        return string.Equals(invoiceType, recipient.InvoiceType, StringComparison.Ordinal) ? null : EInvoiceTaxpayerChanged;
    }

    public const string LineVatRateUnknownCode = "ORDER_LINE_VAT_RATE_UNKNOWN";

    /// <summary>The refusal without the marketplace's name, for a stored validation code.</summary>
    public static readonly InvoiceIssueRefusal LineVatRateUnknown = LineVatRateUnknownFor(null);

    public static InvoiceIssueRefusal LineVatRateUnknownFor(string? platformCode) => new(LineVatRateUnknownCode,
        $"{PlatformName(platformCode)} siparişin en az bir ürün satırında KDV oranını bildirmedi ve satırın ürün kartında da KDV oranı yok (KDV Oranı Bilinmiyor). KDV oranı bilinmeyen satırla fatura kesilmez; ürün kartına KDV oranını girip önizlemeyi yeniden açın ya da faturayı E-Faturam portalında doğru KDV ile düzenleyip siparişe manuel belge olarak ekleyin.");

    // Owner, 26 Dec 2026 ("Dursun, bana sor"): the marketplace reported a VAT rate and the panel holds another one for the line
    // (stored on the order line, or on its product card). Nothing is issued until he picks one of them in the preview
    // (InvoiceVatRateConflictPolicy); none is ever picked for him.
    public const string LineVatRateConflictCode = "ORDER_LINE_VAT_RATE_CONFLICT";

    /// <summary>The refusal without the marketplace's name, for a stored validation code.</summary>
    public static readonly InvoiceIssueRefusal LineVatRateConflict = LineVatRateConflictFor(null);

    public static InvoiceIssueRefusal LineVatRateConflictFor(string? platformCode) => new(LineVatRateConflictCode,
        $"{PlatformName(platformCode)} siparişin en az bir ürün satırında paneldekinden farklı bir KDV oranı bildirdi (KDV Oranı Uyuşmuyor). "
        + "Fatura kesilmedi; fatura önizlemesini aç ve hangi oranla kesileceğini seç.");

    /// <summary>What the preview says beside the question itself.</summary>
    public const string LineVatRateChoiceNeeded = "Fatura, sen KDV oranını seçene kadar bekler.";

    // A package of the order holds a product line the marketplace listed but the panel could not read
    // (ShipmentPackage.UnreadableLineCount): its lines and amounts are incomplete, so no invoice is drafted, approved or
    // issued until a later read fills the line in. The line is never guessed.
    public const string OrderLineUnreadableCode = "ORDER_LINE_UNREADABLE";

    /// <summary>The refusal without the marketplace's name, for a stored validation code.</summary>
    public static readonly InvoiceIssueRefusal OrderLineUnreadable = OrderLineUnreadableFor(null);

    public static InvoiceIssueRefusal OrderLineUnreadableFor(string? platformCode) => new(OrderLineUnreadableCode,
        $"{PlatformName(platformCode)} siparişin bir paketinde en az bir ürün satırı okunamadı (Okunamayan Ürün Satırı). Satırları eksik siparişe yanlış tutarla fatura kesilmez; sipariş pazaryerinden yeniden okunuyor, satır gelince önizlemeyi yeniden açın. Satır gelmezse faturayı E-Faturam portalında düzenleyip siparişe manuel belge olarak ekleyin.");

    // The last check right before the provider request (InvoicePreIssueCheck) found the order changed since the owner's
    // approval: nothing was issued and the invoice waits for a new approval.
    public const string PreIssueChangedCode = "INVOICE_PRE_ISSUE_ORDER_CHANGED";

    // The same check found the receiver or the amounts changed on an invoice whose earlier send has no certain result: a new approval alone
    // cannot draft it again (it might be a second invoice), so the text names the owner's "Sağlayıcıda Fatura Yok" first.
    public const string PreIssueReceiverUncertainCode = "INVOICE_PRE_ISSUE_RECEIVER_UNCERTAIN";

    public const string PreIssueUncertainWayOut = "Önceki gönderimin sonucu kesinleşmediği için panel bu faturayı kendiliğinden yeni bilgilerle kesmez, eski bilgilerle de göndermedi. "
        + "Fatura İncelenecekler'de bekliyor. E-Faturam portalında arayın; fatura yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder”i seçin, fatura yeni bilgilerle onayınıza gelir.";

    // Every unit of the order was returned (InvoiceSaleReturnPolicy, owner's rule of 6 Nov 2026): no sale invoice is
    // drafted, approved or issued for it, and no return invoice either.
    public static readonly InvoiceIssueRefusal OrderFullyReturned = new(InvoiceSaleReturnPolicy.FullyReturnedCode, InvoiceSaleReturnPolicy.FullyReturnedMessage);

    // Cancelled or returned units must leave totals that still hold them and carry a discount the lines do not explain:
    // the kept amount cannot be verified, so nothing is issued (review 1 Dec 2026, InvoiceSaleReturnPolicy.IsAmbiguous).
    public static readonly InvoiceIssueRefusal DiscountNotAllocatable = new(InvoiceSaleReturnPolicy.DiscountNotAllocatableCode, InvoiceSaleReturnPolicy.DiscountNotAllocatableMessage);

    // Every line of the order was cancelled (InvoiceNoInvoiceDuePolicy, owner's rule of 1 Dec 2026): nothing is left to invoice.
    public static readonly InvoiceIssueRefusal OrderFullyCancelled = new(InvoiceNoInvoiceDuePolicy.CancelledCode, InvoiceNoInvoiceDuePolicy.CancelledMessage);

    // Every package was cancelled (owner's rule of 23 Dec 2026): never invoiced, the acknowledgement does not open it.
    public static readonly InvoiceIssueRefusal OrderCancelledForGood = new(InvoiceNoInvoiceDuePolicy.CancelledCode, InvoiceNoInvoiceDuePolicy.CancelledForGoodMessage);

    /// <summary>
    /// The VAT rate an invoice line takes: the marketplace's own rate when it reported one, else the product card's
    /// (KDV Oranı on the line's product); null when neither is known, and the invoice is then stopped. Never 0 by default.
    /// A card rate outside the rates the panel takes (BulkProductFields.VatRates: 0, 1, 8, 10, 20), such as 0.1 from a
    /// percent cell or 18, is not known either: the invoice stops instead of going out with it (scan 25 Nov 2026, A-10).
    /// Null as well when the reported rate is not the panel's (<see cref="IsLineVatRateConflicting"/>): the owner picks.
    /// </summary>
    public static decimal? ResolveLineVatRate(string? platformCode, string? lineSourceSnapshotJson, decimal storedLineVatRate, decimal? productCardVatRate) =>
        IsLineVatRateUnknown(platformCode, lineSourceSnapshotJson) ? KnownCardRate(productCardVatRate)
            : IsLineVatRateConflicting(platformCode, lineSourceSnapshotJson, storedLineVatRate, productCardVatRate) ? null
            : storedLineVatRate;

    /// <summary>
    /// True when the marketplace reported a rate for the line and the panel holds another: the one stored on the line, or the
    /// product card's. An empty card rate is no other rate, nor is one the panel does not take (0.1, an old 18): it is
    /// unknown wherever a rate is needed, so it neither stops the invoice nor is offered to pick.
    /// </summary>
    public static bool IsLineVatRateConflicting(string? platformCode, string? lineSourceSnapshotJson, decimal storedLineVatRate, decimal? productCardVatRate) =>
        ReportedLineVatRate(platformCode, lineSourceSnapshotJson) is { } reported
        && (reported != storedLineVatRate || KnownCardRate(productCardVatRate) is { } cardRate && cardRate != reported);

    /// <summary>The question for the owner about a line whose rates conflict; null when they do not.</summary>
    public static InvoiceVatRateConflict? LineVatRateConflictOf(string? platformCode, OrderLine line, decimal? productCardVatRate) =>
        IsLineVatRateConflicting(platformCode, line.SourceSnapshotJson, line.VatRate, productCardVatRate)
            ? new(line.Id, line.TitleSnapshot, line.Sku, ReportedLineVatRate(platformCode, line.SourceSnapshotJson)!.Value, line.VatRate, KnownCardRate(productCardVatRate))
            : null;

    private static decimal? KnownCardRate(decimal? productCardVatRate) =>
        productCardVatRate is { } cardRate && BulkProductFields.VatRates.Contains(cardRate) ? cardRate : null;

    private static string PlatformName(string? platformCode) => MarketplaceDisplayNames.Of(platformCode, "Pazaryeri");

    // Where each marketplace reports a line's VAT rate inside the raw line JSON the order line keeps (alternatives,
    // each a property path). A step that meets a list (Shopify's taxLines) needs every item of a non-empty list to
    // report the rest of the path, and their rates add up. Read: how the platform's mapper reads a rate written as text.
    // Percent: what makes the reported number a percentage (Shopify reports a fraction, 0.2).
    private static (string[][] Paths, Func<string?, decimal?> Read, decimal Percent)? VatRateSource(string? platformCode) => platformCode switch
    {
        PlatformCodes.Trendyol or PlatformCodes.N11 => ([["vatRate"]], RemoteNumberText.DotDecimal, 1m),
        PlatformCodes.Hepsiburada => ([["vatRate"], ["VatRate"]], text => RemoteNumberText.DotDecimal(text) ?? RemoteNumberText.TurkishMoney(text), 1m),
        PlatformCodes.Pazarama => ([["product", "vatRate"]], RemoteNumberText.DotDecimal, 1m),
        PlatformCodes.PttAvm => ([["KdvOrani"]], RemoteNumberText.DotDecimal, 1m),
        PlatformCodes.Shopify => ([["taxLines", "rate"]], RemoteNumberText.PlainDecimal, 100m),
        _ => null
    };

    /// <summary>
    /// True when the marketplace did not report the line's VAT rate. Order lines keep their raw JSON; a line whose
    /// JSON has no rate its mapper can read (RemoteNumberText: "20,00" as text is none) was kept with an inferred rate (Trendyol, G30), with 0, or with the rate an earlier
    /// read reported (T-2), none of which may reach a fiscal invoice. A line without a raw snapshot, with an empty one
    /// or with one that cannot be read says nothing about its rate either: unknown too. A Shopify line reports its rate
    /// in the taxLines list: an empty list or a tax line without a numeric rate is unknown as well.
    /// </summary>
    public static bool IsLineVatRateUnknown(string? platformCode, string? lineSourceSnapshotJson) =>
        VatRateSource(platformCode) is not null && ReportedLineVatRate(platformCode, lineSourceSnapshotJson) is null;

    /// <summary>The percentage the line's raw JSON reports, at the four decimals an order line stores; null when it reports none.</summary>
    public static decimal? ReportedLineVatRate(string? platformCode, string? lineSourceSnapshotJson)
    {
        if (VatRateSource(platformCode) is not { } source || string.IsNullOrWhiteSpace(lineSourceSnapshotJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(lineSourceSnapshotJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return source.Paths.Select(path => ReportedRate(source.Read, root, path)).FirstOrDefault(rate => rate is not null) is { } reported
                ? Math.Round(reported * source.Percent, 4, MidpointRounding.AwayFromZero)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static decimal? ReportedRate(Func<string?, decimal?> read, JsonElement element, string[] path, int step = 0)
    {
        var vatRate = element;
        for (var index = step; index < path.Length; index++)
        {
            if (vatRate.ValueKind == JsonValueKind.Array)
            {
                var next = index;
                var rates = vatRate.EnumerateArray().Select(item => ReportedRate(read, item, path, next)).ToList();
                return rates.Count > 0 && rates.All(rate => rate is not null) ? rates.Sum() : null;
            }
            if (vatRate.ValueKind != JsonValueKind.Object || !vatRate.TryGetProperty(path[index], out vatRate)) return null;
        }
        return vatRate.ValueKind switch
        {
            JsonValueKind.Number => vatRate.TryGetDecimal(out var number) ? number : null,
            JsonValueKind.String => read(vatRate.GetString()),
            _ => null
        };
    }

    private static readonly System.Text.RegularExpressions.Regex GibInvoiceNumberPattern = new(@"^[A-Za-z0-9]{3}\d{13}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The GİB invoice number format (three letters/digits and thirteen digits) Trendyol accepts with a link.</summary>
    public static bool IsGibInvoiceNumber(string? invoiceNumber) => invoiceNumber is not null && GibInvoiceNumberPattern.IsMatch(invoiceNumber.Trim());

    private static bool IsTurkishLira(string? currency) => string.Equals(currency?.Trim(), "TRY", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The package needs Trendyol's micro-export invoice fields (a GİB-format number and the date) on delivery: a micro
    /// export, and also an order whose kind is unknown (the stricter form is kept rather than guessing domestic).
    /// </summary>
    public static bool NeedsMicroExportInvoiceFields(MicroExportDecision microExport) => microExport.State != MicroExportState.Domestic;

    /// <summary>Turkish text for the validation codes an operator sees after a failed check.</summary>
    public static string DescribeValidationCode(string? code) => code switch
    {
        EInvoiceRecipientCode => EInvoiceRecipient.Message,
        EInvoiceRecipientReviewCode => EInvoiceRecipientReview.Message,
        EInvoiceTargetAliasUnresolvedCode => EInvoiceTargetAliasUnresolved.Message,
        EInvoiceTaxpayerConflictCode => EInvoiceTaxpayerConflict.Message,
        EInvoiceTaxpayerChangedCode => EInvoiceTaxpayerChanged.Message,
        RecipientKindUnknownCode => RecipientKindUnknown.Message,
        RecipientPlaceholderForCorporateCode => RecipientPlaceholderForCorporate.Message,
        RecipientCountryUnknownCode => RecipientCountryUnknown.Message,
        ExportFlowRequiredCode => ExportFlowRequired.Message,
        MicroExportUnknownCode => MicroExportUnknown.Message,
        AdjustmentFlowUnavailableCode => AdjustmentFlowUnavailable.Message,
        LineVatRateUnknownCode => LineVatRateUnknown.Message,
        LineVatRateConflictCode => LineVatRateConflict.Message,
        OrderLineUnreadableCode => OrderLineUnreadable.Message,
        InvoiceSaleReturnPolicy.FullyReturnedCode => OrderFullyReturned.Message,
        InvoiceNoInvoiceDuePolicy.CancelledCode => InvoiceNoInvoiceDuePolicy.CancelledReason,
        InvoiceSaleReturnPolicy.DiscountNotAllocatableCode => DiscountNotAllocatable.Message,
        PreIssueChangedCode =>
            "Fatura kesilmeden hemen önceki son kontrolde sipariş onaydan sonra değişmiş bulundu (iptal, iade, teslim edilemeyen veya ödemesi beklenen paket, tutar ya da alıcı bilgisi). Fatura kesilmedi; güncel önizlemeyi açıp yeniden onaylayın.",
        PreIssueReceiverUncertainCode =>
            "Faturanın alıcısı ya da tutarı onaydan sonra değişti. " + PreIssueUncertainWayOut,
        RecipientTaxIdInvalidCode => "Alıcının vergi numarası veya T.C. kimlik numarası geçersiz (kontrol hanesi tutmuyor). Sipariş bilgisini pazaryerinde düzeltip yeniden eşitleyin.",
        "INVOICE_LINES_INVALID" => "Faturada ürün satırı yok ya da bir satırın adedi veya tutarı geçersiz; fatura kesilmedi. Siparişin ürün satırlarını kontrol edin.",
        "INVOICE_TOTAL_MISMATCH" => "Fatura satırlarının toplamı ya da KDV'siz tutar ile KDV'nin toplamı faturanın ödenecek tutarını vermiyor; fatura kesilmedi. Siparişin tutarlarını kontrol edin.",
        "FISCAL_CALCULATION_AUTHORITY_REQUIRED" => "Bir ürün satırının birimi belli değil ya da KDV'li bir satırın KDV tutarı geçersiz; fatura kesilmedi. Siparişin ürün satırlarını kontrol edin.",
        "INVOICE_ZERO_RATE_VAT_INVALID" => "KDV oranı %0 olan bir satırda KDV tutarı var; fatura kesilmedi. Siparişin ürün satırlarını kontrol edin.",
        "INVOICE_NOTE_MISMATCH" => "Faturanın yazıyla tutar notu ödenecek tutarla uyuşmuyor; fatura kesilmedi.",
        "ACTIVE_CONNECTION_REQUIRED" => "Faturayı kesecek E-Faturam bağlantısı bulunamadı; fatura kesilmedi. Bağlantıyı Entegrasyonlar ekranından kontrol edin.",
        "FISCAL_POLICY_UNAPPROVED" => "Fatura politikasının yuvarlama, vade ya da düzeltme kuralı onaylı değil; fatura kesilmedi.",
        "INVOICE_TYPE_INVALID" => "Faturanın türü e-Fatura ya da e-Arşiv değil; fatura kesilmedi.",
        "INVOICE_PARTY_SNAPSHOT_INVALID" => "Faturadaki alıcı bilgileri okunamadı; fatura kesilmedi.",
        "INVOICE_DELIVERY_PACKAGE_SNAPSHOT_INVALID" => "e-Arşiv faturaya yazılacak gönderim tarihi okunamadı; fatura kesilmedi.",
        "EFATURAM_INTERNET_SALE_PACKAGE_REQUIRED" => "e-Arşiv faturaya yazılacak kargo bilgisi için siparişin paketi bulunamadı; fatura kesilmedi.",
        "EFATURAM_CARRIER_CATALOG_MISS" => "Siparişin kargo firmasının fatura bilgisi panelde tanımlı değil; fatura kesilmedi.",
        null or "" => "Fatura doğrulanamadı.",
        _ => $"Fatura doğrulanamadı; fatura kesilmedi ({code})."
    };
}
