using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a sale-status job (SaleStatusJobService) tells the owner when it ends, and the small rules the job and its report both read.
internal static class SaleStatusJobReport
{
    // The job as its report reads it: the marketplace, its name, the direction and the units as they ended.
    internal sealed record Scope(SaleStatusPlatform Platform, string Name, bool Close, IReadOnlyList<SaleStatusUnit> Units)
    {
        public string Verb => Close ? "satışa kapatma" : "satışa açma";
        public string Code(string suffix) => $"{Platform.Code}_SALE_STATUS_{suffix}";
    }

    internal static bool Asked(SaleStatusUnit unit) => unit.Accepted.Count + unit.Uncertain.Count > 0;

    internal static IEnumerable<string> AskedCodes(SaleStatusUnit unit) => unit.Accepted.Concat(unit.Uncertain.Select(item => item.Code)).Distinct(StringComparer.OrdinalIgnoreCase);

    // An earlier read named the unit as asked, or found that its list says nothing of the state: not read again.
    internal static bool Settled(SaleStatusUnit unit) => unit.ReadBack is PanelSaleRequests.Confirmed or PanelSaleRequests.Unreported;

    // Null: the list did not name the product (or could not be read), which says nothing.
    internal static string? OutcomeOf(ListingVerificationService.SaleStateAnswer? answer, bool close) =>
        answer is not { Listed: true } ? null
        : answer.State is null ? PanelSaleRequests.Unreported
        : answer.State == PanelSaleRequests.Of(close) ? PanelSaleRequests.Confirmed : PanelSaleRequests.Different;

    // A whole-family product is read as one; a marketplace that lists each barcode's own state (Trendyol) has every asked barcode
    // read; one read of a Pazarama card names one of its barcodes, so it proves nothing about the others.
    internal static bool SpeaksForAll(SaleStatusPlatform platform, SaleStatusUnit unit) => platform.WholeFamily || platform.ReportsSaleState || unit.Codes.Count == 1;

    // Where a price and stock send opens a listing by itself (SaleStatusPlatform.StockSendOpens) and an opening's owed stock already
    // went (StockJobId), the listing may be on sale whatever became of the call: its brought-back offers stay and the owner is told.
    internal static bool StockMayHaveOpened(SaleStatusPlatform platform, bool close, SaleStatusUnit unit) => !close && platform.StockSendOpens && unit.StockJobId is not null;

    internal static string StockMayHaveOpenedNote(string name) => $"{name} listingi stok gönderimiyle açılmış olabilir, stok gönderimi sürüyor";

    // The marketplace's own words after a semicolon, one sentence with what it explains (no " · ", owner 18 Dec 2026).
    internal static string Reason(string? message) => string.IsNullOrWhiteSpace(message) ? "" : $"; nedeni: {message.Trim().TrimEnd('.')}";

    internal static JobExecutionResult Finish(Scope state)
    {
        var units = state.Units;
        var refused = units.Where(unit => unit.Refused.Count > 0).ToList();
        var unclear = units.Where(unit => unit.Uncertain.Count > 0 && !(unit.ReadBack == PanelSaleRequests.Confirmed && SpeaksForAll(state.Platform, unit))).ToList();
        var different = units.Where(unit => unit.ReadBack == PanelSaleRequests.Different && !unclear.Contains(unit)).ToList();
        var notSent = units.Count(unit => unit.Result == SaleStatusUnitResults.NotSent && unit.Message is null);
        var unfed = units.Where(unit => unit.Result == SaleStatusUnitResults.NotSent && unit.Message is not null && !unit.StockStillGoing).ToList();
        var stillGoing = units.Where(unit => unit.Result == SaleStatusUnitResults.NotSent && unit.StockStillGoing).ToList();
        var stock = units.Where(unit => unit.StockNote is not null).ToList();
        var shownOpen = units.Where(unit => unit.OpenAfterRefusal is { Count: > 0 }).ToList();
        var unread = units.Where(unit => unit.Recheck is { Count: > 0 }).ToList();
        var parts = new List<string>();
        if (different.Count > 0)
            parts.Add($"{state.Name} isteği kabul etti ama {different.Count} ürünü hâlâ {(state.Close ? "satışta" : "satışa kapalı")} gösteriyor: {Labels(different)}"
                + (state.Close && state.Platform.StockSendOpens ? $"; fiyat ve stok gönderimi duraklatılmış kaldı, çünkü gönderim listingi kendiliğinden açardı, {state.Name} panelinden kontrol edin" : "") + ".");
        if (unclear.Count > 0) parts.Add($"{unclear.Count} ürünün {state.Verb} sonucu belirsiz, yeniden gönderilmedi: {Labels(unclear)}. {state.Name} panelinden kontrol edin.");
        if (notSent > 0)
            parts.Add($"{state.Name} arka arkaya cevap vermediği için kalan {notSent} ürün gönderilmedi"
                + (units.Any(unit => unit.Result == SaleStatusUnitResults.NotSent && unit.Message is null && StockMayHaveOpened(state.Platform, state.Close, unit)) ? $"; {StockMayHaveOpenedNote(state.Name)}" : "") + ".");
        if (refused.Count > 0) parts.Add($"{state.Name} {refused.Count} ürün için {state.Verb} isteğini reddetti: {Labels(refused)}{Reason(refused[0].Message)}.");
        if (shownOpen.Count > 0)
            parts.Add($"{state.Name} açmayı reddettiği {shownOpen.Count} ürünü yine de satışta gösteriyor (önce giden fiyat ve stok açmış olabilir); fiyat ve stok gönderimi sürüyor: {Labels(shownOpen)}.");
        if (unread.Count > 0)
            parts.Add($"Açılması reddedilen {unread.Count} ürünün listedeki durumu okunamadı; fiyat ve stok gönderimi sürüyor, {state.Name} panelinden kontrol edin: {Labels(unread)}.");
        if (unfed.Count > 0) parts.Add($"{unfed.Count} ürün açılmadı, çünkü önce gitmesi gereken fiyat ve stoğu gönderilemedi: {Labels(unfed)}{Reason(unfed[0].Message)}.");
        if (stillGoing.Count > 0)
            parts.Add($"{stillGoing.Count} ürünün fiyat ve stok gönderimi dört saatte bitmedi, hâlâ sürüyor; {state.Name} listingi bu gönderimle kendiliğinden açılabilir: {Labels(stillGoing)}.");
        if (stock.Count > 0) parts.Add($"{stock.Count} ürün için istek kabul edildi ama fiyat ve stoğu gönderilemedi: {Labels(stock)}{Reason(stock[0].StockNote)}.");
        var text = string.Join(" ", parts);
        if (unclear.Count > 0 || notSent > 0) return JobExecutionResult.ManualReview(state.Code("RESULT_UNKNOWN"), text);
        if (different.Count > 0) return JobExecutionResult.ManualReview(state.Code("NOT_APPLIED"), text);
        if (refused.Count > 0) return JobExecutionResult.Blocked(state.Code(units.Any(unit => unit.Accepted.Count > 0) ? "PARTIAL_FAILURE" : "REJECTED"), text);
        if (stock.Count + unfed.Count + stillGoing.Count > 0) return JobExecutionResult.ManualReview(state.Code("STOCK_NOT_SENT"), text);
        return Quiet(state);
    }

    // Nothing went wrong: what is left to say is why the panel cannot vouch for the result itself.
    private static JobExecutionResult Quiet(Scope state)
    {
        var asked = state.Units.Where(Asked).ToList();
        if (asked.Count == 0) return JobExecutionResult.SuccessWithNote("SALE_STATUS_SUPERSEDED", "Aynı ürünler için daha yeni bir istek var; bu istek gönderilmedi.");
        if (asked.Any(unit => unit.ReadBack == PanelSaleRequests.Unreported))
            return JobExecutionResult.SuccessWithNote(state.Code("UNCONFIRMED"), $"{state.Name} isteği kabul etti. {state.Name} ürün listesinde satış durumunu bildirmediği için panel sonucu doğrulayamadı.");
        return asked.Any(unit => unit.ReadBack is null)
            ? JobExecutionResult.SuccessWithNote(state.Code("UNCONFIRMED"), $"{state.Name} isteği kabul etti ama ürünün yeni durumu okunamadı; gece kontrolünden sonra görünecek.")
            : JobExecutionResult.Success();
    }

    private static string Labels(IReadOnlyCollection<SaleStatusUnit> units)
    {
        var labels = units.Select(unit => unit.Label).Distinct(StringComparer.Ordinal).ToList();
        return string.Join(", ", labels.Take(5)) + (labels.Count > 5 ? $" ve {labels.Count - 5} ürün daha" : "");
    }
}
