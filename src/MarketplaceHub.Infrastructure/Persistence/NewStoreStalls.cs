using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a firm's store still lacks after the time each step takes (owner, 31 Dec 2026: no new store may stay half set up without the
// installation noticing): it did not open, its first reads or its products did not come in, linked variants have no offer, the first send did
// not start or left variants out, Trendyol's webhook was not set up. The Admin Paneli's bell tells it once a store, step and week
// (TenantHealthReader). The opening, the first reads and the webhook are judged for the store's first two weeks, the sending for as long as
// it is on: what its owner switched off is no stall. Orders that are not read once the first read is over: OrderReadStalls. Read only.
internal static class NewStoreStalls
{
    public sealed record Stall(PlatformConnection Store, string Step, int Count = 0);

    public static readonly TimeSpan NewFor = TimeSpan.FromDays(14);
    public static readonly TimeSpan OpensWithin = TimeSpan.FromHours(2);
    // Trendyol's brand list alone takes up to an hour and starts over with a release.
    public static readonly TimeSpan ReadsWithin = TimeSpan.FromHours(4);
    // The import and the mapping are started by a person.
    public static readonly TimeSpan MappedWithin = TimeSpan.FromHours(24);
    // A product read that just ended leads the first send on with the next pass.
    public static readonly TimeSpan ReadEndsWithin = TimeSpan.FromHours(2);
    // The catch-up pass runs every 15 minutes, and may read the store's prices first (LateOfferPrices).
    public static readonly TimeSpan OffersWithin = TimeSpan.FromHours(3);
    public static readonly TimeSpan SendStartsWithin = TimeSpan.FromHours(2);
    // The nightly full check sends every offer, so one opened as sent is carried by the next night at the latest.
    public static readonly TimeSpan SentWithin = TimeSpan.FromHours(26);
    private const int MostUnsent = 500;

    private static readonly string[] Writes = [MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock];
    private static readonly string[] ProductReads = [MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ShopifyProductSync, MarketplaceJobTypes.HepsiburadaProductSync, MarketplaceJobTypes.CatalogStructureImport];
    private static readonly JobStatus[] Open = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];
    private static readonly JobStatus[] Failed = [JobStatus.Dead, JobStatus.Blocked, JobStatus.ManualReview];

    // Every step but the unsent offers. Runs in a scope of the tenant (CreateTenantScope).
    public static async Task<IReadOnlyList<Stall>> FindAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stalls = new List<Stall>();
        foreach (var store in await StoresAsync(db, tenantId, cancellationToken))
        {
            if (store.Status != ConnectionStatus.Active)
            {
                if (IsNew(store.ConnectedAt, OpensWithin)) stalls.Add(new(store, NewStoreSetupSteps.Opening));
                continue;
            }
            var reads = await FirstReadsAsync(db, store, cancellationToken);
            // A store connected before the panel kept that time is as old as its oldest first read.
            var connected = store.ConnectedAt ?? (reads.Count == 0 ? null : reads.Min(read => (DateTimeOffset?)read.CreatedAt));
            if (IsNew(connected, TimeSpan.Zero) && StandStill(reads, now)) stalls.Add(new(store, NewStoreSetupSteps.Reads));
            if (!ConnectionSettings.ExternalWritesEnabled(store.SettingsJson)) continue;
            if (IsNew(connected, OpensWithin) && await NewStoreWebhook.WaitsAsync(db, store, cancellationToken)) stalls.Add(new(store, NewStoreSetupSteps.Webhook));
            if (store.FirstSendState is null)
            {
                // Opened again a moment ago: the catch-up pass has not come by since.
                if (!(LastOpening(reads) > now - OffersWithin) && await SendsSinceAsync(db, store, cancellationToken) is not null && await WithoutOfferAsync(db, store, now, cancellationToken) is > 0 and var missing)
                    stalls.Add(new(store, NewStoreSetupSteps.Offers, missing));
            }
            else if (await FirstSendAsync(db, store, LastOpening(reads) is { } opened && !(connected > opened) ? opened : connected, now, cancellationToken) is { } step) stalls.Add(new(store, step));
        }
        return stalls;

        bool IsNew(DateTimeOffset? since, TimeSpan longerThan) => since is { } from && now - from > longerThan && now - from <= NewFor;
    }

    // The offers no send ever confirmed although the nightly full check would carry them. A check that sends only the differences leaves an equal
    // offer unsent for good and reports its own differences (FullStockReconcileIssues), and a weekly one takes its week: neither is judged.
    // Switching the sending on forgets what was confirmed before it, so it counts from there. told: the stores it was already told of; the
    // send's own plan is costlier than the other steps, so it is not made for them.
    public static async Task<IReadOnlyList<Stall>> FindUnsentAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, IReadOnlySet<Guid> told, CancellationToken cancellationToken)
    {
        var (stalls, before) = (new List<Stall>(), now - SentWithin);
        foreach (var store in (await StoresAsync(db, tenantId, cancellationToken)).Where(store => store is { Status: ConnectionStatus.Active, FirstSendState: null } && !told.Contains(store.Id)))
        {
            if (!ConnectionSettings.ExternalWritesEnabled(store.SettingsJson) || !(await SendsSinceAsync(db, store, cancellationToken) < before)
                || !await db.FullStockReconcileSchedules.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == store.Id && x.Frequency != FullStockReconcilePolicy.Off && x.Frequency != FullStockReconcilePolicy.Weekly
                    && x.Mode == FullStockReconcileModes.Full && x.UpdatedAt < before, cancellationToken)
                || LastOpening(await FirstReadsAsync(db, store, cancellationToken)) > before) continue;
            var offers = await db.ChannelOffers.AsNoTracking().Where(offer => offer.TenantId == tenantId && offer.ConnectionId == store.Id && offer.Status == "ACTIVE" && offer.LastSentAt == null)
                .Select(offer => new { offer.Id, offer.VariantId }).ToListAsync(cancellationToken);
            var old = offers.Where(offer => PanelPriceOffers.MadeBefore(offer.Id, before)).Select(offer => offer.VariantId).Order().Take(MostUnsent).ToArray();
            if (old.Length == 0) continue;
            var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, store, cancellationToken, old);
            if (plan.Lines.Count(line => line.LastSentAt is null) is > 0 and var unsent) stalls.Add(new(store, NewStoreSetupSteps.Unsent, unsent));
        }
        return stalls;
    }

    // The open stores, and the new ones that wait for a passed test: one its owner made passive is neither.
    private static async Task<IReadOnlyList<PlatformConnection>> StoresAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        [.. (await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Environment == "PRODUCTION" && x.ReopenState == null
                && (x.Status == ConnectionStatus.Active || x.OpeningState == ConnectionOpeningStates.New && (x.Status == ConnectionStatus.Draft || x.Status == ConnectionStatus.Verified)))
            .OrderBy(x => x.Id).ToListAsync(cancellationToken)).Where(store => ActiveIntegrationScope.IsMarketplace(store.PlatformCode))];

    private sealed record FirstRead(string Step, int Version, JobStatus Status, DateTimeOffset CreatedAt);

    // The first reads of the store's openings, and the same ones read again by hand ("Verileri Çek", Version -1).
    private static async Task<List<FirstRead>> FirstReadsAsync(AppDbContext db, PlatformConnection store, CancellationToken cancellationToken)
    {
        var (opening, byHand, types) = ($"{MarketplaceJobTypes.ActivationBootstrapPrefix}{store.Id:N}:", ManualReadWait.InitialSyncPrefix(store.Id), ActivationBootstrapJobTypes.All);
        var rows = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == store.TenantId && types.Contains(job.JobType) && job.ConnectionId == store.Id && (job.JobDedupKey.StartsWith(opening) || job.JobDedupKey.StartsWith(byHand)) && job.Status != JobStatus.Cancelled)
            .Select(job => new { job.JobDedupKey, job.Status, job.CreatedAt }).ToListAsync(cancellationToken);
        var reads = new List<FirstRead>();
        foreach (var row in rows)
        {
            var hand = row.JobDedupKey.StartsWith(byHand, StringComparison.Ordinal);
            // {prefix}{store}:{version}:{step}; a longer one is what a list read queued after itself (a category's fields), not a first read.
            var parts = row.JobDedupKey[(hand ? byHand : opening).Length..].Split(':');
            if (hand) reads.Add(new(parts[^1], -1, row.Status, row.CreatedAt));
            else if (parts is [var version, var step] && int.TryParse(version, out var number)) reads.Add(new(step, number, row.Status, row.CreatedAt));
        }
        return reads;
    }

    private static DateTimeOffset? LastOpening(List<FirstRead> reads) => reads.Where(read => read.Version >= 0).Max(read => (DateTimeOffset?)read.CreatedAt);

    // A read of the newest opening that failed or takes too long, unless the same step was read by hand since.
    private static bool StandStill(List<FirstRead> reads, DateTimeOffset now)
    {
        var newest = reads.Where(read => read.Version >= 0).Select(read => read.Version).DefaultIfEmpty(-1).Max();
        return newest >= 0 && reads.Any(read => read.Version == newest && (Failed.Contains(read.Status) || Open.Contains(read.Status) && now - read.CreatedAt > ReadsWithin)
            && !reads.Any(again => again.Version < 0 && again.Step == read.Step && again.Status == JobStatus.Succeeded && again.CreatedAt >= read.CreatedAt));
    }

    // opened: connected, or active again since; null: a store from before that was never opened here, so it is an old one.
    private static async Task<string?> FirstSendAsync(AppDbContext db, PlatformConnection store, DateTimeOffset? opened, DateTimeOffset now, CancellationToken cancellationToken)
    {
        switch (store)
        {
            case { FirstSendState: FirstSendStates.Scheduled, FirstSendAt: null }: return NewStoreSetupSteps.Approval;
            case { FirstSendState: FirstSendStates.Scheduled or FirstSendStates.Starting, FirstSendAt: { } at }: return now - at > SendStartsWithin ? NewStoreSetupSteps.FirstSend : null;
            case { FirstSendState: FirstSendStates.Orders or FirstSendStates.Products } when now - (opened ?? DateTimeOffset.MinValue) > MappedWithin:
                // While the products are read, or after its sending was switched on, a store that was ready waits here again.
                var (day, moment, target) = (now - MappedWithin, now - ReadEndsWithin, store.Id.ToString("D"));
                if (await db.AuditLogs.AsNoTracking().AnyAsync(row => row.TenantId == store.TenantId && row.TargetId == target && row.Action == ConnectionSyncPolicies.WriteSwitchedAuditAction && row.CreatedAt > day, cancellationToken)) return null;
                return await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == store.TenantId && job.ConnectionId == store.Id && ProductReads.Contains(job.JobType)
                    && (job.CreatedAt > moment || job.CompletedAt > moment || Open.Contains(job.Status) && job.CreatedAt > day), cancellationToken) ? null : NewStoreSetupSteps.Products;
            default: return null;
        }
    }

    // Since when both automatic writes are on; null: one is off. Rows from before the panel kept that time are old.
    private static async Task<DateTimeOffset?> SendsSinceAsync(AppDbContext db, PlatformConnection store, CancellationToken cancellationToken)
    {
        var on = await db.ConnectionSyncPolicies.AsNoTracking().Where(row => row.TenantId == store.TenantId && row.ConnectionId == store.Id && Writes.Contains(row.ResourceType) && row.Enabled)
            .Select(row => row.EnabledAt).ToListAsync(cancellationToken);
        return on.Count == Writes.Length ? on.Max(at => at ?? DateTimeOffset.MinValue) : null;
    }

    private static async Task<int> WithoutOfferAsync(AppDbContext db, PlatformConnection store, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!PanelPriceOfferPolicy.OpensOffers(store.PlatformCode)) return 0;
        var candidates = await PanelPriceOffers.CandidatesAsync(db, store.TenantId, store.Id, cancellationToken);
        if (candidates.Count == 0) return 0;
        // A link, a price or a VAT rate that is new has the next passes before it.
        var since = now - OffersWithin;
        var variantIds = candidates.Select(candidate => candidate.VariantId).ToArray();
        var rows = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                          join card in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { card.TenantId, ProductId = card.Id }
                          join model in db.ProductModels.AsNoTracking() on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id } into models
                          from model in models.DefaultIfEmpty()
                          where link.TenantId == store.TenantId && link.ConnectionId == store.Id && variantIds.Contains(link.VariantId)
                          select new { link.VariantId, link.Id, Changed = variant.UpdatedAt > since || card.UpdatedAt > since || model != null && model.UpdatedAt > since }).ToListAsync(cancellationToken);
        var settled = rows.Where(row => !row.Changed && PanelPriceOffers.MadeBefore(row.Id, since)).Select(row => row.VariantId).ToHashSet();
        return PanelPriceOffers.Count(store.PlatformCode, [.. candidates.Where(candidate => settled.Contains(candidate.VariantId))]).Openable;
    }
}
