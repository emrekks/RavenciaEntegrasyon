using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The shop's own work that waits on another screen of its panel: what a marketplace refused, a stock that differs there, an invoice to look at. Its people
// alone are told of it, beside the Sorunlar list (OperationalProblemService.ElsewhereAsync); the Admin Paneli has no line of it (owner, 1 Jan 2027).
public static class ShopWorkKinds
{
    // The marketplace refused what was sent; both price and stock of the same sizes are one line.
    public const string PriceRejected = "PRICE_REJECTED";
    public const string StockRejected = "STOCK_REJECTED";
    public const string PriceStockRejected = "PRICE_STOCK_REJECTED";
    public const string StockDifference = "STOCK_DIFFERENCE";
    public const string InvoiceProblem = "INVOICE_PROBLEM";
}

internal static class ShopWork
{
    // As far back as the dashboard's matrix looks: a refusal or a difference older than this is no news of today.
    internal static readonly TimeSpan Window = DashboardIntegrationMatrix.Window;

    internal sealed record RejectionRow(Guid Id, Guid ConnectionId, string PlatformCode, Guid VariantId, DateTimeOffset At, bool Stock, bool Price);
    private sealed record DifferenceRow(Guid ConnectionId, DateTimeOffset ReadAt, IReadOnlyList<Guid> Variants);
    // ToCorrect: each of them was issued and its order cancelled or returned since.
    private sealed record InvoiceRow(Guid ConnectionId, int Count, DateTimeOffset First, bool ToCorrect);

    internal static async Task<IReadOnlyList<ProblemElsewhereView>> ReadAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stores = await StoresAsync(db, tenantId, cancellationToken);
        var ids = stores.Select(store => store.Id).ToArray();
        var rejections = await RejectionsAsync(db, tenantId, ids, now, cancellationToken);
        var differences = await DifferencesAsync(db, tenantId, ids, now, cancellationToken);
        var invoices = await InvoicesAsync(db, tenantId, now, cancellationToken);
        var found = new List<ProblemElsewhereView>();
        foreach (var (id, platform) in stores)
        {
            var name = MarketplaceDisplayNames.Of(platform, "Pazaryeri");
            void Add(string kind, int count, DateTimeOffset since, string title, string href) => found.Add(new(kind, id, platform, $"{name}: {count} {title}", count, since, href));
            void Refused(string kind, IReadOnlyCollection<Guid> sizes, IEnumerable<RejectionRow> rows, string title)
            {
                if (sizes.Count > 0) Add(kind, sizes.Count, rows.Min(row => row.At), title, $"/jobs?sekme=loglar&kayit=gonderimler&ret={kind}&magaza={id:D}");
            }
            var refused = rejections.Where(row => row.ConnectionId == id).ToList();
            var stock = refused.Where(row => row.Stock).Select(row => row.VariantId).ToHashSet();
            var price = refused.Where(row => row.Price).Select(row => row.VariantId).ToHashSet();
            if (stock.Count > 0 && stock.SetEquals(price)) Refused(ShopWorkKinds.PriceStockRejected, stock, refused, "Fiyat ve Stok Reddedildi");
            else
            {
                Refused(ShopWorkKinds.PriceRejected, price, refused.Where(row => row.Price), "Fiyat Reddedildi");
                Refused(ShopWorkKinds.StockRejected, stock, refused.Where(row => row.Stock), "Stok Reddedildi");
            }
            // A size whose new stock was refused differs because of that.
            if (differences.FirstOrDefault(row => row.ConnectionId == id) is { } difference && difference.Variants.Count(variant => !stock.Contains(variant)) is > 0 and var different)
                Add(ShopWorkKinds.StockDifference, different, difference.ReadAt, "Bedende Stok Farkı", "/jobs?sekme=pazaryeri-karsilastirma");
            if (invoices.FirstOrDefault(row => row.ConnectionId == id) is { } waiting)
                Add(ShopWorkKinds.InvoiceProblem, waiting.Count, waiting.First, waiting.ToCorrect ? "Fatura Düzeltme Bekliyor" : "Faturada Sorun", $"/invoices?tab=REVIEW&platforms={platform}");
        }
        return [.. found.OrderBy(line => Array.IndexOf(Order, line.Kind)).ThenBy(line => line.PlatformCode, StringComparer.Ordinal).ThenBy(line => line.Since)];
    }

    private static readonly string[] Order = [ShopWorkKinds.PriceStockRejected, ShopWorkKinds.PriceRejected, ShopWorkKinds.StockRejected, ShopWorkKinds.StockDifference, ShopWorkKinds.InvoiceProblem];

    private static async Task<List<(Guid Id, string PlatformCode)>> StoresAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        [.. (await db.PlatformConnections.AsNoTracking().Where(row => row.TenantId == tenantId).Select(row => new { row.Id, row.PlatformCode, row.Status }).ToListAsync(cancellationToken))
            .Where(row => OrderReadStallPolicy.MarketplacePlatforms.Contains(row.PlatformCode) && ConnectionStatus.IsOperational(row.Status)).Select(row => (row.Id, row.PlatformCode))];

    // What one line counts, by the ids of the send log's lines: the newest refusal of each size. kind: ShopWorkKinds.StockRejected or
    // PriceRejected for that value alone, anything else for both.
    internal static async Task<Guid[]> StandingRefusalsAsync(AppDbContext db, Guid tenantId, string kind, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stores = (await StoresAsync(db, tenantId, cancellationToken)).Select(store => store.Id).ToArray();
        return [.. (await RejectionsAsync(db, tenantId, stores, now, cancellationToken))
            .Where(row => kind switch { ShopWorkKinds.StockRejected => row.Stock, ShopWorkKinds.PriceRejected => row.Price, _ => true })
            .GroupBy(row => (row.ConnectionId, row.VariantId)).Select(size => size.OrderByDescending(row => row.At).ThenByDescending(row => row.Id).First().Id)];
    }

    // The sizes of PriceStockRefusals, less the lines of a send the workspace marked as seen in İşlem Takibi (the mark that takes the send itself off its
    // counters). A size the panel has no longer, or whose listing is already an open record of the Sorunlar list, seen or not, is left out, and so is one the
    // refusal says nothing of any more (PriceStockRefusals.StandingAsync).
    private static async Task<IReadOnlyList<RejectionRow>> RejectionsAsync(AppDbContext db, Guid tenantId, Guid[] stores, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (stores.Length == 0) return [];
        var since = now - Window;
        var seen = db.IntegrationJobs.AsNoTracking().Where(SeenMarks.Expand((IntegrationJob job) => SeenMarks.JobSeen(db, job)));
        var lines = db.PriceStockSendLogs.AsNoTracking().Where(line => line.TenantId == tenantId && stores.Contains(line.ConnectionId) && line.CreatedAt >= since
            && db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.Id == line.VariantId) && !seen.Any(job => job.TenantId == tenantId && job.Id == line.JobId));
        var stock = await PriceStockRefusals.OfStock(db, lines).Select(line => new RejectionRow(line.Id, line.ConnectionId, line.PlatformCode, line.VariantId, line.CreatedAt, true, false))
            .ToListAsync(cancellationToken);
        var price = await PriceStockRefusals.OfPrice(db, lines).Select(line => new RejectionRow(line.Id, line.ConnectionId, line.PlatformCode, line.VariantId, line.CreatedAt, false, true))
            .ToListAsync(cancellationToken);
        var rows = stock.Concat(price).ToList();
        if (rows.Count == 0) return [];
        var perVariant = OperationalProblems.VariantKinds;
        var listed = (await OperationalProblems.Records(db, tenantId).Where(issue => issue.Status != IssueStatus.Resolved && perVariant.Contains(issue.Kind) && issue.ConnectionId != null && issue.Subject != null)
                .Select(issue => new { issue.ConnectionId, issue.Subject }).ToListAsync(cancellationToken))
            .Where(issue => Guid.TryParse(issue.Subject, out _)).Select(issue => (issue.ConnectionId!.Value, Guid.Parse(issue.Subject!))).ToHashSet();
        return await PriceStockRefusals.StandingAsync(db, tenantId, [.. rows.Where(row => !listed.Contains((row.ConnectionId, row.VariantId)))], cancellationToken);
    }

    // The sizes whose stock differed when the whole store was last read, less those sent since or on their way now. Of a read whose rows are gone
    // (RowsPurgedAt) nothing is told.
    private static async Task<IReadOnlyList<DifferenceRow>> DifferencesAsync(AppDbContext db, Guid tenantId, Guid[] stores, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (stores.Length == 0) return [];
        var since = now - Window;
        var runs = await db.MarketplaceComparisonRuns.AsNoTracking()
            .Where(run => run.TenantId == tenantId && stores.Contains(run.ConnectionId) && run.Scope == MarketplaceComparisonPolicy.ScopeAll && run.Status == MarketplaceComparisonStatuses.Completed
                && (run.Error == null || run.Error == "") && run.CompletedAt >= since && ("," + run.Fields + ",").Contains("," + MarketplaceComparisonFields.Stock + ","))
            .GroupBy(run => run.ConnectionId).Select(group => group.OrderByDescending(run => run.CompletedAt).Select(run => new { run.Id, run.ConnectionId, run.CompletedAt, run.RowsPurgedAt }).First())
            .ToListAsync(cancellationToken);
        var differences = new List<DifferenceRow>();
        string[] sent = [.. OpenJobFailures.TakenResults, PriceStockSendResults.Submitted];
        JobStatus[] open = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];
        foreach (var run in runs)
        {
            if (run.CompletedAt is not { } readAt || run.RowsPurgedAt is not null) continue;
            var variants = await db.MarketplaceComparisonRows.AsNoTracking()
                .Where(row => row.TenantId == tenantId && row.RunId == run.Id && row.Outcome == MarketplaceComparisonOutcomes.Different && row.DifferingFields != null
                    && row.DifferingFields.Contains("," + MarketplaceComparisonFields.Stock + ",") && row.VariantId != null
                    && !db.OfferWriteStates.Any(state => state.TenantId == tenantId && state.ConnectionId == run.ConnectionId && state.VariantId == row.VariantId && (state.StockConfirmedAt > readAt
                        || state.StockInFlightJobId != null && db.IntegrationJobs.Any(job => job.TenantId == tenantId && job.Id == state.StockInFlightJobId && open.Contains(job.Status))))
                    && !db.PriceStockSendLogs.Any(line => line.TenantId == tenantId && line.ConnectionId == run.ConnectionId && line.VariantId == row.VariantId && line.CreatedAt > readAt && line.NewQuantity != null
                        && sent.Contains(line.Result)))
                .Select(row => row.VariantId!.Value).Distinct().ToListAsync(cancellationToken);
            if (variants.Count > 0) differences.Add(new(run.ConnectionId, readAt, variants));
        }
        return differences;
    }

    // The invoices the workspace's Faturalar calls a problem and nobody marked as settled there, by its own reader: which orders need no invoice, what a mark
    // holds for and which packages are listed is one rule (InvoiceWorkspaceReader.OpenProblemsAsync). The statuses only spare it the invoices without one.
    private static async Task<IReadOnlyList<InvoiceRow>> InvoicesAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        InvoiceStatus[] doubtful = [InvoiceStatus.ValidationFailed, InvoiceStatus.Submitting, InvoiceStatus.UnknownResult, InvoiceStatus.Accepted, InvoiceStatus.Rejected, InvoiceStatus.MarketplacePending,
            InvoiceStatus.MarketplaceFailed, InvoiceStatus.AdjustmentRequired, InvoiceStatus.ManualReview];
        var problems = (await db.Invoices.AsNoTracking()
                .Where(invoice => invoice.TenantId == tenantId && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null && doubtful.Contains(invoice.Status))
                .Select(invoice => new { invoice.Id, invoice.OrderId, invoice.PackageId, invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt, invoice.UpdatedAt })
                .ToListAsync(cancellationToken))
            .Where(invoice => InvoiceProblemNotices.StateOf(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt) is not null)
            .ToDictionary(invoice => invoice.Id);
        if (problems.Count == 0) return [];
        var packages = problems.Values.Where(invoice => invoice.PackageId is not null).Select(invoice => invoice.PackageId!.Value).ToArray();
        // An invoice of the whole order stands on each of its packages.
        var orders = problems.Values.Where(invoice => invoice.PackageId is null).Select(invoice => invoice.OrderId).ToArray();
        var listed = await db.ShipmentPackages.AsNoTracking().Where(package => package.TenantId == tenantId && (packages.Contains(package.Id) || orders.Contains(package.OrderId))).Select(package => package.Id).ToListAsync(cancellationToken);
        return [.. (await new InvoiceWorkspaceReader(db, TimeProvider.System).OpenProblemsAsync(tenantId, listed, now, cancellationToken))
            .Where(row => problems.ContainsKey(row.Invoice!.Id)).DistinctBy(row => row.Invoice!.Id).GroupBy(row => row.Package.ConnectionId)
            .Select(group => new InvoiceRow(group.Key, group.Count(), group.Min(row => problems[row.Invoice!.Id].UpdatedAt), group.All(row => row.Invoice!.Status == InvoiceStatus.AdjustmentRequired)))];
    }
}
