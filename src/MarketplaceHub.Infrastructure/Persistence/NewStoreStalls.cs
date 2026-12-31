using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a firm's store still lacks after the time each step takes (owner, 31 Dec 2026: no new store may stay half set up without the
// installation noticing): it did not open, its first reads or its products did not come in, linked variants have no offer, the first send did
// not start or left variants out, Trendyol's webhook was not set up. The Admin Paneli's bell tells it once a store, step and week
// (TenantHealthReader). The steps of the setup are judged for its first two weeks, the offers and what was never sent for as long as the
// store sends; what its owner switched off is no stall. Orders that are not read once the first read is over: OrderReadStalls. Read only.
internal static class NewStoreStalls
{
    public sealed record Stall(PlatformConnection Store, string Step, int Count = 0);

    public static readonly TimeSpan NewFor = TimeSpan.FromDays(14);
    public static readonly TimeSpan OpensWithin = TimeSpan.FromHours(2);
    // Trendyol's brand list alone takes up to an hour and starts over with a release.
    public static readonly TimeSpan ReadsWithin = TimeSpan.FromHours(4);
    // The import and the mapping are started by a person.
    public static readonly TimeSpan MappedWithin = TimeSpan.FromHours(24);
    // The catch-up pass runs every 15 minutes, and may read the store's prices first (LateOfferPrices).
    public static readonly TimeSpan OffersWithin = TimeSpan.FromHours(3);
    public static readonly TimeSpan SendStartsWithin = TimeSpan.FromHours(2);
    // The nightly full check sends every offer, so one opened as sent is carried by the next night at the latest.
    public static readonly TimeSpan SentWithin = TimeSpan.FromHours(26);
    private const int MostUnsent = 500;

    private static readonly JobStatus[] Open = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];
    private static readonly JobStatus[] Failed = [JobStatus.Dead, JobStatus.Blocked, JobStatus.ManualReview];

    // Runs in a scope of the tenant (CreateTenantScope).
    public static async Task<IReadOnlyList<Stall>> FindAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stores = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Environment == "PRODUCTION" && x.ReopenState == null && (x.Status == ConnectionStatus.Active || x.OpeningState != null && x.Status != ConnectionStatus.Deleted))
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var stalls = new List<Stall>();
        foreach (var store in stores.Where(store => ActiveIntegrationScope.IsMarketplace(store.PlatformCode)))
        {
            if (store.Status != ConnectionStatus.Active)
            {
                if (store.OpeningState == ConnectionOpeningStates.New && Waits(store.ConnectedAt, OpensWithin)) stalls.Add(new(store, NewStoreSetupSteps.Opening));
                continue;
            }
            var reads = await FirstReadsAsync(db, store, cancellationToken);
            // A store connected before the panel kept that time is as old as its oldest first read.
            var connected = store.ConnectedAt ?? (reads.Count == 0 ? null : reads.Min(read => (DateTimeOffset?)read.CreatedAt));
            if (Waits(connected, TimeSpan.Zero))
            {
                if (reads.GroupBy(read => read.Step).Any(step => step.MaxBy(read => read.CreatedAt) is { } last && (Failed.Contains(last.Status) || Open.Contains(last.Status) && now - last.CreatedAt > ReadsWithin)))
                    stalls.Add(new(store, NewStoreSetupSteps.Reads));
                if (FirstSendOf(store, connected) is { } step) stalls.Add(new(store, step));
                if (Waits(connected, OpensWithin) && await NewStoreWebhook.WaitsAsync(db, store, cancellationToken)) stalls.Add(new(store, NewStoreSetupSteps.Webhook));
            }
            if (store.FirstSendState is not null || !await SendsAsync(db, store, cancellationToken)) continue;
            if (await WithoutOfferAsync(db, store, now, cancellationToken) is > 0 and var missing) stalls.Add(new(store, NewStoreSetupSteps.Offers, missing));
            if (await NeverSentAsync(db, store, now, cancellationToken) is > 0 and var unsent) stalls.Add(new(store, NewStoreSetupSteps.Unsent, unsent));
        }
        return stalls;

        bool Waits(DateTimeOffset? since, TimeSpan longerThan) => since is { } from && now - from > longerThan && now - from <= NewFor;

        string? FirstSendOf(PlatformConnection store, DateTimeOffset? connected) => store switch
        {
            { FirstSendState: FirstSendStates.Orders or FirstSendStates.Products } => Waits(connected, MappedWithin) ? NewStoreSetupSteps.Products : null,
            { FirstSendState: FirstSendStates.Scheduled, FirstSendAt: null } => NewStoreSetupSteps.Approval,
            { FirstSendState: FirstSendStates.Scheduled or FirstSendStates.Starting, FirstSendAt: { } at } => now - at > SendStartsWithin ? NewStoreSetupSteps.FirstSend : null,
            _ => null
        };
    }

    private sealed record FirstRead(string Step, JobStatus Status, DateTimeOffset CreatedAt);

    // The first reads of the store's newest opening: an earlier one's were cancelled or read again with it.
    private static async Task<List<FirstRead>> FirstReadsAsync(AppDbContext db, PlatformConnection store, CancellationToken cancellationToken)
    {
        var prefix = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{store.Id:N}:";
        var types = ActivationBootstrapJobTypes.All;
        var rows = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == store.TenantId && types.Contains(job.JobType) && job.ConnectionId == store.Id && job.JobDedupKey.StartsWith(prefix) && job.Status != JobStatus.Cancelled)
            .Select(job => new { job.JobDedupKey, job.Status, job.CreatedAt }).ToListAsync(cancellationToken);
        // activation-bootstrap:{store}:{version}:{step}
        return [.. rows.Select(row => new FirstRead(string.Join(':', row.JobDedupKey[prefix.Length..].Split(':').Skip(1)), row.Status, row.CreatedAt))];
    }

    // Its automatic price and stock sending is on.
    private static async Task<bool> SendsAsync(AppDbContext db, PlatformConnection store, CancellationToken cancellationToken)
    {
        string[] writes = [MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock];
        return ConnectionSettings.ExternalWritesEnabled(store.SettingsJson)
            && await db.ConnectionSyncPolicies.CountAsync(row => row.TenantId == store.TenantId && row.ConnectionId == store.Id && writes.Contains(row.ResourceType) && row.Enabled, cancellationToken) == writes.Length;
    }

    private static async Task<int> WithoutOfferAsync(AppDbContext db, PlatformConnection store, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!PanelPriceOfferPolicy.OpensOffers(store.PlatformCode)) return 0;
        var candidates = await PanelPriceOffers.CandidatesAsync(db, store.TenantId, store.Id, cancellationToken);
        if (candidates.Count == 0) return 0;
        var links = await db.MarketplaceVariantLinks.AsNoTracking().Where(link => link.TenantId == store.TenantId && link.ConnectionId == store.Id).Select(link => new { link.VariantId, link.Id }).ToListAsync(cancellationToken);
        var fresh = links.Where(link => !PanelPriceOffers.MadeBefore(link.Id, now - OffersWithin)).Select(link => link.VariantId).ToHashSet();
        return PanelPriceOffers.Count(store.PlatformCode, [.. candidates.Where(candidate => !fresh.Contains(candidate.VariantId))]).Openable;
    }

    // Offers no send ever confirmed although the full check would carry them. A nightly check that sends only the differences leaves an equal
    // offer unsent for good and reports its own differences (FullStockReconcileIssues), so only a full one is judged.
    private static async Task<int> NeverSentAsync(AppDbContext db, PlatformConnection store, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!await db.FullStockReconcileSchedules.AnyAsync(x => x.TenantId == store.TenantId && x.ConnectionId == store.Id && x.Frequency != FullStockReconcilePolicy.Off && x.Mode == FullStockReconcileModes.Full
            && x.UpdatedAt < now - SentWithin, cancellationToken)) return 0;
        var offers = await db.ChannelOffers.AsNoTracking().Where(offer => offer.TenantId == store.TenantId && offer.ConnectionId == store.Id && offer.Status == "ACTIVE" && offer.LastSentAt == null)
            .Select(offer => new { offer.Id, offer.VariantId }).ToListAsync(cancellationToken);
        var old = offers.Where(offer => PanelPriceOffers.MadeBefore(offer.Id, now - SentWithin)).Select(offer => offer.VariantId).Order().Take(MostUnsent).ToArray();
        if (old.Length == 0) return 0;
        var plan = await FullStockReconcileRuns.PlanAsync(db, store.TenantId, store, cancellationToken, old);
        return plan.Lines.Count(line => line.LastSentAt is null);
    }
}
