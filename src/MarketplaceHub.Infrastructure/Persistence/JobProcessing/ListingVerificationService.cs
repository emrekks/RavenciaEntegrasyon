using System.Text.Json;
using System.Text.Json.Serialization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The link verification (LISTING_VERIFY) and the single-code lookups (LISTING_LOOKUP). Both only judge whether the
// marketplace still holds a linked code: they never write products, content, prices or stock. ISLEYICI-9 stage 5 step 1
// (16 Nov 2026): moved out of the job processor as it was; it works for one run of one job (run) on the job's AppDbContext.
internal sealed class ListingVerificationService(
    AppDbContext db,
    IssueRecorder issues,
    SyncCursorStore cursors,
    IProductPort products,
    TimeProvider timeProvider,
    VariantLinkBookkeeping variantLinks,
    CatalogImportService catalogImport,
    OrderIngestionService orderIngestion,
    JobRunContext run)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // What the moved code used from the processor: the same classes and helpers the processor calls.
    private Task RecordIssue(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken) =>
        issues.RecordAsync(tenantId, key, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    private Task ResolveIssue(Guid tenantId, string key, CancellationToken cancellationToken) =>
        issues.ResolveAsync(tenantId, key, timeProvider.GetUtcNow(), cancellationToken);

    private Task<SyncCursor> Cursor(Guid tenantId, Guid connectionId, string resource, CancellationToken cancellationToken) =>
        cursors.GetAsync(tenantId, connectionId, resource, cancellationToken);

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotency) => new(tenantId, connectionId, correlationId, idempotency, timeProvider.GetUtcNow().AddMinutes(2));

    private void TrackRequest() => run.TrackRequest();

    private void TrackReceived(bool changed = true) => run.TrackReceived(changed);

    private void TrackResultFailure(AdapterError? error) => run.TrackResultFailure(error);

    private static string Hash(string value) => TextValues.Sha256Hex(value);

    private static string Short(string? value, int maximum) => CatalogAttributeService.Short(value, maximum);

    private Task<string?> ConnectionPlatformCode(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        orderIngestion.ConnectionPlatformCode(tenantId, connectionId, cancellationToken);

    private Task MarkVariantLinksSeen(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> page, CancellationToken cancellationToken, bool heal = true, DateTimeOffset? fetchedAt = null, bool recordsCreated = false) =>
        variantLinks.MarkVariantLinksSeen(tenantId, connectionId, page, cancellationToken, heal, fetchedAt, recordsCreated);

    private Task CompleteImportedListingProfiles(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> snapshots, CancellationToken cancellationToken) =>
        catalogImport.CompleteImportedListingProfiles(tenantId, connectionId, snapshots, cancellationToken);

    private static IReadOnlySet<string> PttAvmOptionValues(IEnumerable<RemoteCatalogVariant> remoteVariants) => PttAvmVariantMatch.OptionValues(remoteVariants);

    private static IReadOnlyList<string> PttAvmMissingOptionValues(string? localSignature, IReadOnlySet<string> optionValues) => PttAvmVariantMatch.MissingOptionValues(localSignature, optionValues);

    // The scan asks for the largest page any adapter takes; each brings it to its own maximum (n11 250, Trendyol and Pazarama
    // 100, Shopify 5, Hepsiburada 10 or the size its read probe proved). The lookups by a code keep 100.
    private const int ListingScanPageSize = MarketplaceComparisonJob.PageSize;
    private const int ListingVerifyPageSize = 100;
    private const int ListingVerifyPagesPerSlice = 25;
    private static readonly TimeSpan ListingVerifySliceTime = TimeSpan.FromMinutes(4);
    private const int ListingLookupsPerSlice = 20;
    internal const string ListingLookupScanSource = "SCAN";
    internal const string ListingLookupPushSource = "PUSH";
    // "Eşleştirmeyi Dene" on a product (LostLinkLookupService): codes already broken, asked once by the owner.
    internal const string ListingLookupPanelSource = "PANEL";
    // The same press on a product's variants that have no link there: found ones are linked (ModelMatchJob).
    internal const string ListingLookupMatchSource = "MATCH";

    internal sealed record ListingLookupJobPayload(
        Guid ConnectionId,
        IReadOnlyList<Guid> VariantIds,
        string Source,
        bool ObserveOnly = false,
        Guid? RunJobId = null,
        IReadOnlyList<Guid>? NotFoundVariantIds = null,
        int Found = 0,
        int NotFound = 0,
        int Unknown = 0,
        string? RunSummary = null,
        // Written for the owner's press only: the automatic lookups' stored payload has no such field.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? AskedVariantIds = null,
        // Who pressed "Eşleştirmeyi Dene": the links it cuts and the offers it opens are recorded in their name.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? UserId = null,
        // What the press asked for: a link the marketplace says it does not hold is cut. A lookup without it cuts nothing.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CutNotFound = false,
        // Links an earlier press had cut already and this one did not find either.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int StillCut = 0);

    // The variants one press of "Eşleştirmeyi Dene" asked about: AskedVariantIds stays while VariantIds shrinks code by code, so what a
    // closed job still holds there was never asked (a press that failed at once holds nobody back).
    internal static IEnumerable<Guid> AskedByThePress(string payloadJson, bool closed)
    {
        ListingLookupJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<ListingLookupJobPayload>(payloadJson, JsonOptions); }
        catch (JsonException) { return []; }
        var asked = payload?.AskedVariantIds ?? [];
        return closed ? asked.Except(payload?.VariantIds ?? []) : asked;
    }

    // One slice of the scan: up to 25 pages or four minutes, then the job continues from the saved page. Every code on a
    // page counts as seen (archived, passive, draft and pending listings too: they exist). The last page finishes the run.
    internal async Task<JobExecutionResult> VerifyListings(Guid tenantId, Guid connectionId, string correlationId, Guid? jobId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || !ListingVerificationPolicy.Supports(connection.PlatformCode))
            return JobExecutionResult.Blocked("LISTING_VERIFY_UNSUPPORTED", "Bu bağlantıda ürün doğrulama taraması yapılmaz.");
        if (connection.Environment is not ("STAGE" or "PRODUCTION"))
            return JobExecutionResult.Blocked("LISTING_VERIFY_UNSUPPORTED", "Ürün doğrulama taraması yalnız canlı ve test ortamı bağlantılarında yapılır.");
        var runJobId = jobId ?? Guid.CreateVersion7();
        var cursor = await Cursor(tenantId, connectionId, ListingVerificationPolicy.StateCursorResource, cancellationToken);
        var state = ListingVerificationState.Parse(cursor.OpaqueCursor);
        // A second run (a manual start beside the scheduled one) does not restart a run still under way: it is folded into it.
        if (state.RunJobId is { } runningJob && runningJob != runJobId && state.StartedAt is not null
            && await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == runningJob
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken))
            return JobExecutionResult.SuccessWithNote("LISTING_VERIFY_ALREADY_RUNNING", "Bu bağlantının ürün doğrulama taraması zaten sürüyor; bu çalıştırma ona katıldı.");
        if (state.RunJobId != runJobId || state.StartedAt is null) state = state.Begin(runJobId, timeProvider.GetUtcNow());
        var observe = ListingVerificationPolicy.ObservesOnly(connection.PlatformCode, state.CompletedRuns);
        // Counts only: does the colour and size Hepsiburada names for each listing fit the variant it is tied to. Before the run's first page:
        // a job cut here starts again with nothing lost, one cut after the run's end would scan the store twice.
        if (state.Pages == 0 && connection is { PlatformCode: PlatformCodes.Hepsiburada, Environment: "PRODUCTION" })
            await HepsiburadaListingOptionCheck.TryRunAsync(db, products, step => Context(tenantId, connectionId, correlationId, $"{step}:{runJobId:N}"), tenantId, connectionId,
                time => Cursor(tenantId, connectionId, HepsiburadaListingOptionCheck.Resource, time), timeProvider, cancellationToken);
        if (db.Entry(cursor).State == EntityState.Detached) cursor = await Cursor(tenantId, connectionId, ListingVerificationPolicy.StateCursorResource, cancellationToken);
        var sliceStarted = timeProvider.GetUtcNow();
        var slicePages = 0;
        while (true)
        {
            TrackRequest();
            var fetchedAt = timeProvider.GetUtcNow();
            var result = await products.ListCatalogAsync(
                Context(tenantId, connectionId, correlationId, $"listing-verify:{runJobId:N}:{state.Next ?? "0"}"),
                new(state.Next, ListingScanPageSize),
                new ProductReadFilter(null, IncludePendingApproval: true),
                cancellationToken);
            if (!result.IsSuccess)
            {
                TrackResultFailure(result.Error);
                await SaveListingVerifyState(cursor, state, cancellationToken);
                throw JobProcessingException.FromAdapter(result.Error!);
            }
            var page = result.Value!;
            foreach (var _ in page.Items) TrackReceived(changed: false);
            if (page.HasMore && string.IsNullOrWhiteSpace(page.NextCursor))
                throw new InvalidOperationException("Pazar yeri ürün sayfası hasMore=true ancak nextPageToken boş döndü.");
            // A Hepsiburada listing the panel created itself whose approval was never read gets its link from the read that sees it
            // (OwnCreatedListingLinks), before the page's links are marked seen so it is marked with them.
            if (!observe) await OwnCreatedListingLinks.LinkAsync(db, tenantId, connectionId, connection.PlatformCode, page.Items, fetchedAt, cancellationToken);
            if (!observe) await VariantLinkBookkeeping.FillTypedLinkCodesAsync(db, tenantId, connectionId, connection.PlatformCode, page.Items, cancellationToken);
            // An observing run records only when a code was seen; it heals nothing.
            await MarkVariantLinksSeen(tenantId, connectionId, page.Items, cancellationToken, heal: !observe, fetchedAt, recordsCreated: OwnCreatedListingLinks.Supports(connection.PlatformCode));
            if (connection.PlatformCode == PlatformCodes.PttAvm)
            {
                await MarkPttAvmModelLinksSeen(tenantId, connectionId, page.Items, heal: !observe, fetchedAt, cancellationToken);
                if (!observe) await PttAvmCreatedProductCodes.FillAsync(db, tenantId, connectionId, page.Items, cancellationToken);
            }
            // The scan reads every listing, so the products it matched get their listing profile as a product sync gives
            // it (ImportedListingProfiles: local rows only, states UNKNOWN). Without this only the products a sync happened
            // to read since 6 Nov 2026 had one, and the update refused every other linked card (live 9 Nov 2026: 914 of
            // 936 Trendyol-linked products, SLR007VCD among them).
            if (ImportedListingProfiles.Supported(connection.PlatformCode))
            {
                await CompleteImportedListingProfiles(tenantId, connectionId, page.Items, cancellationToken);
                // A failed completion clears the change tracker; the run's state row is read again so it is still saved.
                if (db.Entry(cursor).State == EntityState.Detached) cursor = await Cursor(tenantId, connectionId, ListingVerificationPolicy.StateCursorResource, cancellationToken);
            }
            // An imported card the marketplace was still reviewing: the same lists say how that ended (Trendyol, as in an import).
            if (!observe && PlatformProfile.TryOfIgnoreCase(connection.PlatformCode)?.ListsImportedApprovalState == true)
                await ImportedApprovalStates.SettleWaitingAsync(db, tenantId, connectionId, page.Items, cancellationToken);
            // The fields the approved list shows on each card, for the sends that would leave an unmapped value out (CardAttributeReads).
            await CardAttributeReads.TryRecordAsync(db, tenantId, connectionId, connection.PlatformCode, page.Items, fetchedAt, cancellationToken);
            state = state with { Next = page.HasMore ? page.NextCursor : null, Pages = state.Pages + 1, Received = state.Received + page.Items.Count };
            await SaveListingVerifyState(cursor, state, cancellationToken);
            slicePages++;
            if (!page.HasMore) break;
            if (slicePages >= ListingVerifyPagesPerSlice || timeProvider.GetUtcNow() - sliceStarted >= ListingVerifySliceTime)
                return JobExecutionResult.Continue($"Ürün doğrulama taraması sürüyor: {TurkishNumber.Count(state.Pages)} sayfa, {TurkishNumber.Count(state.Received)} ürün okundu.");
        }
        return await FinishListingVerification(tenantId, connection, state, observe, cancellationToken);
    }

    private async Task SaveListingVerifyState(SyncCursor cursor, ListingVerificationState state, CancellationToken cancellationToken)
    {
        SyncCursorWrites.SetCursor(cursor, state.ToJson());
        cursor.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
    }

    // The links a scan may judge (ListingVerificationRules, shared with the import's variant link bookkeeping).
    private ListingVerificationRules ListingRules => listingRules ??= new ListingVerificationRules(db);
    private ListingVerificationRules? listingRules;

    private IQueryable<MarketplaceVariantLink> VerifiableVariantLinks(Guid tenantId, Guid connectionId) => ListingRules.VerifiableVariantLinks(tenantId, connectionId);

    private IQueryable<MarketplaceVariantLink> JudgeableVariantLinks(Guid tenantId, Guid connectionId) => ListingRules.JudgeableVariantLinks(tenantId, connectionId);

    // An observing run changes no link's health, but it records when each code was seen and asked about (a code with
    // nothing to ask by as unsupported), which the later runs read (scan 2 Dec 2026, UK-5: it used to say nothing changed).
    internal const string ObserveNote = "Bağların sağlık durumu değiştirilmedi; yalnız görülme ve sorgu zamanları kaydedildi.";

    private sealed record UnseenLink(Guid Id, Guid VariantId, string ExternalId, string? ExternalSku, string? ExternalBarcode, string? HealthStatus,
        DateTimeOffset? HealthChangedAt, DateTimeOffset? LastSeenAt, DateTimeOffset? LastLookupAt, string? LastLookupOutcome);

    // The end of a complete scan. With the short-scan guard passed, a code missed for the first time becomes suspect and
    // goes to a single-code lookup the same night; a suspect code missed again whose lookup could not tell (or that has
    // no code to ask by) breaks (NOT_FOUND). Lookups are capped per run; the rest wait for the next scan. An observing
    // run (n11, Pazarama and PTT AVM, first two runs) only records what it would have done.
    private async Task<JobExecutionResult> FinishListingVerification(Guid tenantId, PlatformConnection connection, ListingVerificationState state, bool observe, CancellationToken cancellationToken)
    {
        var connectionId = connection.Id;
        var platform = connection.PlatformCode;
        var startedAt = state.StartedAt!.Value;
        var now = timeProvider.GetUtcNow();
        var candidates = VerifiableVariantLinks(tenantId, connectionId);
        // Both counts in one pass (PRF-013). Counted apart, the "seen" count put LastSeenAt >= startedAt into the plan just
        // after the scan had moved every LastSeenAt past the column's statistics: the planner expected almost no rows and
        // the query took 3-4 s every night (00:42/00:44 UTC on live) instead of a few milliseconds. Here the condition only
        // picks rows to count after the same joins as the plain count. Tagged so the statement is found in the slow log.
        var counts = await candidates.TagWith("ListingVerification.FinishCounts")
            .GroupBy(_ => 1)
            .Select(group => new { Healthy = group.Count(), Seen = group.Count(x => x.LastSeenAt >= startedAt) })
            .SingleOrDefaultAsync(cancellationToken);
        var healthy = counts?.Healthy ?? 0;
        var seen = counts?.Seen ?? 0;
        var listsVariants = ListingVerificationPolicy.ScanListsVariantCodes(platform);
        // PTT AVM's list cannot show variant codes, so its share of seen links proves nothing; its lookups decide alone.
        var complete = listsVariants ? MarketplaceVariantLinkHealth.FullScanCanMarkMissing(seen, healthy) : state.Received > 0;
        var platformName = ListingVerificationPolicy.PlatformName(platform);
        var newlyNotFound = new List<Guid>();
        var firstMisses = 0;
        var secondMisses = 0;
        var queued = new List<Guid>();
        var relookedUp = 0;
        if (healthy > 0 && !complete)
        {
            await RecordIssue(tenantId, $"variant-link-scan-short:{connectionId}", "VARIANT_LINK_SCAN_SHORT",
                $"{platformName} doğrulama taramasında bağlı {TurkishNumber.Count(healthy)} varyant kodunun yalnız {TurkishNumber.Count(seen)} tanesi görüldü; "
                    + $"tarama eksik sayıldı, hiçbir kod kopuk işaretlenmedi ve tekil sorgu yapılmadı.", cancellationToken);
        }
        else if (healthy > 0)
        {
            await ResolveIssue(tenantId, $"variant-link-scan-short:{connectionId}", cancellationToken);
            var unseen = await candidates
                .Where(x => (x.LastSeenAt == null || x.LastSeenAt < startedAt) && (x.HealthChangedAt == null || x.HealthChangedAt < startedAt))
                .Select(x => new UnseenLink(x.Id, x.VariantId, x.ExternalId, x.ExternalSku, x.ExternalBarcode, x.HealthStatus, x.HealthChangedAt, x.LastSeenAt, x.LastLookupAt, x.LastLookupOutcome))
                .ToListAsync(cancellationToken);
            bool Askable(UnseenLink link) => ListingVerificationPolicy.LookupKey(platform, new MarketplaceVariantLink { ExternalId = link.ExternalId, ExternalSku = link.ExternalSku, ExternalBarcode = link.ExternalBarcode }) is not null;
            var unaskable = unseen.Where(link => !Askable(link)).Select(link => link.Id).ToArray();
            var secondMiss = listsVariants
                ? unseen.Where(link => link.HealthStatus == MarketplaceVariantLinkHealth.Suspect
                    && (!Askable(link) || link.LastLookupAt is { } lookedUp && link.HealthChangedAt is { } suspectedAt && lookedUp >= suspectedAt && MarketplaceListingLookupOutcome.Undecided(link.LastLookupOutcome))).ToList()
                : [];
            var firstMiss = listsVariants
                ? unseen.Where(link => link.HealthStatus is null or MarketplaceVariantLinkHealth.Unverified).ToList()
                : [];
            var secondMissIds = secondMiss.Select(link => link.Id).ToHashSet();
            queued = unseen
                .Where(link => !secondMissIds.Contains(link.Id) && Askable(link) && ListingVerificationPolicy.LookupDue(link.LastLookupAt, now))
                .OrderBy(link => link.LastLookupAt.HasValue)
                .ThenBy(link => link.LastSeenAt ?? DateTimeOffset.MinValue)
                .Take(ListingVerificationPolicy.MaxLookupsPerRun)
                .Select(link => link.VariantId)
                .ToList();
            firstMisses = firstMiss.Count;
            secondMisses = secondMiss.Count;
            // A link with no code the marketplace can be asked by is recorded as such, so the two-scan rule decides it.
            if (unaskable.Length > 0)
                await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId && unaskable.Contains(x.Id))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastLookupAt, now).SetProperty(x => x.LastLookupOutcome, MarketplaceListingLookupOutcome.Unsupported), cancellationToken);
            if (!observe)
            {
                var secondIds = secondMissIds.ToArray();
                if (secondIds.Length > 0)
                {
                    await candidates.Where(x => secondIds.Contains(x.Id) && x.HealthStatus == MarketplaceVariantLinkHealth.Suspect && (x.HealthChangedAt == null || x.HealthChangedAt < startedAt))
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound)
                            .SetProperty(x => x.HealthReason, MarketplaceVariantLinkHealth.NotFoundReason)
                            .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
                    newlyNotFound.AddRange(secondMiss.Select(link => link.VariantId));
                }
                var firstIds = firstMiss.Select(link => link.Id).ToArray();
                if (firstIds.Length > 0)
                    await candidates.Where(x => firstIds.Contains(x.Id) && (x.HealthStatus == null || x.HealthStatus == MarketplaceVariantLinkHealth.Unverified) && (x.HealthChangedAt == null || x.HealthChangedAt < startedAt))
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Suspect)
                            .SetProperty(x => x.HealthReason, MarketplaceVariantLinkHealth.MissedByScanReason)
                            .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
                // A Hepsiburada link that waited for its listing through the whole approval window and this complete scan
                // still did not show: the wait ends as SUSPECT with that reason (sent again, judged like any other).
                var pendingSince = now - HepsiburadaListingPendingPolicy.Window;
                await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.HealthStatus == MarketplaceVariantLinkHealth.ListingPending
                        && x.HealthChangedAt != null && x.HealthChangedAt < pendingSince && (x.LastSeenAt == null || x.LastSeenAt < startedAt))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Suspect)
                        .SetProperty(x => x.HealthReason, HepsiburadaListingPendingPolicy.WindowExpiredReason)
                        .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
            }
        }
        // A code already NOT_FOUND gets no price or stock (SkipsPush), so only a lookup can heal one the marketplace lists
        // again: each is asked again at most once a night, after the new suspects and inside the same cap. A twice-refused
        // code (REJECTED) is left out of every bulk send and so cannot heal by an accepted one either: it is asked the same
        // way (plan 2 Dec 2026, stage 2), and a listing the lookup finds heals it (MarkSeen) and closes its issue.
        var room = ListingVerificationPolicy.MaxLookupsPerRun - queued.Count;
        if (room > 0 && (healthy > 0 ? complete : state.Received > 0))
        {
            var askedBefore = now - ListingVerificationPolicy.NotFoundRelookupSpacing;
            var broken = await JudgeableVariantLinks(tenantId, connectionId)
                .Where(x => (x.HealthStatus == MarketplaceVariantLinkHealth.NotFound || x.HealthStatus == MarketplaceVariantLinkHealth.Rejected
                        // Cut by a lookup, not by the owner: asked like the other lost ones.
                        || x.HealthStatus == MarketplaceVariantLinkHealth.Unlinked && x.HealthReason!.StartsWith(MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix))
                    && (x.LastLookupAt == null || x.LastLookupAt < askedBefore)
                    && (x.LastSeenAt == null || x.LastSeenAt < startedAt))
                .OrderBy(x => x.LastLookupAt != null).ThenBy(x => x.LastLookupAt)
                .Select(x => new { x.VariantId, x.ExternalId, x.ExternalSku, x.ExternalBarcode })
                .Take(room * 2)
                .ToListAsync(cancellationToken);
            var relookups = broken
                .Where(link => ListingVerificationPolicy.LookupKey(platform, new MarketplaceVariantLink { ExternalId = link.ExternalId, ExternalSku = link.ExternalSku, ExternalBarcode = link.ExternalBarcode }) is not null)
                .Select(link => link.VariantId)
                .Take(room)
                .ToList();
            relookedUp = relookups.Count;
            queued.AddRange(relookups);
        }

        // The import's notice of codes not found (MarkMissingVariantLinks) ends here too: this scan is what sees them again.
        if (!observe) await variantLinks.CloseNotFoundNoticeAsync(tenantId, connectionId, cancellationToken);

        var completedRun = state.CompletedRuns + 1;
        var summary = observe
            ? $"{platformName} doğrulama taraması (gözlem {completedRun}/{ListingVerificationPolicy.ObserveOnlyRuns}): {TurkishNumber.Count(state.Received)} ürün okundu, "
                + $"bağlı {TurkishNumber.Count(healthy)} koddan {TurkishNumber.Count(seen)} tanesi görüldü"
                + (complete ? $"; {TurkishNumber.Count(firstMisses)} kod şüpheli, {TurkishNumber.Count(secondMisses)} kod bulunamadı işaretlenecekti, "
                    + $"{TurkishNumber.Count(queued.Count)} kod tekil sorguya alındı ({TurkishNumber.Count(relookedUp)} tanesi bulunamadı kodun yeniden sorgusu)." : "; tarama eksik sayıldı.")
                + " " + ObserveNote
            : $"{platformName} doğrulama taraması: {TurkishNumber.Count(state.Received)} ürün okundu, bağlı {TurkishNumber.Count(healthy)} koddan {TurkishNumber.Count(seen)} tanesi görüldü"
                + (complete
                    ? $"; {TurkishNumber.Count(firstMisses)} kod ilk kez görülmedi, {TurkishNumber.Count(newlyNotFound.Count)} kod bulunamadı işaretlendi, "
                        + $"{TurkishNumber.Count(queued.Count)} kod tekil sorguya alındı ({TurkishNumber.Count(relookedUp)} tanesi bulunamadı kodun yeniden sorgusu)."
                    : "; tarama eksik sayıldı, hiçbir kod işaretlenmedi.");
        if (observe) await RecordIssue(tenantId, $"listing-verify-observe:{connectionId}", "LISTING_VERIFY_OBSERVE", summary, cancellationToken);
        // The first run that marks states ends the observe-only period: its notice describes nothing any more (scan 23 Nov
        // 2026: three stayed open after ten runs). Only the marketplaces that have an observe period ever wrote one.
        else if (ListingVerificationPolicy.ObservesOnly(platform, 0)) await ResolveIssue(tenantId, $"listing-verify-observe:{connectionId}", cancellationToken);
        var cursor = await Cursor(tenantId, connectionId, ListingVerificationPolicy.StateCursorResource, cancellationToken);
        // A short scan (codes not judged) is not a full one: the day's run is queued again and the health shows it.
        SyncCursorWrites.SetCursor(cursor, state.Complete(now, full: healthy == 0 || complete).ToJson());
        cursor.BumpVersion();
        if (queued.Count > 0)
        {
            // One lookup job per run; the run's summary waits for its answers so the seller gets one notice.
            var payload = new ListingLookupJobPayload(connectionId, queued, ListingLookupScanSource, observe, state.RunJobId, newlyNotFound, RunSummary: summary);
            await AddListingLookupJobAsync(tenantId, connectionId, $"listing-lookup:{connectionId:N}:scan:{state.RunJobId:N}", payload, timeProvider.GetUtcNow(), cancellationToken);
        }
        else if (!observe && newlyNotFound.Count > 0)
            await RecordListingNotFoundSummary(tenantId, connectionId, platform, newlyNotFound, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return JobExecutionResult.SuccessWithNote(observe ? "LISTING_VERIFY_OBSERVED" : "LISTING_VERIFY_COMPLETED", summary);
    }

    // J4 (KUYRUK-8): a lookup with this key in any state is the lookup. The scan's key names its run, which a run that
    // completed but whose job ran again (a worker stopped after the save, before the job closed) reaches a second time:
    // it used to add the same key again and fail on the unique index on every retry.
    internal async Task<bool> AddListingLookupJobAsync(Guid tenantId, Guid connectionId, string dedup, ListingLookupJobPayload payload, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload);
        var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ListingLookup, json, dedup, $"listing-lookup:{connectionId:N}", now)
        {
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ListingLookup, userInitiated: false),
            CreatedAt = now
        }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
        return enqueued.Created;
    }

    // Codes a price/stock answer refused as unknown are asked about at once, one lookup job per variant; a variant
    // already asked within the last hours (or waiting for its lookup) is not asked again.
    internal async Task QueueListingLookupsForRefusedCodes(Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Count == 0) return;
        var now = timeProvider.GetUtcNow();
        var ids = variantIds.ToArray();
        var due = (await db.MarketplaceVariantLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
                .Select(x => new { x.VariantId, x.LastLookupAt })
                .ToListAsync(cancellationToken))
            .Where(x => ListingVerificationPolicy.LookupDue(x.LastLookupAt, now))
            .Select(x => x.VariantId)
            .ToList();
        if (due.Count == 0) return;
        // n11, Pazarama and PTT AVM in their first two verification runs only record what a lookup answers.
        var platform = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        var state = ListingVerificationState.Parse(await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == ListingVerificationPolicy.StateCursorResource)
            .Select(x => x.OpaqueCursor)
            .FirstOrDefaultAsync(cancellationToken));
        var observe = ListingVerificationPolicy.ObservesOnly(platform, state.CompletedRuns);
        var bucket = now.ToUnixTimeSeconds() / (long)ListingVerificationPolicy.LookupSpacing.TotalSeconds;
        foreach (var variantId in due)
        {
            var dedup = $"listing-lookup:{connectionId:N}:push:{variantId:N}:{bucket}";
            await AddListingLookupJobAsync(tenantId, connectionId, dedup, new ListingLookupJobPayload(connectionId, [variantId], ListingLookupPushSource, ObserveOnly: observe), now, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // One slice of single-code lookups. Each answer is recorded on the link; outside an observing run a code the
    // marketplace holds is healthy again and a code a well-formed answer does not hold breaks at once (NOT_FOUND).
    // An error, an ambiguous answer or a platform that cannot be asked leaves the health as it was.
    internal async Task<JobExecutionResult> RunListingLookups(Guid tenantId, Guid connectionId, string correlationId, Guid? jobId, CancellationToken cancellationToken)
    {
        var job = jobId is { } id ? await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken) : null;
        ListingLookupJobPayload? payload;
        try { payload = job is null ? null : JsonSerializer.Deserialize<ListingLookupJobPayload>(job.PayloadJson, JsonOptions); }
        catch (JsonException) { payload = null; }
        if (job is null || payload is null || payload.ConnectionId != connectionId)
            return JobExecutionResult.Blocked("LISTING_LOOKUP_PAYLOAD_INVALID", "Tekil ürün sorgusu işi payload sözleşmesini sağlamıyor.");
        var platform = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        if (!ListingVerificationPolicy.Supports(platform)) return JobExecutionResult.Blocked("LISTING_VERIFY_UNSUPPORTED", "Bu bağlantıda tekil ürün sorgusu yapılmaz.");
        if (payload.Source == ListingLookupMatchSource)
        {
            var answer = await new ModelMatchJob(db, products, timeProvider, catalogImport, run).RunAsync(tenantId, connectionId, platform!, payload.VariantIds, payload.UserId, correlationId, cancellationToken);
            // What is left in VariantIds was not answered (AskedByThePress), so a press that failed holds nobody back.
            job.PayloadJson = JsonSerializer.Serialize(payload with { VariantIds = [] });
            job.PayloadHash = Hash(job.PayloadJson);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.SuccessWithNote("LISTING_LOOKUP_COMPLETED", answer);
        }
        var queuedAt = job.CreatedAt;
        var remaining = payload.VariantIds.ToList();
        var notFound = (payload.NotFoundVariantIds ?? []).ToList();
        var (found, missing, unknown, stillCut) = (payload.Found, payload.NotFound, payload.Unknown, payload.StillCut);
        var cuts = payload is { Source: ListingLookupPanelSource, CutNotFound: true, UserId: not null };
        var sliceCount = 0;
        void Progress()
        {
            job.PayloadJson = JsonSerializer.Serialize(payload with { VariantIds = remaining, NotFoundVariantIds = notFound, Found = found, NotFound = missing, Unknown = unknown, StillCut = stillCut });
            job.PayloadHash = Hash(job.PayloadJson);
        }
        while (remaining.Count > 0 && sliceCount < ListingLookupsPerSlice)
        {
            var variantId = remaining[0];
            var cut = false;
            var now = timeProvider.GetUtcNow();
            var link = await db.MarketplaceVariantLinks.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId, cancellationToken);
            // A code changed by hand after the lookup was queued, or one asked again meanwhile, is left alone; so is a
            // variant whose publication is under way or that the panel archived.
            var askable = link is not null
                && (link.HealthChangedAt is null || link.HealthChangedAt <= queuedAt)
                && (link.LastLookupAt is null || link.LastLookupAt < queuedAt)
                && await JudgeableVariantLinks(tenantId, connectionId).AnyAsync(x => x.Id == link.Id, cancellationToken);
            if (askable)
            {
                var (outcome, moved) = await LookUpListing(tenantId, connectionId, platform!, link!, correlationId, cuts, observes: payload.ObserveOnly, cancellationToken);
                var (previousOutcome, previousLookupAt) = (link!.LastLookupOutcome, link.LastLookupAt);
                // The owner's own question leaves the automatic lookups' stamp alone (their six hours, PTT AVM's two nights, the nightly
                // re-ask); only "found" is kept, the proof that the listing was there.
                if (payload.Source != ListingLookupPanelSource) (link.LastLookupAt, link.LastLookupOutcome) = (now, outcome);
                else if (outcome == MarketplaceListingLookupOutcome.Found) link.LastLookupOutcome = outcome;
                link.BumpVersion();
                string? breakTo = null;
                if (outcome == MarketplaceListingLookupOutcome.Found)
                {
                    found++;
                    if (!payload.ObserveOnly) MarketplaceVariantLinkHealth.MarkSeen(link, now);
                }
                else if (outcome == MarketplaceListingLookupOutcome.NotFound)
                {
                    var cutBefore = link.HealthStatus == MarketplaceVariantLinkHealth.Unlinked;
                    if (cutBefore && payload.Source == ListingLookupPanelSource) stillCut++; else missing++;
                    cut = cuts && !cutBefore;
                    // PTT AVM's "not held" must come on two separate nights: the first makes the code suspect only.
                    var secondNight = previousOutcome == MarketplaceListingLookupOutcome.NotFound && previousLookupAt is { } previous && now - previous >= ListingVerificationPolicy.NotFoundRelookupSpacing;
                    // The nightly re-ask of a REJECTED code only heals: a "not held" answer leaves it as it was, and the owner's is cut below; a link already cut stays cut (it is already
                    // counted as missing; a change of health would clear the owner's "Görüldü" and announce it again).
                    var askedAgain = payload.Source is ListingLookupScanSource or ListingLookupPanelSource;
                    var nightlyRejected = cutBefore || askedAgain && link.HealthStatus == MarketplaceVariantLinkHealth.Rejected;
                    if (!payload.ObserveOnly && link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && !nightlyRejected)
                        breakTo = platform != PlatformCodes.PttAvm || secondNight
                            ? MarketplaceVariantLinkHealth.NotFound
                            : link.HealthStatus is null or MarketplaceVariantLinkHealth.Unverified ? MarketplaceVariantLinkHealth.Suspect : null;
                }
                else unknown++;
                // A new marketplace id is a new address: its offers are unsent right before the save (K-3, as in the re-keying of an import).
                if (moved) await ChannelOfferSendMarks.SettleAsync(db, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                // Written only while nothing newer spoke for the code: a scan that saw it, or a change, after the lookup was
                // queued wins over this answer.
                if (breakTo is { } status)
                {
                    var reason = status == MarketplaceVariantLinkHealth.NotFound ? MarketplaceVariantLinkHealth.NotFoundByLookupReason : MarketplaceVariantLinkHealth.FirstLookupMissReason;
                    var linkId = link.Id;
                    var changed = await db.MarketplaceVariantLinks
                        .Where(x => x.TenantId == tenantId && x.Id == linkId && x.HealthStatus != MarketplaceVariantLinkHealth.NotFound && x.HealthStatus != MarketplaceVariantLinkHealth.Unlinked
                            && (x.HealthChangedAt == null || x.HealthChangedAt <= queuedAt) && (x.LastSeenAt == null || x.LastSeenAt <= queuedAt))
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.HealthStatus, status)
                            .SetProperty(x => x.HealthReason, reason)
                            .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
                    if (changed > 0 && status == MarketplaceVariantLinkHealth.NotFound) notFound.Add(variantId);
                }
            }
            remaining.RemoveAt(0);
            sliceCount++;
            Progress();
            // Owner, 25 Dec 2026: his own question answered "not held" cuts the link, by the same steps as "Bağlantıyı Kopar" (kept as UNLINKED, its
            // issue closed, "Bağlantıyı Geri Al" brings it back), saved with the job's progress. No automatic lookup does, nor an unclear answer.
            if (cut)
            {
                var removed = await LostLinkRemoval.ChangeAsync(db, tenantId, connectionId, [variantId], undo: false, payload.UserId!.Value, correlationId, now, cancellationToken, byLookup: true);
                if (!removed.Succeeded) throw new DbUpdateConcurrencyException(removed.Error!.Message);
                // Healed or changed by another path meanwhile: it is not told as missing.
                if (removed.Value!.Removed == 0) { missing--; Progress(); }
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        if (remaining.Count > 0)
            return JobExecutionResult.Continue($"Tekil ürün sorgusu sürüyor: {TurkishNumber.Count(found + missing + unknown + stillCut)} kod soruldu, {TurkishNumber.Count(remaining.Count)} kod kaldı.");

        var lookupSummary = $"Tekil sorgu: {TurkishNumber.Count(found)} kod bulundu, {TurkishNumber.Count(missing)} kod bulunamadı, {TurkishNumber.Count(unknown)} kod belirsiz kaldı.";
        // The owner's own question is answered in the panel's words, without what he did not ask about.
        if (payload.Source == ListingLookupPanelSource)
            return JobExecutionResult.SuccessWithNote("LISTING_LOOKUP_COMPLETED", LostLinkLookupService.Summary(found, missing, unknown, stillCut, cuts));
        if (payload.ObserveOnly)
        {
            await RecordIssue(tenantId, $"listing-verify-observe:{connectionId}", "LISTING_VERIFY_OBSERVE",
                Short($"{payload.RunSummary?.Replace(ObserveNote, "", StringComparison.Ordinal).TrimEnd()} {lookupSummary} {ObserveNote}", 2000), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.SuccessWithNote("LISTING_LOOKUP_OBSERVED", lookupSummary);
        }
        if (notFound.Count > 0)
        {
            await RecordListingNotFoundSummary(tenantId, connectionId, platform, notFound, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        return JobExecutionResult.SuccessWithNote("LISTING_LOOKUP_COMPLETED", lookupSummary);
    }

    // PTT AVM lists a product with variants under its model code and names its variants only by their colour and size
    // values (GetProductsWithVariants: VariantId, VariantName, no code), while the panel links each variant by its own
    // stock code (PttAvmProductMapping). Matching codes alone therefore saw only products without variants: 20 of 3,017
    // linked codes every night from 30 Oct to 6 Nov 2026. A linked panel variant of the listed model counts as seen by
    // the same rule the mapping links it by: PTT AVM lists every colour and size value it has. Its sale state is the
    // model's (a variant entry carries no Aktif of its own), only when every listed variant says the same, by the newest-read rule
    // (VariantLinkBookkeeping.ApplySaleStateRead: no older read wins, nothing unknown erases a known state).
    private async Task MarkPttAvmModelLinksSeen(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> page, bool heal, DateTimeOffset fetchedAt, CancellationToken cancellationToken)
    {
        var models = page.Where(product => !string.IsNullOrWhiteSpace(product.ProductMainId)
                && product.Variants.Any(variant => PttAvmVariantMapper.IsModelVariantId(variant.ExternalVariantId)))
            .ToList();
        if (models.Count == 0) return;
        var codes = models.Select(product => product.ProductMainId!.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        var panelVariants = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.TenantId == tenantId && variant.Status != ProductStatus.Archived && variant.ModelCode != null && codes.Contains(variant.ModelCode))
            .Select(variant => new { variant.Id, variant.ModelCode, variant.OptionSignature })
            .ToListAsync(cancellationToken);
        if (panelVariants.Count == 0) return;
        var now = timeProvider.GetUtcNow();
        var seen = new Dictionary<Guid, (string? State, string? Reason)>();
        foreach (var product in models)
            foreach (var id in PttAvmModelVariantsSeen(product, panelVariants.Select(variant => (variant.Id, variant.ModelCode, (string?)variant.OptionSignature))))
                seen[id] = PttAvmModelSaleState(product);
        if (seen.Count == 0) return;
        var ids = seen.Keys.ToArray();
        foreach (var link in await db.MarketplaceVariantLinks
                     .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
                     .ToListAsync(cancellationToken))
        {
            if (heal) MarketplaceVariantLinkHealth.MarkSeen(link, now);
            else link.LastSeenAt = now;
            var (state, reason) = seen[link.VariantId];
            VariantLinkBookkeeping.ApplySaleStateRead(link, state, reason, fetchedAt);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // The panel variants of the listed model (ModelCode = the PTT AVM product barcode) whose colour and size values the
    // product lists; none when it lists no values (nothing to tell its variants apart by).
    internal static IReadOnlyList<Guid> PttAvmModelVariantsSeen(RemoteCatalogProduct product, IEnumerable<(Guid Id, string? ModelCode, string? OptionSignature)> panelVariants)
    {
        var optionValues = PttAvmOptionValues(product.Variants);
        if (optionValues.Count == 0 || string.IsNullOrWhiteSpace(product.ProductMainId)) return [];
        var model = product.ProductMainId.Trim();
        return panelVariants
            .Where(variant => string.Equals(variant.ModelCode?.Trim(), model, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(variant.OptionSignature)
                && PttAvmMissingOptionValues(variant.OptionSignature, optionValues).Count == 0)
            .Select(variant => variant.Id)
            .ToList();
    }

    internal static (string? State, string? Reason) PttAvmModelSaleState(RemoteCatalogProduct product)
    {
        var reads = product.Variants.Where(variant => PttAvmVariantMapper.IsModelVariantId(variant.ExternalVariantId))
            .Select(variant => (variant.SaleState, variant.SaleStateReason)).Distinct().ToList();
        return reads.Count == 1 ? reads[0] : (null, null);
    }

    // Asks the marketplace about one link by the code its lookup takes (ListingVerificationPolicy.LookupKey). A quota or
    // credential refusal stops the job (it is retried with the remaining codes); any other failure is an unknown answer.
    // A marketplace that opens a listing again under a new id (StockCodeLookup) is asked by the seller's stock code too before "not held" is
    // believed; found there, the link moves to that id (Moved: the caller settles its offers). Where no single id is named, the owner's own
    // question (cuts) is left unanswered, so nothing is cut, and an automatic one stays "not held", which stops the sends. An observing one asks nothing more.
    private async Task<(string Outcome, bool Moved)> LookUpListing(Guid tenantId, Guid connectionId, string platform, MarketplaceVariantLink link, string correlationId, bool cuts, bool observes, CancellationToken cancellationToken)
    {
        var outcome = await LookUpByOwnCodeAsync(tenantId, connectionId, platform, link, correlationId, cancellationToken);
        if (observes && !cuts || outcome != MarketplaceListingLookupOutcome.NotFound || ListingVerificationPolicy.LookupKey(platform, link) is not { } asked
            || ListingVerificationPolicy.StockCodeLookup(platform, link, asked.Code) is not { } sku) return (outcome, false);
        var listed = new List<RemoteCatalogProduct>();
        var byStockCode = await AskListingAsync(Context(tenantId, connectionId, correlationId, $"listing-lookup:{link.Id:N}:sku"), new ProductReadFilter(null, ProductMainId: sku, IncludePendingApproval: true), [sku], cancellationToken, listed);
        if (byStockCode == MarketplaceListingLookupOutcome.Found && await variantLinks.MoveToListedIdAsync(link, listed, cancellationToken)) return (byStockCode, true);
        return (!cuts ? outcome : byStockCode == MarketplaceListingLookupOutcome.Found ? MarketplaceListingLookupOutcome.Unknown : byStockCode, false);
    }

    private async Task<string> LookUpByOwnCodeAsync(Guid tenantId, Guid connectionId, string platform, MarketplaceVariantLink link, string correlationId, CancellationToken cancellationToken)
    {
        var closesByArchive = SaleStatusPlatforms.Of(platform)?.ClosesByArchive == true;
        var asked = closesByArchive ? await WithListedBarcodeAsync(tenantId, connectionId, link, cancellationToken) : link;
        if (asked is null || ListingVerificationPolicy.LookupKey(platform, asked) is not { } key) return MarketplaceListingLookupOutcome.Unsupported;
        var context = Context(tenantId, connectionId, correlationId, $"listing-lookup:{link.Id:N}");
        if (platform == PlatformCodes.PttAvm)
        {
            if (products is not IListingCodeCheckPort codeCheck) return MarketplaceListingLookupOutcome.Unsupported;
            TrackRequest();
            var held = await codeCheck.HoldsCodeAsync(context, key.Code, cancellationToken);
            if (!held.IsSuccess) return LookupFailure(held.Error!);
            return held.Value switch { true => MarketplaceListingLookupOutcome.Found, false => MarketplaceListingLookupOutcome.NotFound, _ => MarketplaceListingLookupOutcome.Unknown };
        }
        var filter = key.AsProductMainId
            ? new ProductReadFilter(null, ProductMainId: key.Code, IncludePendingApproval: true)
            : new ProductReadFilter(null, Barcode: key.Code, IncludePendingApproval: true);
        var codes = new[] { link.ExternalId, link.ExternalSku, asked.ExternalBarcode, key.Code }.Where(code => !MarketplaceVariantLinkHealth.IsListingPlaceholder(code)).ToList();
        var outcome = await AskListingAsync(context, filter, codes, cancellationToken);
        // Where closing archives (Trendyol), a code the plain read does not name is asked once more among the archived products: an
        // archived listing is never read as missing (as ReadSaleStateAsync).
        return outcome == MarketplaceListingLookupOutcome.NotFound && closesByArchive
            ? await AskListingAsync(context, new ProductReadFilter(null, Barcode: key.Code, ArchivedOnly: true), codes, cancellationToken)
            : outcome;
    }

    // Trendyol is asked by barcode, and a link the approval check made carries only Trendyol's variantId (live 22 Dec 2026: 152 of
    // 3,795 links): asked by that number it would answer "not held" for a listing that is there. The barcode it was published with is
    // on its listing row. Null: no barcode is known, so the marketplace cannot be asked. The copy is only read, never saved.
    private async Task<MarketplaceVariantLink?> WithListedBarcodeAsync(Guid tenantId, Guid connectionId, MarketplaceVariantLink link, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(link.ExternalBarcode) || ProductApprovalReconciliationPolicy.IsTrendyolPlaceholderId(link.ExternalId)) return link;
        var barcode = await (from listing in db.ChannelListingVariants.AsNoTracking()
                             join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                             where listing.TenantId == tenantId && profile.ConnectionId == connectionId && listing.VariantId == link.VariantId && listing.ExternalBarcode != null
                             select listing.ExternalBarcode).FirstOrDefaultAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(barcode) ? null : new MarketplaceVariantLink { VariantId = link.VariantId, ExternalId = link.ExternalId, ExternalSku = link.ExternalSku, ExternalBarcode = barcode };
    }

    // One question to the marketplace's product list, read to its end (at most MaxLookupPages pages). A row the adapter could not read may
    // be the one asked about: an answer with one says "not held" of nothing. listed: takes the products the answer named.
    private async Task<string> AskListingAsync(AdapterContext context, ProductReadFilter filter, IReadOnlyCollection<string?> codes, CancellationToken cancellationToken, List<RemoteCatalogProduct>? listed = null)
    {
        var unreadable = false;
        var variants = new List<(string? Id, string? Sku, string? Barcode)>();
        string? next = null;
        var answerComplete = false;
        for (var page = 0; page < ListingVerificationPolicy.MaxLookupPages; page++)
        {
            TrackRequest();
            var result = await products.ListCatalogAsync(context, new(next, ListingVerifyPageSize), filter, cancellationToken);
            if (!result.IsSuccess) return LookupFailure(result.Error!);
            unreadable |= result.Value!.Issues is { Count: > 0 };
            listed?.AddRange(result.Value.Items);
            variants.AddRange(result.Value.Items.SelectMany(item => item.Variants).Select(variant => ((string?)variant.ExternalVariantId, (string?)variant.Sku, variant.Barcode)));
            if (ListingVerificationPolicy.Outcome(codes, variants, answerComplete: false) == MarketplaceListingLookupOutcome.Found) return MarketplaceListingLookupOutcome.Found;
            if (!result.Value.HasMore) { answerComplete = true; break; }
            next = result.Value.NextCursor;
            if (string.IsNullOrWhiteSpace(next)) break;
        }
        return ListingVerificationPolicy.Outcome(codes, variants, answerComplete && !unreadable);
    }

    // What the marketplace lists for one product now (Listed false: its list does not name it; State null: it names it without a
    // sale state, or its variants differ).
    internal sealed record SaleStateAnswer(bool Listed, string? State);

    // A sale-status job's read after its call (SaleStatusJobService): one page of the list, asked by the product's code, recorded
    // on the links exactly as the nightly verification records it. It judges no link's health. productId: the marketplace's own
    // number where a whole model is one product; otherwise the code names one barcode. Where closing archives (Trendyol), a list
    // that does not name the barcode is asked once more for archived products, so an archived one is never read as missing.
    internal async Task<AdapterResult<SaleStateAnswer>> ReadSaleStateAsync(Guid tenantId, Guid connectionId, SaleStatusPlatform platform, string productId, string code, AdapterContext context, CancellationToken cancellationToken)
    {
        var answer = await ReadSaleStateAsync(tenantId, connectionId, platform, productId, code, context, archivedOnly: false, cancellationToken);
        return answer is { IsSuccess: true, Value.Listed: false } && platform.ClosesByArchive
            ? await ReadSaleStateAsync(tenantId, connectionId, platform, productId, code, context, archivedOnly: true, cancellationToken)
            : answer;
    }

    // Several barcodes at once where each lists its own state (Trendyol, at most SaleStatusPlatform.ReadBatch a read): the switch
    // state of each barcode the list names, recorded on the links like any read. Where closing archives, the barcodes the plain read
    // does not name are asked once more for archived products. A barcode neither read names is left out of the answer.
    internal async Task<AdapterResult<IReadOnlyDictionary<string, string?>>> ReadSaleStatesAsync(Guid tenantId, Guid connectionId, SaleStatusPlatform platform, IReadOnlyList<string> codes,
        AdapterContext context, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var archivedOnly in platform.ClosesByArchive ? [false, true] : new[] { false })
        {
            var left = codes.Where(code => !found.ContainsKey(code)).ToList();
            if (left.Count == 0) break;
            TrackRequest();
            var filter = left.Count == 1 ? new ProductReadFilter(null, Barcode: left[0], ArchivedOnly: archivedOnly) : new ProductReadFilter(null, ArchivedOnly: archivedOnly, Barcodes: left);
            var fetchedAt = timeProvider.GetUtcNow();
            var result = await products.ListCatalogAsync(context, new(null, ListingVerifyPageSize), filter, cancellationToken);
            if (!result.IsSuccess)
            {
                TrackResultFailure(result.Error);
                // What the plain read found stands; the archived read is asked again with the barcodes still unknown.
                return found.Count > 0 && result.Error!.Class != AdapterErrorClass.RateLimit
                    ? AdapterResult<IReadOnlyDictionary<string, string?>>.Success(found)
                    : AdapterResult<IReadOnlyDictionary<string, string?>>.Failure(result.Error!, result.RateLimit);
            }
            var page = result.Value!.Items;
            foreach (var _ in page) TrackReceived(changed: false);
            await MarkVariantLinksSeen(tenantId, connectionId, page, cancellationToken, heal: false, fetchedAt);
            var variants = page.SelectMany(product => product.Variants).ToList();
            foreach (var code in left)
            {
                var states = variants.Where(variant => string.Equals(variant.ExternalVariantId.Trim(), code, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(variant.Barcode?.Trim(), code, StringComparison.OrdinalIgnoreCase)).Select(variant => platform.ReadState(variant.SaleState, variant.SaleStateReason, variant.ListedActive)).Distinct().ToList();
                if (states.Count > 0) found[code] = states.Count == 1 ? states[0] : null;
            }
        }
        return AdapterResult<IReadOnlyDictionary<string, string?>>.Success(found);
    }

    private async Task<AdapterResult<SaleStateAnswer>> ReadSaleStateAsync(Guid tenantId, Guid connectionId, SaleStatusPlatform platform, string productId, string code, AdapterContext context, bool archivedOnly,
        CancellationToken cancellationToken)
    {
        TrackRequest();
        // A whole-family product is asked by its model code (PTT AVM) or by its own number (Shopify: SaleStatusPlatform.ReadsByProductNumber).
        var filter = platform.ReadsByProductNumber ? new ProductReadFilter(null, ContentId: productId, ArchivedOnly: archivedOnly) : new ProductReadFilter(null, Barcode: code, ArchivedOnly: archivedOnly);
        var fetchedAt = timeProvider.GetUtcNow();
        var result = await products.ListCatalogAsync(context, new(null, ListingVerifyPageSize), filter, cancellationToken);
        if (!result.IsSuccess)
        {
            TrackResultFailure(result.Error);
            return AdapterResult<SaleStateAnswer>.Failure(result.Error!, result.RateLimit);
        }
        var page = result.Value!.Items;
        foreach (var _ in page) TrackReceived(changed: false);
        await MarkVariantLinksSeen(tenantId, connectionId, page, cancellationToken, heal: false, fetchedAt);
        // A model listed as one product names its variants by colour and size only (PTT AVM), never by the links' codes.
        if (platform.WholeFamily) await MarkPttAvmModelLinksSeen(tenantId, connectionId, page, heal: false, fetchedAt, cancellationToken);
        var variants = platform.WholeFamily
            ? page.Where(product => string.Equals(product.ExternalProductId.Trim(), productId, StringComparison.Ordinal)).SelectMany(product => product.Variants).ToList()
            : page.SelectMany(product => product.Variants).Where(variant => string.Equals(variant.ExternalVariantId.Trim(), code, StringComparison.OrdinalIgnoreCase)
                || string.Equals(variant.Barcode?.Trim(), code, StringComparison.OrdinalIgnoreCase)).ToList();
        // As the panel's switch reads it (SaleStatusPlatform.ReadState): a closure for a stock of 0 is no closing, an archive is, and a
        // Shopify product listed ACTIVE (its own status, not a draft) is open.
        var states = variants.Select(variant => platform.ReadState(variant.SaleState, variant.SaleStateReason, variant.ListedActive)).Distinct().ToList();
        return AdapterResult<SaleStateAnswer>.Success(new(variants.Count > 0, states.Count == 1 ? states[0] : null), result.RateLimit);
    }

    private string LookupFailure(AdapterError error)
    {
        TrackResultFailure(error);
        if (error.Class is AdapterErrorClass.RateLimit or AdapterErrorClass.Authentication) throw JobProcessingException.FromAdapter(error);
        return MarketplaceListingLookupOutcome.Unknown;
    }

    // The one notice of a run: "Trendyol: 3 ürün pazaryerinde bulunamadı." counted by the panel products (archived ones
    // left out) of the variants that newly broke.
    private async Task RecordListingNotFoundSummary(Guid tenantId, Guid connectionId, string? platform, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken)
    {
        var ids = variantIds.Distinct().ToArray();
        var live = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.Status != ProductStatus.Archived
                && db.Products.Any(product => product.TenantId == tenantId && product.Id == x.ProductId && product.Status != ProductStatus.Archived))
            .Select(x => new { x.Id, x.ProductId })
            .ToListAsync(cancellationToken);
        if (live.Count == 0) return;
        await RecordIssue(tenantId, $"listing-not-found:{connectionId}", "LISTING_NOT_FOUND",
            ListingVerificationPolicy.NotFoundSummary(platform, live.Select(x => x.ProductId).Distinct().Count(), live.Count), cancellationToken);
    }
}
