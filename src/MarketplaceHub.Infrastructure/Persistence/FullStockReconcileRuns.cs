using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Stok ve Fiyat Kontrolü" (FullStockReconcilePolicy): what a run of a connection would send (the plan, shared by the
// confirmation, the Excel list and the run itself, so the numbers shown are the ones sent), who may run one, the start of a
// run and its bell notices. The plan is built by the normal composer for every active offer of the connection on a
// non-draft card, with the stock marks bypassed (resendVariantIds) and the price held as in "Stok ve Fiyatı Yeniden Gönder".
internal static class FullStockReconcileRuns
{
    internal static readonly string[] Platforms = [.. PlatformProfile.All.Select(profile => profile.Code)];
    private const int PlanChunk = 700;
    private static readonly JsonSerializerOptions NoticeJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    // SalePrice: the price the line sends (null: it goes without a price); PreviousSalePrice: the one the marketplace last
    // confirmed for the offer (null: not known).
    internal sealed record PlannedLine(Guid VariantId, string Sku, string? ModelCode, decimal Available, decimal SafetyStock, decimal Quantity,
        decimal? LastSentQuantity, DateTimeOffset? LastSentAt, decimal? SalePrice, decimal? PreviousSalePrice = null)
    {
        public decimal? PriceChange => SalePrice is { } sent && PreviousSalePrice is { } before && sent != before ? sent - before : null;
        public double PriceChangeShare => PriceChange is { } change && PreviousSalePrice is > 0 ? (double)(Math.Abs(change) / PreviousSalePrice.Value) : 0;
    }

    // Candidates: the active offers on a non-draft card the plan was built over (the nightly read's difference set is chosen from them).
    // Refused: the offers left out for a reason the owner has to fix (PriceStockOfferIssueCodes), as the send words it.
    internal sealed record Plan(IReadOnlyList<PlannedLine> Lines, IReadOnlyList<IReadOnlyList<Guid>> Units,
        IReadOnlyList<FullStockReconcileExclusion> Excluded, IReadOnlyList<InvalidPriceInventoryOffer> DraftHeld,
        IReadOnlyList<Guid>? Candidates = null, IReadOnlyList<InvalidPriceInventoryOffer>? Refused = null)
    {
        public int Zero => Lines.Count(line => line.Quantity == 0);
        public int NeverSent => Lines.Count(line => line.LastSentQuantity is null);
        public int PriceChanges => Lines.Count(line => line.PriceChange is not null);
        public int PriceUp => Lines.Count(line => line.PriceChange > 0);
        public int PriceDown => Lines.Count(line => line.PriceChange < 0);
        public int PriceUnknown => Lines.Count(line => line.SalePrice is not null && line.PreviousSalePrice is null);
        public decimal PriceChangeTotal => Lines.Sum(line => Math.Abs(line.PriceChange ?? 0));
        public decimal PriceChangeLargest => Lines.Select(line => Math.Abs(line.PriceChange ?? 0)).DefaultIfEmpty(0).Max();
        public double PriceChangeLargestShare => Lines.Select(line => line.PriceChangeShare).DefaultIfEmpty(0).Max();
    }

    internal static int ScheduledPriceChangeLimit(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:ScheduledPriceChangeLimit", FullStockReconcilePolicy.DefaultScheduledPriceChangeLimit), 0, 100_000);

    internal static double ScheduledPriceChangeMaxShare(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:ScheduledPriceChangeMaxShare", FullStockReconcilePolicy.DefaultScheduledPriceChangeMaxShare), 0, 10);

    // The pace (FullStockReconcilePolicy.BatchGap): MarketplaceSync:FullStockReconcile:MinGapSeconds and
    // MarketplaceSync:FullStockReconcile:MaxBatchesPerHour:{PLATFORM}.
    internal static int MinGapSeconds(IConfiguration configuration, string? platformCode = null)
    {
        var general = configuration.GetValue("MarketplaceSync:FullStockReconcile:MinGapSeconds", platformCode is null ? FullStockReconcilePolicy.DefaultMinGapSeconds : FullStockReconcilePolicy.DefaultMinGapSecondsFor(platformCode));
        var value = platformCode is null ? general : configuration.GetValue($"MarketplaceSync:FullStockReconcile:MinGapSeconds:{platformCode.ToUpperInvariant()}", general);
        return Math.Clamp(value, 10, 3600);
    }

    internal static int MaxBatchesPerHour(IConfiguration configuration, string platformCode) =>
        Math.Clamp(configuration.GetValue($"MarketplaceSync:FullStockReconcile:MaxBatchesPerHour:{platformCode.ToUpperInvariant()}", FullStockReconcilePolicy.DefaultMaxBatchesPerHour(platformCode)), 1, 360);

    // halved: the run met a rate-limit answer; its gap doubles and its hourly cap halves for the rest of it.
    internal static TimeSpan BatchGap(IConfiguration configuration, string platformCode, bool halved = false)
    {
        var gap = FullStockReconcilePolicy.BatchGap(MinGapSeconds(configuration, platformCode), MaxBatchesPerHour(configuration, platformCode));
        return halved ? gap * 2 : gap;
    }

    internal static double MinutesPerBatch(IConfiguration configuration, string platformCode) =>
        FullStockReconcilePolicy.MinutesPerBatch(BatchGap(configuration, platformCode));

    internal static readonly TimeSpan InFlightRecheckMaximum = TimeSpan.FromMinutes(5);

    // The longest a round of the new pace waits (its gap or the in-flight recheck); a round waiting longer was queued by
    // the fixed 15-minute pace before 2 Dec 2026 and is brought forward by the scheduler's pass.
    internal static TimeSpan LongestRoundWait(IConfiguration configuration, string platformCode)
    {
        var gap = BatchGap(configuration, platformCode);
        return (gap > InFlightRecheckMaximum ? gap : InFlightRecheckMaximum) + TimeSpan.FromMinutes(1);
    }

    // A batch still on its way is looked at again after half its age, between the minimum gap and five minutes; its own end
    // brings the round forward (PriceStockService.NudgeFullStockRoundAsync), so this is only the fallback.
    internal static TimeSpan InFlightRecheck(TimeSpan batchAge, int minGapSeconds)
    {
        var floor = TimeSpan.FromSeconds(minGapSeconds);
        var ceiling = floor > InFlightRecheckMaximum ? floor : InFlightRecheckMaximum;
        var half = batchAge / 2;
        return half < floor ? floor : half > ceiling ? ceiling : half;
    }

    // When the run's next batch may go: the gap after its last batch and the hourly cap over its batches of the last hour.
    // Withdrawn batches gave up their key and do not count. Null: now.
    internal static async Task<DateTimeOffset?> NextBatchAtAsync(AppDbContext db, FullStockReconcileRun run, IConfiguration configuration, string platformCode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var prefix = $"{FullStockReconcilePolicy.DedupPrefix}{run.Id:N}:batch:";
        var hourAgo = now.AddHours(-1).ToUniversalTime();
        var recent = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.JobDedupKey.StartsWith(prefix) && !x.JobDedupKey.Contains(":retired:") && x.CreatedAt > hourAgo)
            .Select(x => x.CreatedAt).ToListAsync(cancellationToken);
        if (recent.Count == 0) return null;
        var earliest = recent.Max() + BatchGap(configuration, platformCode, run.PaceHalved);
        var cap = run.PaceHalved ? Math.Max(1, MaxBatchesPerHour(configuration, platformCode) / 2) : MaxBatchesPerHour(configuration, platformCode);
        if (recent.Count >= cap)
        {
            var freed = recent.Order().ElementAt(recent.Count - cap).AddHours(1);
            if (freed > earliest) earliest = freed;
        }
        return earliest > now ? earliest : null;
    }

    // Normal work of the connection goes first: a run's next batch waits while an order read or an automatic price/stock
    // send of the same connection is running or due, instead of taking the slot and the quota before it.
    internal static Task<bool> NormalWorkWaitingAsync(AppDbContext db, FullStockReconcileRun run, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var orderReads = Jobs.DispatcherLanes.OrderReadJobTypes.ToArray();
        var batchPrefix = FullStockReconcilePolicy.DedupPrefix;
        var due = now.ToUniversalTime();
        return db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId
            && (orderReads.Contains(x.JobType) || x.JobType == MarketplaceJobTypes.StockProjectionDispatch || (x.JobType == MarketplaceJobTypes.PriceInventorySync && !x.JobDedupKey.StartsWith(batchPrefix)))
            && (x.Status == JobStatus.Leased || ((x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.AvailableAt <= due)), cancellationToken);
    }

    internal static int BatchSize(IConfiguration configuration, string platformCode) =>
        Math.Clamp(configuration.GetValue($"MarketplaceSync:FullStockReconcile:BatchSize:{platformCode.ToUpperInvariant()}", FullStockReconcilePolicy.DefaultBatchSize(platformCode)), 1, 1000);

    internal static double PauseShare(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:PauseShare", FullStockReconcilePolicy.DefaultPauseShare), 0.05, 1);

    // Why a connection takes no full run: passive, a test store, the external writes off, or its automatic price/stock
    // writes off (a run writes like the automatic send and never opens a closed store).
    internal static string? SkipReason(PlatformConnection connection, bool automaticWritesOpen, bool globalWritesEnabled)
    {
        var active = connection.Status == "ACTIVE" || (connection.Status == "VERIFIED" && connection.PlatformCode is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm);
        if (!active) return "Bağlantı pasif.";
        if (connection.PlatformCode == PlatformCodes.Hepsiburada && HepsiburadaStageCertificationPolicy.IsStageHepsiburada(connection)) return "Test mağazası bağlantısı.";
        if (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection)) return "Bağlantı ortamı desteklenmiyor.";
        if (!globalWritesEnabled) return "Dış yazma sistem genelinde kapalı.";
        if (!StockProjectionOutbox.StoredExternalWritesEnabled(connection.SettingsJson)) return "Bağlantının dış yazma ana anahtarı kapalı.";
        if (!automaticWritesOpen) return "Otomatik fiyat-stok yazması kapalı.";
        return null;
    }

    internal static bool GlobalWritesEnabled(IConfiguration configuration) => configuration.GetValue<bool>("FeatureFlags:ExternalWrites");

    private static string ExclusionLabel(string code) => code switch
    {
        StockResendPolicy.PttAvmDraftSiblingCode => StockResendPolicy.PttAvmDraftSiblingMessage,
        "CHANNEL_OFFER_INVALID" => "Teklifin fiyatı, para birimi ya da kodu pazaryerinin kabul etmediği biçimde.",
        "HEPSIBURADA_LISTING_LINK_REQUIRED" => "Hepsiburada SKU eşleşmesi eksik.",
        "PAZARAMA_BARCODE_INVALID" => "Pazarama barkodu boş ya da çok uzun.",
        PriceStockOfferIssueCodes.PttAvmProductCodeMissing => "PttAVM ürün kodu panelde kayıtlı değil.",
        PriceStockOfferIssueCodes.PttAvmVariantNameRepeated => "PttAVM'de iki seçeneğin renk ve beden adı aynı.",
        _ => code
    };

    // Every active offer of the connection on a non-draft card, built in chunks by the normal composer (stock marks
    // bypassed, price held where the marketplace takes stock alone, a PTT AVM product whole and never with a draft card).
    // only: the remaining units of a paused run (Devam Et's summary); null plans every offer.
    // fulfilledPrice: a nightly DIFF plan (K-1): a listing whose stock Hepsiburada keeps gets its price-only line.
    // notListed: the variants two nights in a row did not find on the marketplace; they are no candidates of the plan.
    internal static async Task<Plan> PlanAsync(AppDbContext db, Guid tenantId, PlatformConnection connection, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? only = null, bool fulfilledPrice = false,
        IReadOnlyCollection<Guid>? notListed = null)
    {
        var offers = await (from offer in db.ChannelOffers.AsNoTracking()
                            join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                            join product in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { product.TenantId, ProductId = product.Id }
                            where offer.TenantId == tenantId && offer.ConnectionId == connection.Id && offer.Status == "ACTIVE"
                            select new { offer.VariantId, variant.Sku, variant.ModelCode, Draft = product.Status == ProductStatus.Draft, offer.SafetyStock, offer.LastSentQuantity, offer.LastSentAt, offer.LastSentSalePrice, offer.LastSentCode })
            .ToListAsync(cancellationToken);
        var byVariant = offers.GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.First());
        var onlySet = only?.ToHashSet();
        var absent = notListed?.ToHashSet() ?? [];
        var candidates = byVariant.Values.Where(x => !x.Draft && !absent.Contains(x.VariantId) && (onlySet == null || onlySet.Contains(x.VariantId))).Select(x => x.VariantId).Order().ToList();
        var candidateSet = candidates.ToHashSet();
        var lines = new Dictionary<Guid, PriceInventoryPushLine>();
        var invalid = new Dictionary<Guid, InvalidPriceInventoryOffer>();
        var draftHeld = new Dictionary<Guid, InvalidPriceInventoryOffer>();
        for (var start = 0; start < candidates.Count; start += PlanChunk)
        {
            var chunk = candidates.Skip(start).Take(PlanChunk).ToArray();
            var composer = new PriceInventoryComposer(db);
            var build = await composer.BuildAsync(tenantId, connection.Id, new() { Automatic = true, ResendVariantIds = chunk, ResendRideAlong = true, ResendPrice = true, ResendFulfilledPrice = fulfilledPrice }, cancellationToken);
            if (build.Succeeded)
                foreach (var line in build.Value!.Lines.Where(line => candidateSet.Contains(line.VariantId))) lines.TryAdd(line.VariantId, line);
            foreach (var refused in composer.InvalidOffers)
            {
                invalid.TryAdd(refused.VariantId, refused);
                if (refused.Code == StockResendPolicy.PttAvmDraftSiblingCode) draftHeld.TryAdd(refused.VariantId, refused);
            }
        }
        var variantIds = lines.Keys.ToArray();
        var available = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.Available, cancellationToken);
        // F4: the confirmed values and their time come from the offers' model rows (OfferConfirmed), LastSent* only without one.
        var model = await OfferConfirmedReader.RowsAsync(db, tenantId, lines.Values.Select(line => line.OfferId), cancellationToken);
        var planned = lines.Values.Select(line =>
        {
            var offer = byVariant[line.VariantId];
            var confirmed = model.TryGetValue(line.OfferId, out var row) ? OfferConfirmed.Model(row)
                : OfferConfirmed.Legacy(offer.LastSentCode, offer.LastSentQuantity, offer.LastSentSalePrice, null, offer.LastSentAt);
            return new PlannedLine(line.VariantId, offer.Sku, offer.ModelCode, available.GetValueOrDefault(line.VariantId), offer.SafetyStock,
                line.Quantity, confirmed.Quantity, confirmed.At, line.PriceOmitted ? null : line.SalePrice, confirmed.SaleAt(line.Barcode));
        }).ToList();
        // A unit is what one request carries for one offer: a variant, or on PTT AVM a whole product (its barcode). Units
        // holding a zero-stock offer go first (the oversell risk), then by code.
        var groupOf = lines.Values.ToDictionary(line => line.VariantId, line => connection.PlatformCode == PlatformCodes.PttAvm ? line.ExternalVariantId ?? line.Barcode : line.VariantId.ToString("N"));
        var units = planned.GroupBy(line => groupOf[line.VariantId])
            .Select(group => group.OrderBy(line => line.Sku, StringComparer.Ordinal).ToList())
            .OrderBy(group => group.Any(line => line.Quantity == 0) ? 0 : 1)
            .ThenBy(group => group[0].ModelCode, StringComparer.Ordinal).ThenBy(group => group[0].Sku, StringComparer.Ordinal)
            .ToList();
        var ordered = units.SelectMany(unit => unit).ToList();
        var excluded = new List<FullStockReconcileExclusion>();
        var drafts = onlySet is null ? byVariant.Values.Count(x => x.Draft) : 0;
        if (drafts > 0) excluded.Add(new("Taslak kart; taslak hiçbir pazaryerine gönderilmez.", drafts));
        var left = candidates.Where(id => !lines.ContainsKey(id)).ToList();
        foreach (var group in left.Where(invalid.ContainsKey).GroupBy(id => ExclusionLabel(invalid[id].Code)))
            excluded.Add(new(group.Key, group.Count()));
        var unexplained = left.Count(id => !invalid.ContainsKey(id));
        if (unexplained > 0) excluded.Add(new("Bağlı değil, ilan canlı değil, kodu pazaryerinde iki kez reddedildi, stoğu pazaryeri deposunda ya da panelde stok kaydı yok.", unexplained));
        return new(ordered, units.Select(unit => (IReadOnlyList<Guid>)unit.Select(line => line.VariantId).ToList()).ToList(), excluded, draftHeld.Values.Where(x => !lines.ContainsKey(x.VariantId)).ToList(), candidates,
            invalid.Values.Where(x => !lines.ContainsKey(x.VariantId) && PriceInventoryOfferIssues.IsOfferProblem(x.Code)).ToList());
    }

    // A difference the check read but the send could not take (scan of 22 Dec 2026, VG2-1): the offer's own issue, the one the
    // automatic send writes, so the owner sees which product it is and what to fix. The nightly and the hourly check both write
    // it, only for the variants they found different; the next send that carries the offer closes it.
    internal static async Task RecordRefusedAsync(AppDbContext db, Guid tenantId, Guid connectionId, Plan plan, IEnumerable<Guid> different, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (plan.Refused is not { Count: > 0 } refused) return;
        var byVariant = refused.ToDictionary(x => x.VariantId);
        var issues = new IssueRecorder(db);
        // One issue where several offers were left out for one reason (IssueVariantId).
        var holders = different.Where(byVariant.ContainsKey).Select(id => byVariant[id]).Select(x => byVariant.GetValueOrDefault(x.IssueVariantId ?? x.VariantId, x)).DistinctBy(x => x.VariantId);
        foreach (var offer in holders)
            await PriceInventoryOfferIssues.RecordAsync(db, issues, tenantId, connectionId, offer.VariantId, offer.Code, offer.Message, now, cancellationToken);
    }

    // A PTT AVM product held back because it holds a draft card: an issue per variant, so the owner sees it (the offer
    // issue key of the automatic send; the next send that carries the offer closes it). A "Sorun Yok" mark on the same values holds.
    internal static async Task RecordDraftHeldAsync(AppDbContext db, Guid tenantId, Guid connectionId, Plan plan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var issues = new IssueRecorder(db);
        foreach (var held in plan.DraftHeld)
            await PriceInventoryOfferIssues.RecordAsync(db, issues, tenantId, connectionId, held.VariantId, held.Code, $"'{held.Sku}': {held.Message}", now, cancellationToken);
    }

    internal static string RequestKeyHash(string idempotencyKey) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey.Trim())))[..40];

    internal static Task LockTenantAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var key = $"{FullStockReconcilePolicy.DedupPrefix}{tenantId:N}";
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
    }

    // priceMode: a run started from 2 Dec 2026 sends stock with price (STOCK_PRICE) and keeps it to its end; heldPrices: the
    // variants whose price it holds and why.
    internal static FullStockReconcileRun NewRun(Guid tenantId, Guid connectionId, Plan plan, string trigger, Guid? actorUserId, string requestKey, int batchSize, DateTimeOffset now,
        string priceMode = FullStockReconcilePolicy.StockPriceMode, IReadOnlyCollection<Guid>? heldPrices = null, string? heldReason = null) => new()
        {
            PriceMode = priceMode,
            ExcludedJson = "[]",
            PriceHeldJson = heldPrices is { Count: > 0 } ? JsonSerializer.Serialize(heldPrices) : null,
            PriceHeldCount = heldPrices?.Count ?? 0,
            PriceHeldReason = heldPrices is { Count: > 0 } ? heldReason : null,
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            Status = FullStockReconcilePolicy.Running,
            Trigger = trigger,
            RequestedByUserId = actorUserId,
            RequestKey = requestKey,
            PlannedJson = JsonSerializer.Serialize(plan.Units),
            PlannedCount = plan.Lines.Count,
            UnitCount = plan.Units.Count,
            ZeroCount = plan.Zero,
            NeverSentCount = plan.NeverSent,
            BatchSize = batchSize,
            CreatedAt = now,
            UpdatedAt = now
        };

    internal static IReadOnlyList<Guid> HeldPrices(FullStockReconcileRun run) =>
        run.PriceHeldJson is null ? [] : JsonSerializer.Deserialize<List<Guid>>(run.PriceHeldJson) ?? [];

    // The owner's nightly rule (2 Dec 2026): a scheduled run never sends a first-ever price by itself. Variants whose price the
    // marketplace never confirmed go stock only; when the known changes trip the guard, every price is held and every stock
    // goes. PTT AVM takes no stock without its price, so its rule is unchanged there.
    // The price the marketplace confirmed for the offer: its last sent values while they name the same code (the send log's
    // "previous" rule, PriceStockSendLogPolicy.Row); another code's price says nothing of this one. Null: not known.
    internal static decimal? ConfirmedPrice(string? lastSentCode, decimal? lastSentSalePrice, string barcode) =>
        lastSentCode is not null && string.Equals(lastSentCode, barcode, StringComparison.Ordinal) ? lastSentSalePrice : null;

    // The one "first-ever price" rule (owner, 2 Dec 2026): a priced line whose price the marketplace never confirmed for the
    // code it goes by. The nightly plan (PlannedLine.PreviousSalePrice, ScheduledPriceHolds), its send-time check
    // (ScheduledViolationsAsync) and "Bekleyen Stok ve Fiyat Gönderimi" (PriceInventoryComposer holdFirstPrices) all ask this; each
    // asks it only of a line that carries a price (Pazarama: one that differs from the price Pazarama holds).
    internal static bool FirstEverPrice(string? lastSentCode, decimal? lastSentSalePrice, string code) =>
        ConfirmedPrice(lastSentCode, lastSentSalePrice, code) is null;

    internal static bool IsPttAvm(string platformCode) => string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase);

    // PTT AVM takes no stock without its price, so a held price cannot go stock only there: the whole product (the unit)
    // holding such a variant is left out of the scheduled run (neither stock nor price) and waits for the owner.
    internal static IReadOnlyCollection<Guid> WholeUnits(IEnumerable<Guid> variantIds, IReadOnlyList<IReadOnlyList<Guid>> units)
    {
        var bad = variantIds.ToHashSet();
        return units.Where(unit => unit.Any(bad.Contains)).SelectMany(unit => unit).Distinct().ToList();
    }

    internal static (IReadOnlyCollection<Guid> Held, string? Reason, bool GuardTripped) ScheduledPriceHolds(Plan plan, string platformCode, IConfiguration configuration)
    {
        var maxShare = ScheduledPriceChangeMaxShare(configuration);
        var tripped = FullStockReconcilePolicy.PriceGuardTrips(plan.PriceChanges, plan.PriceChangeLargestShare, ScheduledPriceChangeLimit(configuration), maxShare);
        if (IsPttAvm(platformCode))
        {
            // Per product: one that holds a first-ever price, a change beyond the share or, when the count trips, any change.
            var bad = plan.Lines.Where(line => line.SalePrice is not null && (line.PreviousSalePrice is null || line.PriceChangeShare > maxShare || tripped && line.PriceChange is not null)).Select(line => line.VariantId);
            var held = WholeUnits(bad, plan.Units);
            return (held, held.Count == 0 ? null : tripped ? FullStockReconcilePolicy.GuardHeld : FullStockReconcilePolicy.FirstPriceHeld, tripped);
        }
        if (tripped)
            return (plan.Lines.Where(line => line.SalePrice is not null).Select(line => line.VariantId).Distinct().ToList(), FullStockReconcilePolicy.GuardHeld, true);
        var firstEver = plan.Lines.Where(line => line.SalePrice is not null && line.PreviousSalePrice is null).Select(line => line.VariantId).Distinct().ToList();
        return (firstEver, firstEver.Count > 0 ? FullStockReconcilePolicy.FirstPriceHeld : null, false);
    }

    // At send time (a scheduled run): the batch's priced lines checked again against the confirmed prices, so a price edited
    // while the run goes cannot slip past the bound: a first-ever price or a change beyond the share, and every change when the
    // batch holds more than the limit. Returns the variants whose price must be held (PTT AVM: whose product stays out).
    // The list price goes by the same rule where the marketplace takes one (Trendyol, n11, Pazarama, Shopify; Hepsiburada
    // takes none and PTT AVM writes its one price as both).
    internal static async Task<HashSet<Guid>> ScheduledViolationsAsync(AppDbContext db, Guid tenantId, IReadOnlyList<PriceInventoryPushLine> lines, IConfiguration configuration, CancellationToken cancellationToken, string? platformCode = null)
    {
        var takesListPrice = platformCode is not null && platformCode.ToUpperInvariant() is not (PlatformCodes.Hepsiburada or PlatformCodes.PttAvm);
        var priced = lines.Where(line => !line.PriceOmitted).ToList();
        var offerIds = priced.Select(line => line.OfferId).Distinct().ToArray();
        // F4: the confirmed prices are the offers' model rows (OfferConfirmed), LastSent* only for an offer without one.
        var legacy = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && offerIds.Contains(x.Id))
            .Select(x => new { x.Id, x.LastSentCode, x.LastSentSalePrice, x.LastSentListPrice }).ToDictionaryAsync(x => x.Id, cancellationToken);
        var model = await OfferConfirmedReader.RowsAsync(db, tenantId, offerIds, cancellationToken);
        var confirmed = legacy.Values.ToDictionary(x => x.Id, x => model.TryGetValue(x.Id, out var row) ? OfferConfirmed.Model(row)
            : OfferConfirmed.Legacy(x.LastSentCode, null, x.LastSentSalePrice, x.LastSentListPrice, null));
        var maxShare = (decimal)ScheduledPriceChangeMaxShare(configuration);
        var bad = new HashSet<Guid>();
        var changed = new List<Guid>();
        foreach (var line in priced)
        {
            var offer = confirmed.GetValueOrDefault(line.OfferId);
            if (offer?.SaleAt(line.Barcode) is not { } before) { bad.Add(line.VariantId); continue; }
            var previousList = offer.ListAt(line.Barcode);
            if (takesListPrice && previousList is null) { bad.Add(line.VariantId); continue; }
            var saleChanged = before != line.SalePrice;
            var listChanged = takesListPrice && previousList != line.ListPrice;
            if (!saleChanged && !listChanged) continue;
            changed.Add(line.VariantId);
            if (saleChanged && (before <= 0 || Math.Abs(line.SalePrice - before) / before > maxShare)) bad.Add(line.VariantId);
            if (listChanged && previousList is { } beforeList && (beforeList <= 0 || Math.Abs(line.ListPrice - beforeList) / beforeList > maxShare)) bad.Add(line.VariantId);
        }
        if (changed.Count > ScheduledPriceChangeLimit(configuration)) bad.UnionWith(changed);
        return bad;
    }

    internal static IReadOnlyList<PriceInventoryPushLine>? PayloadLines(string payloadJson)
    {
        try { return JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson)?.Lines; }
        catch (JsonException) { return null; }
    }

    // The variants a batch's price check held at its send (FS-4); empty for a batch that held none.
    internal static HashSet<Guid> GuardHeld(string payloadJson)
    {
        try { return [.. JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson)?.GuardHeldVariantIds ?? []]; }
        catch (JsonException) { return []; }
    }

    // A batch that ended without a result: the cursor and counts return to its start and its job gives up its key, so the
    // same batch goes again from the same cursor (the round builds it anew, with the send path as it is then).
    internal static async Task RewindToBatchAsync(AppDbContext db, FullStockReconcileRun run, Guid jobId, string dedupKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var start = FullStockReconcilePolicy.CursorOfBatchKey(dedupKey) ?? run.Cursor;
        var withdrawn = Units(run).Skip(start).Take(Math.Max(0, run.Cursor - start)).SelectMany(unit => unit).Distinct().Count();
        run.Cursor = start;
        run.ProcessedCount = Math.Max(0, run.ProcessedCount - withdrawn);
        run.SentCount = Math.Max(0, run.SentCount - run.CurrentJobLines);
        run.CurrentJobId = null; run.CurrentJobLines = 0; run.UpdatedAt = now; run.BumpVersion();
        var retired = PriceInventoryOutboxPolicy.RetiredDedupKey(dedupKey, jobId);
        await db.IntegrationJobs.Where(x => x.TenantId == run.TenantId && x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.JobDedupKey, retired), cancellationToken);
    }

    internal static IReadOnlyList<Guid> Missing(FullStockReconcileRun run) =>
        run.MissingJson is null ? [] : JsonSerializer.Deserialize<List<Guid>>(run.MissingJson) ?? [];

    internal static IReadOnlyList<Guid> Excluded(FullStockReconcileRun run) =>
        run.ExcludedJson is null ? [] : JsonSerializer.Deserialize<List<Guid>>(run.ExcludedJson) ?? [];

    internal static void AddExcluded(FullStockReconcileRun run, IEnumerable<Guid> variantIds)
    {
        var excluded = Excluded(run).ToHashSet();
        var before = excluded.Count;
        excluded.UnionWith(variantIds);
        if (excluded.Count == before) return;
        run.ExcludedJson = JsonSerializer.Serialize(excluded.Order().ToList());
    }

    // Live finding of 2 Dec 2026 (Hepsiburada): only a successful result means an offer went. A refused, failed, unknown or
    // superseded line is still missing and goes again with Eksikleri Gönder (its last refusal is shown, the owner decides).
    private static readonly string[] Succeeded = [PriceStockSendResults.Applied, PriceStockSendResults.Unchanged];

    // A recovery run (Eksikleri Gönder) names the run it recovers in its request key; the chain ends at the first run.
    internal static async Task<List<FullStockReconcileRun>> ChainAsync(AppDbContext db, FullStockReconcileRun run, CancellationToken cancellationToken)
    {
        var chain = new List<FullStockReconcileRun> { run };
        var current = run;
        for (var step = 0; step < 50 && current.RequestKey.StartsWith(FullStockReconcilePolicy.MissingRequestPrefix, StringComparison.Ordinal); step++)
        {
            if (!Guid.TryParseExact(current.RequestKey[FullStockReconcilePolicy.MissingRequestPrefix.Length..], "N", out var parentId)) break;
            var parent = await db.FullStockReconcileRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.Id == parentId, cancellationToken);
            if (parent is null || chain.Any(x => x.Id == parent.Id)) break;
            chain.Add(parent);
            current = parent;
        }
        return chain;
    }

    internal sealed record Unsent(HashSet<Guid> Variants, int Refused, IReadOnlyList<FullStockReconcileExclusion> Refusals);

    // The offers never sent successfully, from the first run's plan and every result since (review of 2 Dec 2026), so the
    // job retention cannot lose them and a recovery of a recovery still covers the first run: every planned offer of the
    // chain without an applied or unchanged result in the send log (the chain's batch jobs, or its connection, trigger Tam
    // Uzlaştırma and time since the first run started), less the composer's own exclusions and PTT AVM's held products.
    // Refused: how many of them were refused, failed or left unknown before, by their last code.
    internal static async Task<Unsent> UnsentDetailAsync(AppDbContext db, FullStockReconcileRun run, CancellationToken cancellationToken, string? platformCode = null)
    {
        var chain = await ChainAsync(db, run, cancellationToken);
        var first = chain[^1];
        var planned = chain.SelectMany(member => Units(member).Take(member.Cursor).SelectMany(unit => unit)).ToHashSet();
        var since = first.CreatedAt.ToUniversalTime();
        var jobIds = new List<Guid>();
        foreach (var member in chain)
        {
            var prefix = $"{FullStockReconcilePolicy.DedupPrefix}{member.Id:N}:batch:";
            jobIds.AddRange(await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.JobDedupKey.StartsWith(prefix)).Select(x => x.Id).ToListAsync(cancellationToken));
        }
        var rows = await db.PriceStockSendLogs.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Trigger == PriceStockSendTriggers.FullReconcile && (jobIds.Contains(x.JobId) || x.CreatedAt >= since))
            .Select(x => new { x.VariantId, x.Result, x.ErrorCode, x.CreatedAt }).ToListAsync(cancellationToken);
        planned.ExceptWith(rows.Where(x => Succeeded.Contains(x.Result)).Select(x => x.VariantId));
        foreach (var member in chain) planned.ExceptWith(Excluded(member));
        if (platformCode is not null && IsPttAvm(platformCode))
            foreach (var member in chain) planned.ExceptWith(HeldPrices(member));
        var last = rows.Where(x => planned.Contains(x.VariantId) && x.Result != PriceStockSendResults.Submitted)
            .GroupBy(x => x.VariantId).Select(group => group.OrderBy(x => x.CreatedAt).Last()).ToList();
        var refusals = last.GroupBy(x => string.IsNullOrWhiteSpace(x.ErrorCode) ? x.Result : x.ErrorCode!).Select(group => new FullStockReconcileExclusion(group.Key, group.Count()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Reason, StringComparer.Ordinal).ToList();
        return new(planned, last.Count, refusals);
    }

    internal static async Task<HashSet<Guid>> UnsentAsync(AppDbContext db, FullStockReconcileRun run, CancellationToken cancellationToken, string? platformCode = null) =>
        (await UnsentDetailAsync(db, run, cancellationToken, platformCode)).Variants;

    // Adds held variants to a run (its count on the flow row); the first reason stays unless the guard now holds them.
    internal static void AddHeld(FullStockReconcileRun run, IEnumerable<Guid> variantIds, string reason)
    {
        var held = HeldPrices(run).ToHashSet();
        var before = held.Count;
        held.UnionWith(variantIds);
        if (held.Count == before) return;
        run.PriceHeldJson = JsonSerializer.Serialize(held.Order().ToList());
        run.PriceHeldCount = held.Count;
        run.PriceHeldReason = run.PriceHeldReason == FullStockReconcilePolicy.GuardHeld ? run.PriceHeldReason : reason;
    }

    internal static IReadOnlyList<IReadOnlyList<Guid>> Units(FullStockReconcileRun run) =>
        JsonSerializer.Deserialize<List<List<Guid>>>(run.PlannedJson) ?? [];

    // The run's next round (a STOCK_RECONCILIATION job of the connection whose key names the run) at the given time. A run
    // holds at most one waiting round: none is added while another one (not the calling round itself) is still open.
    internal static async Task QueueRoundAsync(AppDbContext db, FullStockReconcileRun run, string correlationId, DateTimeOffset availableAt, DateTimeOffset now, Guid? callingRoundId, CancellationToken cancellationToken)
    {
        var prefix = FullStockReconcilePolicy.RoundPrefix(run.Id);
        if (await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.StockReconciliation && x.JobDedupKey.StartsWith(prefix)
                && (callingRoundId == null || x.Id != callingRoundId) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken)) return;
        if (db.ChangeTracker.Entries<IntegrationJob>().Any(entry => entry.State == EntityState.Added && entry.Entity.JobDedupKey.StartsWith(prefix, StringComparison.Ordinal))) return;
        Jobs.JobEnqueuer.Add(db,
            new IntegrationJobRequest(run.TenantId, run.ConnectionId, MarketplaceJobTypes.StockReconciliation,
                JsonSerializer.Serialize(new { connectionId = run.ConnectionId, fullStockRunId = run.Id }),
                FullStockReconcilePolicy.RoundDedupKey(run.Id), correlationId, availableAt)
            {
                Priority = JobPriorityPolicy.For(MarketplaceJobTypes.StockReconciliation, userInitiated: false),
                MaxAttempts = 10,
                CreatedAt = now
            });
    }

    // Owner decision of 1 Dec 2026: a run whose connection stops being eligible (automatic writes off, passive, writes off) or
    // whose batch job was cancelled from the job list is cancelled outright, never resumed; the owner starts a new run with a
    // fresh summary. Its waiting jobs go, and the state and its one bell notice are written in one transaction.
    internal static async Task<JobExecutionResult> CancelRunAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, string reason, DateTimeOffset now, CancellationToken cancellationToken, string? message = null)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        run.Status = FullStockReconcilePolicy.Cancelled; run.CompletedAt = now; run.UpdatedAt = now; run.BumpVersion();
        run.PauseReason = reason.Length > 500 ? reason[..500] : reason;
        await StopWaitingWorkAsync(db, run, now, cancellationToken);
        // A SHADOW or DIFF run's read or proof still under way stops too.
        if (run.Mode != FullStockReconcileModes.Full) await FullStockReconcileNightly.CancelComparisonsAsync(db, run, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        var left = Math.Max(0, run.PlannedCount - run.ProcessedCount);
        await NotifyAsync(db, run, connection, FullStockReconcilePolicy.CancelledKey(run.Id), PanelNotificationSeverities.Warning, FullStockReconcilePolicy.CancelledTitle,
            message ?? FullStockReconcilePolicy.CancelledMessage(run.PauseReason, run.SentCount, left), now, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return JobExecutionResult.SuccessWithNote("FULL_STOCK_RECONCILE_CANCELLED", run.PauseReason);
    }

    // Scan of 1 Dec 2026 (O-1): what a stop (Durdur) or the end of a run takes back. The run's waiting round goes. Its batch
    // goes only while nothing of it can have reached the marketplace (not leased, still at SUBMIT, no send record): then the
    // cursor and the counts return to the batch's start, so Devam Et sends those units again. A batch already submitted (in
    // its poll) is left to finish: its answer is read and recorded as usual. One sent with an unclear outcome waits for its
    // next SUBMIT, which sends nothing while the run is not running (PriceStockService.StoppedFullStockBatchAsync, FS-2).
    internal static async Task StopWaitingWorkAsync(AppDbContext db, FullStockReconcileRun run, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var roundPrefix = FullStockReconcilePolicy.RoundPrefix(run.Id);
        foreach (var round in await db.IntegrationJobs.Where(x => x.TenantId == run.TenantId && x.JobDedupKey.StartsWith(roundPrefix) && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled)).ToListAsync(cancellationToken))
            Jobs.JobStateMachine.Cancel(db, round, now, "FULL_STOCK_RECONCILE_CANCELLED", "Stok ve fiyat kontrolü durduğu için bu tur çalıştırılmadı.", Jobs.JobEvent.Publish);
        if (run.CurrentJobId is not { } batchId) return;
        var batch = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.Id == batchId, cancellationToken);
        if (batch is null || batch.Status is not (JobStatus.Pending or JobStatus.RetryScheduled) || !AtSubmit(batch.PayloadJson)) return;
        if (await db.ExternalEffectRecords.AnyAsync(x => x.TenantId == run.TenantId && x.EffectType == MarketplaceJobTypes.PriceInventorySync && x.IdempotencyKey == batch.EffectIdempotencyKey, cancellationToken)) return;
        Jobs.JobStateMachine.Cancel(db, batch, now, FullStockReconcilePolicy.BatchWithdrawnCode, "Stok ve fiyat kontrolü durduruldu; parti pazaryerine gönderilmeden geri alındı.", Jobs.JobEvent.Publish);
        ReturnBatch(run, batch, now);
    }

    // The units of a batch that was not sent return to the run: the cursor and the counts go back to its start and its job
    // gives up its key, so the same units can be batched again from the same cursor.
    internal static void ReturnBatch(FullStockReconcileRun run, IntegrationJob batch, DateTimeOffset now)
    {
        var start = FullStockReconcilePolicy.CursorOfBatchKey(batch.JobDedupKey) ?? run.Cursor;
        // The withdrawn job gives up its key, so the same units can be batched again from the same cursor.
        batch.JobDedupKey = PriceInventoryOutboxPolicy.RetiredDedupKey(batch.JobDedupKey, batch.Id);
        var withdrawn = Units(run).Skip(start).Take(Math.Max(0, run.Cursor - start)).SelectMany(unit => unit).Distinct().Count();
        run.Cursor = start;
        run.ProcessedCount = Math.Max(0, run.ProcessedCount - withdrawn);
        run.SentCount = Math.Max(0, run.SentCount - run.CurrentJobLines);
        run.CurrentJobId = null; run.CurrentJobLines = 0; run.UpdatedAt = now; run.BumpVersion();
    }

    private static bool AtSubmit(string payloadJson)
    {
        try { return string.Equals(JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson)?.Phase, "SUBMIT", StringComparison.OrdinalIgnoreCase); }
        catch (JsonException) { return false; }
    }


    // Paused with its reason and its bell notice in one transaction: the state and the notice are written together.
    internal static async Task<JobExecutionResult> PauseAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, string reason, DateTimeOffset now, CancellationToken cancellationToken, string? message = null)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        run.Status = FullStockReconcilePolicy.Paused; run.PauseReason = reason.Length > 500 ? reason[..500] : reason; run.PausedAt = now; run.UpdatedAt = now; run.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await NotifyAsync(db, run, connection, FullStockReconcilePolicy.PausedKey(run.Id, run.Cursor), PanelNotificationSeverities.Warning, FullStockReconcilePolicy.PausedTitle,
            message ?? $"{connection?.DisplayName ?? "Bağlantı"}: {run.PauseReason}", now, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return JobExecutionResult.SuccessWithNote("FULL_STOCK_RECONCILE_PAUSED", run.PauseReason);
    }

    internal static async Task<JobExecutionResult> CompleteAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A run that leaves offers unsent ends "Eksik Bitti" with their count; Eksikleri Gönder sends exactly those.
        var unsent = await UnsentAsync(db, run, cancellationToken, connection?.PlatformCode);
        if (unsent.Count > 0)
        {
            run.MissingJson = JsonSerializer.Serialize(unsent.Order().ToList());
            run.MissingCount = unsent.Count;
            // A tracked run's skipped offers are its exclusions; an older run counted failed batches as skipped too.
            run.SkippedCount = run.ExcludedJson is null ? Math.Max(0, run.SkippedCount - unsent.Count) : Excluded(run).Count;
            return await IncompleteAsync(db, run, connection, now, cancellationToken);
        }
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        run.Status = FullStockReconcilePolicy.Completed; run.CompletedAt = now; run.UpdatedAt = now; run.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        // A scheduled run that finished cleanly rings nothing every night: it shows in the flow row and the send log.
        if (run.Trigger != FullStockReconcilePolicy.ScheduledTrigger || run.RejectedCount > 0 || run.UnknownCount > 0)
            await NotifyAsync(db, run, connection, FullStockReconcilePolicy.DoneKey(run.Id), PanelNotificationSeverities.Success, FullStockReconcilePolicy.DoneTitle,
            FullStockReconcilePolicy.DoneMessage(run.SentCount, run.AppliedCount, run.RejectedCount, run.UnknownCount), now, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return JobExecutionResult.SuccessWithNote("FULL_STOCK_RECONCILE_COMPLETED", "Stok ve fiyat kontrolü tamamlandı.");
    }

    private static async Task<JobExecutionResult> IncompleteAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        run.Status = FullStockReconcilePolicy.Incomplete; run.CompletedAt = now; run.UpdatedAt = now; run.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await NotifyAsync(db, run, connection, FullStockReconcilePolicy.IncompleteKey(run.Id), PanelNotificationSeverities.Warning, FullStockReconcilePolicy.IncompleteTitle,
            FullStockReconcilePolicy.IncompleteMessage(run.MissingCount), now, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return JobExecutionResult.SuccessWithNote("FULL_STOCK_RECONCILE_INCOMPLETE", FullStockReconcilePolicy.IncompleteMessage(run.MissingCount));
    }

    // The scheduler's pass (ScheduledJobProducer), independent of the reconciliation policies: (1) a schedule whose slot is
    // due starts a run once, after the same checks as Başlat (a slot that finds the connection not eligible or a run open is
    // used up); (2) a running run whose connection is no longer eligible is paused; (3) a running run without a waiting or
    // running round gets one now, so no chain is ever stranded (a cancelled or removed job included).
    // WA-3 (scan of 2 Dec 2026): one schedule or run that fails no longer ends the pass. Each is tried on its own; a schedule
    // that could not start says why on its flow row (LastSkipReason) and is tried again by the next pass while its slot is
    // due; the watchdog loop always runs. The first failure is rethrown at the end, so the caller still logs it.
    internal static Task<int> SweepAsync(AppDbContext db, IConfiguration configuration, DateTimeOffset now, CancellationToken cancellationToken) =>
        SweepAsync(db, configuration, now, cancellationToken, SweepFaults.None);

    // A test's way to make one schedule or one run fail inside the pass (WA-3); production passes none.
    internal sealed record SweepFaults(Func<FullStockReconcileSchedule, CancellationToken, Task>? BeforeStart = null, Func<Guid, CancellationToken, Task>? BeforeWatch = null)
    {
        public static readonly SweepFaults None = new();
    }

    internal static async Task<int> SweepAsync(AppDbContext db, IConfiguration configuration, DateTimeOffset now, CancellationToken cancellationToken, SweepFaults faults)
    {
        var changed = 0;
        var global = GlobalWritesEnabled(configuration);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        // An hourly cycle paused or still running past HourlyStuck, and a deep run its own schedule started that paused by itself
        // and waited that long, are ended with their reason (the flow row and the bell show it), so they never block the next
        // checks (22 Dec 2026: a deep run paused on refusals held Trendyol's hourly checks back for 26 hours).
        var stuckAfter = HourlyStuck(configuration);
        var stuckRule = StuckRule((now - stuckAfter).ToUniversalTime());
        foreach (var stuckId in await db.FullStockReconcileRuns.AcrossTenants("FullStockReconcileRun@FullStockReconcileRuns.SweepAsync").AsNoTracking().OfOpenTenants(db)
                     .Where(stuckRule).Select(x => x.Id).ToListAsync(cancellationToken))
        {
            try
            {
                // Read again by the same rule: a run the owner resumed or ended meanwhile is left alone.
                if (await db.FullStockReconcileRuns.AcrossTenants("FullStockReconcileRun@FullStockReconcileRuns.SweepAsync").Where(stuckRule)
                        .SingleOrDefaultAsync(x => x.Id == stuckId, cancellationToken) is { } stuck)
                {
                    await EndStuckAsync(db, stuck, (int)stuckAfter.TotalMinutes, now, cancellationToken);
                    changed++;
                }
            }
            catch (DbUpdateConcurrencyException)
            {
                // The owner's Devam Et or Çalışmayı Bitir came in between: the run is his, nothing failed.
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
            }
            db.ChangeTracker.Clear();
        }
        var schedules = await db.FullStockReconcileSchedules.AcrossTenants("FullStockReconcileSchedule@FullStockReconcileRuns.SweepAsync").AsNoTracking().OfOpenTenants(db).Where(x => x.Frequency != FullStockReconcilePolicy.Off).ToListAsync(cancellationToken);
        foreach (var due in schedules)
        {
            if (FullStockReconcilePolicy.DueSlot(due.Frequency, due.Hour, due.DayOfWeek, due.LastStartedAt, now, due.Minute) is not { } slot) continue;
            try
            {
                if (faults.BeforeStart is not null) await faults.BeforeStart(due, cancellationToken);
                if (await StartScheduleAsync(db, configuration, due, slot, global, now, cancellationToken)) changed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
                db.ChangeTracker.Clear();
                var reason = $"{FullStockReconcilePolicy.StartFailedPrefix}{exception.GetType().Name}";
                try
                {
                    await db.FullStockReconcileSchedules.AcrossTenants("FullStockReconcileSchedule@FullStockReconcileRuns.SweepAsync").Where(x => x.Id == due.Id)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSkippedAt, now.ToUniversalTime()).SetProperty(x => x.LastSkipReason, reason), cancellationToken);
                }
                catch (Exception recordFailure) when (DatabaseFaults.IsStoreFault(recordFailure)) { db.ChangeTracker.Clear(); }
            }
        }
        // By id: each run is loaded by its own watch, so a failure (and the tracker cleared after it) never leaves a later run
        // detached with only part of its changes saved.
        var running = await db.FullStockReconcileRuns.AcrossTenants("FullStockReconcileRun@FullStockReconcileRuns.SweepAsync").AsNoTracking().OfOpenTenants(db)
            .Where(x => x.Status == FullStockReconcilePolicy.Running).OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(cancellationToken);
        foreach (var runId in running)
        {
            try
            {
                if (faults.BeforeWatch is not null) await faults.BeforeWatch(runId, cancellationToken);
                if (await db.FullStockReconcileRuns.AcrossTenants("FullStockReconcileRun@FullStockReconcileRuns.SweepAsync").SingleOrDefaultAsync(x => x.Id == runId && x.Status == FullStockReconcilePolicy.Running, cancellationToken) is { } run)
                    changed += await WatchRunAsync(db, configuration, run, global, now, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
                db.ChangeTracker.Clear();
            }
        }
        db.ChangeTracker.Clear();
        failure?.Throw();
        return changed;
    }

    // A run the schedule started itself, never one the owner started (Eksikleri Gönder of a scheduled run included).
    internal static bool StartedBySchedule(string trigger, Guid? requestedByUserId, string requestKey) =>
        trigger == FullStockReconcilePolicy.ScheduledTrigger && requestedByUserId is null && !requestKey.StartsWith(FullStockReconcilePolicy.MissingRequestPrefix, StringComparison.Ordinal);

    // Whether the owner pressed Devam Et on the run. The run keeps no such mark of its own; its paused time says it: only a run
    // that left PAUSED has any (at least a second), and only Devam Et takes one out of it (FullStockReconcileService.ResumeAsync;
    // Çalışmayı Bitir of a paused proof adds to it as well, but completes the run at once). A worker or sweep that ever resumes
    // a run itself must not add to it, or this has to become a column.
    internal static bool ResumedByOwner(int pausedSeconds) => pausedSeconds > 0;

    // The runs the sweep ends itself: an hourly cycle paused or running too long, resumed or not (it would hold the next checks
    // back until the day's deep run), and a deep run StartedBySchedule that paused by itself. A deep run the owner stopped
    // (Durdur), started or resumed (ResumedByOwner) keeps waiting for him. EndsByItself says the same of a paused run.
    private static System.Linq.Expressions.Expression<Func<FullStockReconcileRun, bool>> StuckRule(DateTimeOffset before) => x =>
        x.Status == FullStockReconcilePolicy.Paused && (x.PausedAt ?? x.UpdatedAt) < before
            && (x.Cycle == FullStockReconcileCycles.Hourly
                || x.Trigger == FullStockReconcilePolicy.ScheduledTrigger && x.RequestedByUserId == null
                    && !x.RequestKey.StartsWith(FullStockReconcilePolicy.MissingRequestPrefix) && x.PausedSeconds == 0
                    && x.PauseReason != FullStockReconcilePolicy.StoppedReason)
        || x.Cycle == FullStockReconcileCycles.Hourly && x.Status == FullStockReconcilePolicy.Running && x.CreatedAt < before;

    // Whether the sweep will end a run that paused by itself (StuckRule).
    internal static bool EndsByItself(string? cycle, string trigger, Guid? requestedByUserId, string requestKey, int pausedSeconds) =>
        cycle == FullStockReconcileCycles.Hourly || StartedBySchedule(trigger, requestedByUserId, requestKey) && !ResumedByOwner(pausedSeconds);

    // Ends a stuck run as Çalışmayı Bitir does: nothing is sent, its unsent lines wait for the next check. The reason it paused
    // for is kept in its own reason.
    private static async Task EndStuckAsync(AppDbContext db, FullStockReconcileRun run, int minutes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.Id == run.ConnectionId, cancellationToken);
        var paused = run.Status == FullStockReconcilePolicy.Paused;
        if (paused && !string.IsNullOrWhiteSpace(run.PauseReason) && run.PauseReason != FullStockReconcilePolicy.StoppedReason)
            await CancelRunAsync(db, run, connection, ReconcileStallPolicy.EndedReason(run.PauseReason, minutes), now, cancellationToken,
                ReconcileStallPolicy.EndedMessage(minutes, Math.Max(0, run.PlannedCount - run.ProcessedCount)));
        else
            await CancelRunAsync(db, run, connection, FullStockReconcilePolicy.HourlyStuckReason(paused, minutes), now, cancellationToken);
    }

    // How long the deep run waits for an hourly cycle that is sending its batches before it closes it.
    internal static readonly TimeSpan DeepRunWait = TimeSpan.FromMinutes(30);

    // An hourly cycle paused or running this long is stuck; a scheduled deep run paused by itself this long is ended (MarketplaceSync:FullStockReconcile:Hourly:StuckMinutes).
    internal static TimeSpan HourlyStuck(IConfiguration? configuration) =>
        TimeSpan.FromMinutes(Math.Clamp(configuration?.GetValue("MarketplaceSync:FullStockReconcile:Hourly:StuckMinutes", 120) ?? 120, 30, 24 * 60));

    // K8: whether the connection's catalogue read (the comparison job) waits on a full quota bucket right now.
    internal static bool ReadQuotaFull(Guid connectionId, DateTimeOffset now) =>
        Jobs.QuotaPressure.Shared.LearnedKeys(connectionId, MarketplaceJobTypes.MarketplaceComparison).Any(key => Jobs.QuotaPressure.Shared.IsFull(key, now));

    // A due schedule's slot: a run starts, or the slot is used up with the reason it started nothing. One transaction.
    // False when another pass took the slot first.
    private static async Task<bool> StartScheduleAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileSchedule due, DateTimeOffset slot, bool global, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockTenantAsync(db, due.TenantId, cancellationToken);
        var schedule = await db.FullStockReconcileSchedules.SingleAsync(x => x.Id == due.Id, cancellationToken);
        if (FullStockReconcilePolicy.DueSlot(schedule.Frequency, schedule.Hour, schedule.DayOfWeek, schedule.LastStartedAt, now, schedule.Minute) is null) { await transaction.RollbackAsync(cancellationToken); return false; }
        schedule.LastStartedAt = slot; schedule.BumpVersion();
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == schedule.TenantId && x.Id == schedule.ConnectionId, cancellationToken);
        var open = connection is not null && await AutomaticPriceStockWrites.IsOpenAsync(db, schedule.TenantId, schedule.ConnectionId, cancellationToken);
        // Every slot that starts nothing says why (the flow row shows it); a slot is used once either way.
        var skipped = connection is null || !Platforms.Contains(connection.PlatformCode) ? "Bağlantı bulunamadı." : await WriteGateDecision.ReconcileStartAsync(db, configuration, connection, open, global, cancellationToken);
        // Write gates: what the connection's own gates said (SkipReason), kept apart from the run-state and item reasons that
        // overwrite `skipped` below, for the slot's own answer WritePermission's schedule stage is decided with (ReconcileSlotAsync).
        var gateClosed = skipped is not null;
        // A sub-daily schedule (plan of 5 Dec 2026, S1): its slot at the schedule's hour is the day's deep run, exactly as a
        // DAILY slot with its Mode; every other slot is an hourly cycle with the schedule's own CycleMode (SHADOW when none is
        // stored: never more than measuring by default). A PTT AVM row (stored by hand) still runs its deep slot as today and
        // starts no hourly cycle.
        var cycle = FullStockReconcileCycles.ForSlot(schedule.Frequency, schedule.Hour, slot);
        var openRun = skipped is null
            ? await db.FullStockReconcileRuns.Where(x => x.TenantId == schedule.TenantId && x.ConnectionId == schedule.ConnectionId
                && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused))
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        // The deep run is never dropped for an hourly cycle still open: a cycle that has sent nothing yet (or is paused) is closed
        // at once; one sending its batches is waited for (the slot stays due) at most DeepRunWait, then closed too.
        if (openRun is { Cycle: FullStockReconcileCycles.Hourly } && cycle is null && FullStockReconcilePolicy.SubDaily(schedule.Frequency))
        {
            var sending = openRun.Status == FullStockReconcilePolicy.Running && openRun.Phase == FullStockReconcilePhases.Send && openRun.Cursor > 0;
            if (sending && now - slot < DeepRunWait) { await transaction.RollbackAsync(cancellationToken); db.ChangeTracker.Clear(); return false; }
            await CancelRunAsync(db, openRun, connection, FullStockReconcilePolicy.HourlyClosedForDeepRun, now, cancellationToken);
            openRun = null;
        }
        // A paused deep run is a lasting hold (WritePermission's PausedRun); a running run or a paused hourly cycle is only a moment's.
        var pausedDeepRun = openRun is { Status: FullStockReconcilePolicy.Paused, Cycle: null };
        if (openRun is not null) skipped = FullStockReconcilePolicy.SkippedOpenRunReason;
        var mode = FullStockReconcileModes.Parse(schedule.Mode) ?? FullStockReconcileModes.Full;
        if (connection is not null) mode = FullStockReconcileModes.Effective(connection.PlatformCode, mode);
        var cycleSends = true;
        if (cycle is not null)
        {
            mode = FullStockReconcileModes.ParseCycle(schedule.CycleMode) ?? FullStockReconcileModes.DefaultCycle;
            // An hourly cycle sends only in DIFF (SHADOW measures), and not where the schedule's frequency refuses it (PTT AVM).
            cycleSends = mode == FullStockReconcileModes.Diff && (connection is null || FullStockReconcilePolicy.SubDailyRefusal(connection.PlatformCode, schedule.Frequency, mode) is null);
            if (skipped is null) skipped = FullStockReconcilePolicy.SubDailyRefusal(connection!.PlatformCode, schedule.Frequency, mode);
            // K8: a cycle never starts while the connection's catalogue read quota is full right now (the worker's own record
            // of its buckets, QuotaPressure: a read waiting for a token past the saturation time). No percentage of the quota
            // is known anywhere (bucket capacities live in the adapters), so "below 50 % headroom" cannot be measured.
            if (skipped is null && ReadQuotaFull(connection!.Id, now)) skipped = FullStockReconcilePolicy.SkippedQuotaReason;
        }
        // Write gates (ARC-012 F4): every slot is also decided by WritePermission's schedule stage, which can only skip one that would send.
        var slotRefusal = await WriteGateDecision.ReconcileSlotAsync(db, configuration, schedule, connection, openRun, cycle is not null, global, !gateClosed && !pausedDeepRun && cycleSends, cancellationToken);
        skipped ??= slotRefusal;
        if (skipped is null && mode != FullStockReconcileModes.Full)
        {
            // SHADOW and DIFF (plan of 2 Dec 2026, §1.1): the run opens in READ with no plan; its first round opens the read,
            // and the plan is made from the read (FullStockReconcileNightly). A connection with no active offer starts nothing.
            if (await AnyCandidateAsync(db, schedule.TenantId, connection!.Id, cancellationToken))
            {
                var run = NewNightlyRun(schedule.TenantId, connection.Id, mode, FullStockReconcilePolicy.ScheduledTrigger, null, $"schedule:{slot:yyyyMMddHHmm}", BatchSize(configuration, connection.PlatformCode), now);
                run.Cycle = cycle;
                db.FullStockReconcileRuns.Add(run);
                await QueueRoundAsync(db, run, FullStockReconcilePolicy.RunCorrelation(run.Id), now, now, null, cancellationToken);
            }
            else skipped = FullStockReconcilePolicy.SkippedNothingReason;
        }
        else if (skipped is null)
        {
            var plan = await PlanAsync(db, schedule.TenantId, connection!, cancellationToken);
            await RecordDraftHeldAsync(db, schedule.TenantId, connection!.Id, plan, now, cancellationToken);
            if (plan.Units.Count > 0)
            {
                var (held, heldReason) = await ScheduledHoldsAsync(db, schedule.TenantId, connection, plan, configuration, now, cancellationToken);
                var run = NewRun(schedule.TenantId, connection.Id, plan, FullStockReconcilePolicy.ScheduledTrigger, null, $"schedule:{slot:yyyyMMddHHmm}", BatchSize(configuration, connection.PlatformCode), now,
                    heldPrices: held, heldReason: heldReason);
                db.FullStockReconcileRuns.Add(run);
                await QueueRoundAsync(db, run, FullStockReconcilePolicy.RunCorrelation(run.Id), now, now, null, cancellationToken);
            }
            else skipped = FullStockReconcilePolicy.SkippedNothingReason;
        }
        schedule.LastSkippedAt = skipped is null ? null : now;
        schedule.LastSkipReason = skipped;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return true;
    }

    // The scheduled price rules of a plan (the nightly rule of 2 Dec 2026): what it holds and why, with the guard's notice
    // once per held set and PTT AVM's notice for the products it leaves out. The first-ever prices only show on the flow row.
    internal static async Task<(IReadOnlyCollection<Guid> Held, string? Reason)> ScheduledHoldsAsync(AppDbContext db, Guid tenantId,
        PlatformConnection connection, Plan plan, IConfiguration configuration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (held, heldReason, tripped) = ScheduledPriceHolds(plan, connection.PlatformCode, configuration);
        if (tripped)
            await NotifyAsync(db, tenantId, connection.Id, connection, FullStockReconcilePolicy.HeldSetKey(connection.Id, "price-guard", held), PanelNotificationSeverities.Warning, FullStockReconcilePolicy.PriceGuardTitle,
                FullStockReconcilePolicy.PriceGuardMessage(plan.PriceChanges, plan.PriceChangeLargestShare), now, cancellationToken);
        // PTT AVM leaves held products out entirely: one notice for the same held set, not one every night.
        else if (IsPttAvm(connection.PlatformCode) && held.Count > 0)
            await NotifyAsync(db, tenantId, connection.Id, connection, FullStockReconcilePolicy.PttHeldKey(connection.Id, held), PanelNotificationSeverities.Warning, FullStockReconcilePolicy.PriceGuardTitle,
                FullStockReconcilePolicy.PttHeldMessage(held.Count), now, cancellationToken);
        return (held, heldReason);
    }

    // Whether the connection has an offer a run could plan (active, on a non-draft card).
    internal static Task<bool> AnyCandidateAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        (from offer in db.ChannelOffers.AsNoTracking()
         join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
         join product in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { product.TenantId, ProductId = product.Id }
         where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE" && product.Status != ProductStatus.Draft
         select offer.Id).AnyAsync(cancellationToken);

    // A SHADOW or DIFF run: it opens in READ with no plan (its plan is made from the read) and sends stock with price.
    internal static FullStockReconcileRun NewNightlyRun(Guid tenantId, Guid connectionId, string mode, string trigger, Guid? actorUserId, string requestKey, int batchSize, DateTimeOffset now)
    {
        var run = NewRun(tenantId, connectionId, new Plan([], [], [], []), trigger, actorUserId, requestKey, batchSize, now);
        run.Mode = mode;
        run.Phase = FullStockReconcilePhases.Read;
        run.PhaseChangedAt = now;
        return run;
    }

    // Whether a run holds and checks prices by the nightly rule: every scheduled run (as before), and a DIFF run started by
    // hand (the owner never saw a summary of what it sends), also when it fell back to the full plan and in its Eksikleri Gönder.
    // FULL and SHADOW runs started by hand are unchanged (they send what Başlat's summary showed).
    internal static bool NightlyPriceRules(FullStockReconcileRun run) =>
        run.Trigger == FullStockReconcilePolicy.ScheduledTrigger || run.Mode == FullStockReconcileModes.Diff;

    // A batch of a DIFF run that sends its difference set: a Hepsiburada listing whose stock Hepsiburada keeps goes with its
    // price alone (K-1).
    internal static bool SendsFulfilledPrice(FullStockReconcileRun run, string platformCode) =>
        run.Mode == FullStockReconcileModes.Diff && run.FallbackReason is null && string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase);

    // The watchdog for one running run: cancelled when its connection is no longer eligible, its late round brought forward,
    // a round queued when it has none. How many changes it made. A SHADOW or DIFF run outside its SEND phase waits on purpose
    // (its read, the proof's delay): its round is not brought forward.
    private static async Task<int> WatchRunAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run, bool global, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var changed = 0;
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.Id == run.ConnectionId, cancellationToken);
        var open = connection is not null && await AutomaticPriceStockWrites.IsOpenAsync(db, run.TenantId, run.ConnectionId, cancellationToken);
        var skip = connection is null ? "Bağlantı bulunamadı." : SkipReason(connection, open, global);
        if (skip is not null)
        {
            await CancelRunAsync(db, run, connection, skip, now, cancellationToken);
            return 1;
        }
        // A round queued by the fixed 15-minute pace before 2 Dec 2026 is brought forward to the new pace.
        var roundPrefix = FullStockReconcilePolicy.RoundPrefix(run.Id);
        var late = (now + LongestRoundWait(configuration, connection!.PlatformCode)).ToUniversalTime();
        var dueNow = now.ToUniversalTime();
        var sending = run.Phase is null or FullStockReconcilePhases.Send;
        if (sending && await db.IntegrationJobs.Where(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.StockReconciliation && x.JobDedupKey.StartsWith(roundPrefix)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.AvailableAt > late)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableAt, dueNow), cancellationToken) > 0)
            changed++;
        var before = db.ChangeTracker.Entries<IntegrationJob>().Count(entry => entry.State == EntityState.Added);
        await QueueRoundAsync(db, run, FullStockReconcilePolicy.RunCorrelation(run.Id), now, now, null, cancellationToken);
        if (db.ChangeTracker.Entries<IntegrationJob>().Count(entry => entry.State == EntityState.Added) > before)
        {
            await db.SaveChangesAsync(cancellationToken);
            changed++;
        }
        return changed;
    }

    // Kalan Süre from the run's own pace once two batches have finished (FullStockReconcilePolicy.RemainingMinutes). The units
    // of the batch still on its way are not done yet; a paused run's time is counted up to its pause.
    internal static FullStockReconcileRunView View(FullStockReconcileRun run, DateTimeOffset now, double minutesPerBatch)
    {
        var open = run.Status is FullStockReconcilePolicy.Running or FullStockReconcilePolicy.Paused;
        var done = run.CurrentJobId is null ? run.Cursor : Math.Max(0, run.Cursor - Math.Min(run.BatchSize, run.Cursor));
        // Paused time does not count: up to the pause while paused, without the earlier pauses (PausedSeconds).
        var end = run.Status == FullStockReconcilePolicy.Running ? now : run.PausedAt ?? run.UpdatedAt;
        var elapsed = end - run.CreatedAt - TimeSpan.FromSeconds(run.PausedSeconds);
        return new(run.Id, run.ConnectionId, run.Status, run.Trigger, run.PlannedCount, run.ZeroCount, run.NeverSentCount, run.UnitCount,
            run.ProcessedCount, run.SentCount, run.AppliedCount, run.RejectedCount, run.UnknownCount, run.SkippedCount,
            open ? FullStockReconcilePolicy.RemainingMinutes(run.UnitCount, done, run.BatchSize, elapsed, minutesPerBatch) : 0,
            run.PauseReason, run.CreatedAt, run.CompletedAt, run.PriceMode, run.PriceHeldCount, run.PriceHeldReason, run.PaceHalved, run.MissingCount, run.RecoveryRunId,
            run.Mode, run.Mode == FullStockReconcileModes.Full ? null : FullStockReconcileNightly.View(run));
    }

    // Owner decision of 2 Dec 2026: a marketplace connection without a stored schedule gets the daily default when its
    // automatic writes are first switched on (the migration gave every existing connection one). A saved one is never touched.
    internal static async Task EnsureDefaultScheduleAsync(AppDbContext db, Guid tenantId, Guid connectionId, string platformCode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!Platforms.Contains(platformCode.ToUpperInvariant())) return;
        if (db.FullStockReconcileSchedules.Local.Any(x => x.TenantId == tenantId && x.ConnectionId == connectionId)) return;
        if (await db.FullStockReconcileSchedules.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken)) return;
        // A STAGE or test connection gets no default (Shopify keeps no environment of its own).
        var environment = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.Environment).SingleOrDefaultAsync(cancellationToken);
        if (environment != "PRODUCTION" && !string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)) return;
        var (hour, minute) = FullStockReconcilePolicy.DefaultTime(platformCode);
        // Never the slot that already passed today: it counts as used, the first run comes at the next slot.
        db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            Frequency = FullStockReconcilePolicy.Daily,
            Hour = hour,
            Minute = minute,
            DayOfWeek = 1,
            UpdatedAt = now,
            LastStartedAt = FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Daily, hour, 1, null, now, minute)
        });
    }

    // One shared bell notice ("job-alert:" key, listed with the job alerts), written once per key.
    internal static Task NotifyAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, string key, string severity, string title, string message, DateTimeOffset now,
        CancellationToken cancellationToken, ServerNotices.Repeat repeat = ServerNotices.Repeat.Keep) =>
        NotifyAsync(db, run.TenantId, run.ConnectionId, connection, key, severity, title, message, now, cancellationToken, repeat);

    internal static Task NotifyAsync(AppDbContext db, Guid tenantId, Guid connectionId, PlatformConnection? connection, string key, string severity, string title, string message, DateTimeOffset now,
        CancellationToken cancellationToken, ServerNotices.Repeat repeat = ServerNotices.Repeat.Keep)
    {
        var platformCode = connection?.PlatformCode.ToUpperInvariant();
        var store = connection?.DisplayName;
        var href = $"/integrations?baglanti={connectionId:D}&sekme=akis&ac=tam-uzlastirma";
        var payload = JsonSerializer.Serialize(new
        {
            id = key,
            message,
            kind = severity == PanelNotificationSeverities.Success ? "success" : "warning",
            createdAt = now,
            read = false,
            title,
            operation = "Stok ve Fiyat Kontrolü",
            href,
            actionLabel = "Bağlantıya Git",
            platformCode,
            connectionId = connectionId.ToString("D"),
            storeName = store,
            groupKey = key,
            recorded = true,
            source = "Otomatik"
        }, NoticeJson);
        return ServerNotices.WriteAsync(db, new ServerNotices.Notice(tenantId, key, severity, JobFailureAlertPolicy.Category, title, message,
            href, "Bağlantıya Git", platformCode, store, Payload: payload, At: now), repeat, cancellationToken);
    }
}
