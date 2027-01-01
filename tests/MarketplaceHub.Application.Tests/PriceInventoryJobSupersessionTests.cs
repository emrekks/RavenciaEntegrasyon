using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-020: an old blocked or dead price/stock send closes only when later successful sends of the same connection confirmed
// every line and field it carried; everything that may still matter (refused values, reviews, unclear effects, a running
// reconcile) stays.
public sealed class PriceInventoryJobSupersessionTests
{
    private static readonly DateTimeOffset Ended = DateTimeOffset.Parse("2026-12-02T09:12:00Z");

    private static PriceInventoryPushLine Line(Guid offer, string barcode, bool quantityOmitted = false, bool priceOmitted = false) =>
        new(Guid.CreateVersion7(), offer, barcode, 1, 10, 10, "TRY", 1, 1, "h", QuantityOmitted: quantityOmitted, PriceOmitted: priceOmitted);

    [Fact]
    public void Every_line_and_field_confirmed_after_the_job_ended_covers_it()
    {
        var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var lines = new[] { Line(a, "A"), Line(b, "B", priceOmitted: true) };
        var rows = new[]
        {
            new PriceInventoryJobSupersession.ConfirmedRow(a, "A", Ended.AddHours(2), Stock: true, Price: false),
            new PriceInventoryJobSupersession.ConfirmedRow(a, "A", Ended.AddHours(5), Stock: false, Price: true),
            new PriceInventoryJobSupersession.ConfirmedRow(b, "B", Ended.AddHours(1), Stock: true, Price: false)
        };

        // The latest of the earliest covering rows: the price of A at +5 h.
        Assert.Equal(Ended.AddHours(5), PriceInventoryJobSupersession.CoveredAt(lines, rows, Ended));
    }

    [Fact]
    public void A_line_or_field_without_a_later_confirmation_is_not_covered()
    {
        var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var lines = new[] { Line(a, "A"), Line(b, "B") };
        var full = new List<PriceInventoryJobSupersession.ConfirmedRow>
        {
            new(a, "A", Ended.AddHours(1), true, true), new(b, "B", Ended.AddHours(1), true, true)
        };
        Assert.NotNull(PriceInventoryJobSupersession.CoveredAt(lines, full, Ended));
        // Another offer's set: B never confirmed.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt(lines, full.Take(1), Ended));
        // Same offer, another code (a barcode changed): not the same listing.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt(lines, [full[0], full[1] with { Barcode = "B2" }], Ended));
        // B's price never went later.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt(lines, [full[0], full[1] with { Price = false }], Ended));
        // A confirmation before the job ended (or at that moment) says nothing of after it.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt(lines, [full[0], full[1] with { At = Ended }], Ended));
        // A job without readable lines is never covered.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt([], full, Ended));
        Assert.Empty(PriceInventoryJobSupersession.LinesOf("not json"));
    }

    // A review: the job's own accepted lines need nothing later; every other line and field does.
    [Fact]
    public void A_reviews_own_accepted_lines_count_and_the_rest_needs_a_later_confirmation()
    {
        var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var lines = new[] { Line(a, "A"), Line(b, "B") };
        var ownA = new PriceInventoryJobSupersession.ConfirmedRow(a, "A", Ended.AddMinutes(-1), true, true);
        var laterB = new PriceInventoryJobSupersession.ConfirmedRow(b, "B", Ended.AddHours(3), true, true);

        Assert.Equal(Ended.AddHours(3), PriceInventoryJobSupersession.CoveredAt(lines, [laterB], Ended, [ownA]));
        // Partly covered: B's price never went later.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt(lines, [laterB with { Price = false }], Ended, [ownA]));
        // Own rows of A's stock alone leave A's price to a later send.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt(lines, [laterB], Ended, [ownA with { Price = false }]));
        // Its own rows confirm everything: nothing later to name, the review stays.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt(lines, [], Ended, [ownA, ownA with { OfferId = b, Barcode = "B" }]));
        // Without own rows (a failed job) A needs a later row as before.
        Assert.Null(PriceInventoryJobSupersession.CoveredAt(lines, [laterB], Ended));
    }

    [Fact]
    public void Only_blocked_or_dead_failures_that_are_problems_and_not_refused_values_are_closable()
    {
        Assert.True(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.Blocked, "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED"));
        Assert.True(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.Dead, "PRICE_INVENTORY_OUTCOME_UNKNOWN"));
        Assert.True(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.Dead, null));
        // The marketplace refused these very values: the failed status keeps the automatic send from sending them again.
        Assert.False(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.Blocked, "PRICE_INVENTORY_REJECTED"));
        Assert.False(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.Blocked, "PRICE_INVENTORY_PRICE_REFUSED_STOCK_WRITTEN"));
        // A review closes too (owner, 19 Dec 2026), its refused lines included: the cover decides. Settings blocks and
        // replaced jobs are no problem.
        Assert.True(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE"));
        Assert.True(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.ManualReview, "PRICE_INVENTORY_BATCH_EXPIRED"));
        Assert.False(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.ManualReview, "PRICE_INVENTORY_SUPERSEDED"));
        Assert.False(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.Blocked, "EXTERNAL_WRITES_DISABLED"));
        Assert.False(PriceInventoryJobSupersession.IsClosableFailure(JobStatus.Dead, "PRICE_INVENTORY_SUPERSEDED"));
        foreach (var status in new[] { JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled, JobStatus.Succeeded, JobStatus.Cancelled })
            Assert.False(PriceInventoryJobSupersession.IsClosableFailure(status, null));
    }

    [Fact]
    public void An_open_or_unresolved_effect_record_keeps_the_job_and_an_unclear_one_needs_a_superseded_record()
    {
        const string unclear = "PRICE_INVENTORY_OUTCOME_UNKNOWN";
        var none = new PriceInventoryJobSupersession.EffectState(false, null, null);
        var open = new PriceInventoryJobSupersession.EffectState(true, null, null);
        var done = new PriceInventoryJobSupersession.EffectState(true, Ended, null);
        var unresolved = new PriceInventoryJobSupersession.EffectState(true, Ended, ExternalEffectReconcilePolicy.UnresolvedOutcome);
        var superseded = new PriceInventoryJobSupersession.EffectState(true, Ended, ExternalEffectReconcilePolicy.SupersededOutcome);

        Assert.True(PriceInventoryJobSupersession.EffectSettled("HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", none));
        Assert.True(PriceInventoryJobSupersession.EffectSettled("REMOTE_5XX", done));
        Assert.False(PriceInventoryJobSupersession.EffectSettled("REMOTE_5XX", open));
        Assert.False(PriceInventoryJobSupersession.EffectSettled("REMOTE_5XX", unresolved));
        Assert.True(PriceInventoryJobSupersession.EffectSettled(unclear, superseded));
        Assert.False(PriceInventoryJobSupersession.EffectSettled(unclear, none));
        Assert.False(PriceInventoryJobSupersession.EffectSettled(unclear, open));
        Assert.False(PriceInventoryJobSupersession.EffectSettled(unclear, done));
        Assert.False(PriceInventoryJobSupersession.EffectSettled(unclear, unresolved));
    }

    [Fact]
    public void The_summary_names_the_later_send_in_plain_words()
    {
        var summary = PriceInventoryJobSupersession.Summary(DateTimeOffset.Parse("2026-12-02T09:15:00Z"));
        Assert.Contains("2 Aralık 2026 12:15", summary);
        Assert.Contains("başarılı oldu", summary);
        Assert.DoesNotContain("PRICE_INVENTORY", summary);
        var review = PriceInventoryJobSupersession.Summary(DateTimeOffset.Parse("2026-12-02T09:15:00Z"), review: true);
        Assert.Contains("kabul edilmeyen ürünlerin", review);
        Assert.Contains("inceleme bekleyen bu eski kayıt kapatıldı", review);
    }
}

[Collection("postgres-integration")]
public sealed class PriceInventoryJobSupersessionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.FullStockReconcileRuns.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.PriceStockSendLogs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.ExternalEffectRecords.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    private sealed record World(Tenant Tenant, PlatformConnection Connection, Guid OfferA, Guid OfferB);

    private World NewWorld(string name)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{name}-{Guid.NewGuid():N}", DisplayName = name, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        var connection = Connection(tenant);
        return new(tenant, connection, Guid.CreateVersion7(), Guid.CreateVersion7());
    }

    private static PlatformConnection Connection(Tenant tenant) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "HEPSIBURADA",
            Environment = "PRODUCTION",
            DisplayName = "HB",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}"
        };

    private static IntegrationJob Job(Guid tenantId, Guid connectionId, JobStatus status, string? errorCode, DateTimeOffset createdAt, IReadOnlyList<(Guid Offer, string Barcode)> lines, string? dedup = null)
    {
        var id = Guid.CreateVersion7();
        var payload = new PriceInventoryJobPayload(id, connectionId, "POLL", "h", "{}",
            lines.Select(line => new PriceInventoryPushLine(Guid.CreateVersion7(), line.Offer, line.Barcode, 1, 10, 10, "TRY", 1, 1, "h")).ToList(), null, null);
        var key = dedup ?? $"price-inventory:{connectionId:N}:revision:{id:N}";
        return new IntegrationJob
        {
            Id = id,
            TenantId = tenantId,
            ConnectionId = connectionId,
            JobType = MarketplaceJobTypes.PriceInventorySync,
            PayloadJson = JsonSerializer.Serialize(payload),
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = key,
            EffectIdempotencyKey = key,
            Status = status,
            LastErrorCode = errorCode,
            AvailableAt = createdAt,
            CorrelationId = "arc-020",
            CreatedAt = createdAt,
            CompletedAt = status is JobStatus.Pending ? null : createdAt.AddMinutes(2),
            Version = 1
        }.Stamped();
    }

    private static PriceStockSendLog Row(IntegrationJob job, Guid offer, string barcode, string result, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = job.TenantId,
        ConnectionId = job.ConnectionId!.Value,
        PlatformCode = "HEPSIBURADA",
        JobId = job.Id,
        VariantId = Guid.CreateVersion7(),
        OfferId = offer,
        Barcode = barcode,
        NewQuantity = 1,
        NewSalePrice = 10,
        NewListPrice = 10,
        Currency = "TRY",
        Trigger = "RECONCILE",
        Result = result,
        CreatedAt = at
    };

    private async Task SeedAsync(World world, params object[] rows)
    {
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(world.Tenant);
        seed.PlatformConnections.Add(world.Connection);
        foreach (var row in rows) seed.Add(row);
        await seed.SaveChangesAsync();
    }

    private async Task<int> CloseAsync(World world)
    {
        await using var db = fixture.CreateContext();
        return await PriceInventoryJobSupersession.CloseAsync(db, fixture.Now, CancellationToken.None, world.Tenant.Id);
    }

    private async Task<IntegrationJob> ReadAsync(Guid id)
    {
        await using var verify = fixture.CreateContext();
        return await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    [PostgreSqlFact]
    public async Task A_failed_send_whose_every_line_a_later_successful_send_confirmed_is_closed_once()
    {
        var w = NewWorld("pi-supersede");
        var now = fixture.Now;
        var failed = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", now.AddDays(-2), [(w.OfferA, "A"), (w.OfferB, "B")]);
        var later = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferA, "A"), (w.OfferB, "B")]);
        await SeedAsync(w, failed, later, Row(later, w.OfferA, "A", PriceStockSendResults.Applied, now.AddDays(-1)), Row(later, w.OfferB, "B", PriceStockSendResults.Applied, now.AddDays(-1)));

        Assert.Equal(1, await CloseAsync(w));

        var closed = await ReadAsync(failed.Id);
        Assert.Equal(JobStatus.Cancelled, closed.Status);
        Assert.Equal(PriceInventoryJobSupersession.Code, closed.LastErrorCode);
        // The job keeps when it ended (PostgreSQL keeps microseconds).
        Assert.Equal(failed.CompletedAt!.Value.UtcTicks / 10, closed.CompletedAt!.Value.UtcTicks / 10);
        Assert.Contains("sonraki fiyat ve stok gönderimi", closed.LastErrorSummary);
        Assert.Equal(JobStatus.Succeeded, (await ReadAsync(later.Id)).Status);
        // Idempotent: nothing left to close.
        Assert.Equal(0, await CloseAsync(w));
        await using var verify = fixture.CreateContext();
        Assert.Single(await verify.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == w.Tenant.Id && x.ResourceType == "jobs").ToListAsync());
    }

    // 1 Jan 2027: a job that stopped because a newer one carries its change ends cancelled, also one blocked before that rule existed. It
    // keeps its code, its words and its end time; a refused one, and a replaced code on a job that is not blocked, stay.
    [PostgreSqlFact]
    public async Task A_blocked_job_a_newer_one_replaced_is_closed_with_its_own_words_and_a_refused_one_stays()
    {
        var w = NewWorld("pi-replaced");
        var stranger = NewWorld("pi-replaced-other");
        var now = fixture.Now;
        var replaced = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "PRICE_INVENTORY_SUPERSEDED", now.AddDays(-17), [(w.OfferA, "A")]);
        replaced.LastErrorSummary = "Değerler gönderilmeden değişti.";
        var silent = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "PRODUCT_UPDATE_SUPERSEDED", now.AddDays(-17), [(w.OfferB, "B")]);
        silent.LastErrorSummary = null;
        var refused = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "PRICE_INVENTORY_REJECTED", now.AddDays(-17), [(w.OfferA, "A")]);
        var review = Job(w.Tenant.Id, w.Connection.Id, JobStatus.ManualReview, "PRICE_INVENTORY_SUPERSEDED", now.AddDays(-17), [(w.OfferA, "A")]);
        var theirs = Job(stranger.Tenant.Id, stranger.Connection.Id, JobStatus.Blocked, "PRICE_INVENTORY_SUPERSEDED", now.AddDays(-17), [(stranger.OfferA, "A")]);
        await SeedAsync(w, replaced, silent, refused, review);
        await SeedAsync(stranger, theirs);

        async Task<int> SweepAsync()
        {
            await using var db = fixture.CreateContext();
            return await ReplacedJobClosing.CloseAsync(db, now, CancellationToken.None, w.Tenant.Id);
        }
        Assert.Equal(2, await SweepAsync());

        var closed = await ReadAsync(replaced.Id);
        Assert.Equal((JobStatus.Cancelled, "PRICE_INVENTORY_SUPERSEDED", "Değerler gönderilmeden değişti."), (closed.Status, closed.LastErrorCode, closed.LastErrorSummary));
        Assert.Equal(replaced.CompletedAt!.Value.UtcTicks / 10, closed.CompletedAt!.Value.UtcTicks / 10);
        Assert.Equal((JobStatus.Cancelled, "PRODUCT_UPDATE_SUPERSEDED"), ((await ReadAsync(silent.Id)).Status, (await ReadAsync(silent.Id)).LastErrorCode));
        Assert.Equal(JobStatus.Blocked, (await ReadAsync(refused.Id)).Status);
        Assert.Equal(JobStatus.ManualReview, (await ReadAsync(review.Id)).Status);
        Assert.Equal(JobStatus.Blocked, (await ReadAsync(theirs.Id)).Status);
        Assert.Equal(0, await SweepAsync());
    }

    [PostgreSqlFact]
    public async Task Another_scope_another_connection_a_failed_later_job_or_an_unchanged_answer_closes_nothing()
    {
        var w = NewWorld("pi-scope");
        var now = fixture.Now;
        var other = Connection(w.Tenant);
        var failed = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Dead, "REMOTE_5XX", now.AddDays(-3), [(w.OfferA, "A"), (w.OfferB, "B")]);
        // Only A on this connection; B confirmed on another connection, by a job that later failed, and as UNCHANGED.
        var laterA = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferA, "A")]);
        var otherConnection = Job(w.Tenant.Id, other.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferB, "B")]);
        var laterFailed = Job(w.Tenant.Id, w.Connection.Id, JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE", now.AddDays(-1), [(w.OfferB, "B")]);
        var unchanged = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferB, "B")]);
        await SeedAsync(w, other, failed, laterA, otherConnection, laterFailed, unchanged,
            Row(laterA, w.OfferA, "A", PriceStockSendResults.Applied, now.AddDays(-1)),
            Row(otherConnection, w.OfferB, "B", PriceStockSendResults.Applied, now.AddDays(-1)),
            Row(laterFailed, w.OfferB, "B", PriceStockSendResults.Applied, now.AddDays(-1)),
            Row(unchanged, w.OfferB, "B", PriceStockSendResults.Unchanged, now.AddDays(-1)));

        Assert.Equal(0, await CloseAsync(w));
        Assert.Equal(JobStatus.Dead, (await ReadAsync(failed.Id)).Status);
    }

    [PostgreSqlFact]
    public async Task Another_tenants_success_does_not_close_and_its_sweep_leaves_this_tenant()
    {
        var w = NewWorld("pi-tenant");
        var stranger = NewWorld("pi-stranger");
        var now = fixture.Now;
        var failed = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", now.AddDays(-2), [(w.OfferA, "A")]);
        // The stranger's success names the same offer and code (ids cannot collide in practice; the tenant still decides).
        var strangerLater = Job(stranger.Tenant.Id, stranger.Connection.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferA, "A")]);
        var strangerRow = Row(strangerLater, w.OfferA, "A", PriceStockSendResults.Applied, now.AddDays(-1));
        strangerRow.ConnectionId = w.Connection.Id;
        await SeedAsync(w, failed);
        await SeedAsync(stranger, strangerLater, strangerRow);

        Assert.Equal(0, await CloseAsync(w));
        Assert.Equal(JobStatus.Blocked, (await ReadAsync(failed.Id)).Status);
    }

    [PostgreSqlFact]
    public async Task An_open_effect_record_refused_values_a_recent_end_or_a_running_reconcile_keep_the_job()
    {
        var w = NewWorld("pi-keep");
        var now = fixture.Now;
        var lines = new[] { (w.OfferA, "A") };
        var openEffect = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Dead, "REMOTE_5XX", now.AddDays(-3), lines);
        var unclearNoRecord = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Dead, "PRICE_INVENTORY_OUTCOME_UNKNOWN", now.AddDays(-3), lines);
        var unclearSettled = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Dead, "PRICE_INVENTORY_OUTCOME_UNKNOWN", now.AddDays(-3), lines);
        var refused = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "PRICE_INVENTORY_REJECTED", now.AddDays(-3), lines);
        var recent = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", now.AddMinutes(-40), lines);
        var runId = Guid.CreateVersion7();
        var batch = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", now.AddDays(-3), lines, FullStockReconcilePolicy.BatchDedupKey(runId, 0));
        var later = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddMinutes(-5), lines);
        var run = new FullStockReconcileRun
        {
            Id = runId,
            TenantId = w.Tenant.Id,
            ConnectionId = w.Connection.Id,
            Status = FullStockReconcilePolicy.Paused,
            Trigger = FullStockReconcilePolicy.ManualTrigger,
            RequestKey = $"k-{runId:N}",
            PlannedJson = "[]",
            BatchSize = 500,
            CreatedAt = now.AddDays(-3),
            UpdatedAt = now.AddDays(-3),
            Version = 1
        };
        ExternalEffectRecord Effect(IntegrationJob job, DateTimeOffset? completedAt, string? outcome) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = w.Tenant.Id,
            EffectType = MarketplaceJobTypes.PriceInventorySync,
            IdempotencyKey = job.EffectIdempotencyKey!,
            CreatedAt = now.AddDays(-3),
            CompletedAt = completedAt,
            Outcome = outcome,
            ConnectionId = w.Connection.Id
        };
        await SeedAsync(w, openEffect, unclearNoRecord, unclearSettled, refused, recent, batch, later, run,
            Row(later, w.OfferA, "A", PriceStockSendResults.Applied, now.AddMinutes(-5)),
            Effect(openEffect, null, null), Effect(unclearSettled, now.AddDays(-1), ExternalEffectReconcilePolicy.SupersededOutcome));

        // Only the unclear request whose record a later confirmed send already closed SUPERSEDED.
        Assert.Equal(1, await CloseAsync(w));

        Assert.Equal(JobStatus.Cancelled, (await ReadAsync(unclearSettled.Id)).Status);
        Assert.Equal(JobStatus.Dead, (await ReadAsync(openEffect.Id)).Status);
        Assert.Equal(JobStatus.Dead, (await ReadAsync(unclearNoRecord.Id)).Status);
        Assert.Equal(JobStatus.Blocked, (await ReadAsync(refused.Id)).Status);
        Assert.Equal(JobStatus.Blocked, (await ReadAsync(recent.Id)).Status);
        Assert.Equal(JobStatus.Blocked, (await ReadAsync(batch.Id)).Status);

        // Once the run ended, its old batch closes like any other send.
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, FullStockReconcilePolicy.Incomplete));
        Assert.Equal(1, await CloseAsync(w));
        Assert.Equal(JobStatus.Cancelled, (await ReadAsync(batch.Id)).Status);
    }

    // Owner, 19 Dec 2026: a price/stock job awaiting review (a partly refused batch) closes once a later successful send of the
    // same connection confirmed every line it left open; its own accepted line needs nothing later. Partly covered, only
    // covered by itself, or ended less than an hour ago, it stays.
    [PostgreSqlFact]
    public async Task A_partial_review_closes_once_later_sends_confirmed_every_refused_line_and_a_partly_covered_one_stays()
    {
        var w = NewWorld("pi-review");
        var now = fixture.Now;
        var offerC = Guid.CreateVersion7();
        var lines = new[] { (w.OfferA, "A"), (w.OfferB, "B") };
        var review = Job(w.Tenant.Id, w.Connection.Id, JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE", now.AddDays(-3), lines);
        var partly = Job(w.Tenant.Id, w.Connection.Id, JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE", now.AddDays(-3), [(w.OfferA, "A"), (offerC, "C")]);
        var selfOnly = Job(w.Tenant.Id, w.Connection.Id, JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE", now.AddDays(-3), [(w.OfferA, "A")]);
        var recent = Job(w.Tenant.Id, w.Connection.Id, JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE", now.AddMinutes(-40), lines);
        var later = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferB, "B")]);
        var newest = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddMinutes(-10), [(w.OfferB, "B")]);
        var reviewEnded = review.CompletedAt!.Value;
        await SeedAsync(w, review, partly, selfOnly, recent, later, newest,
            Row(review, w.OfferA, "A", PriceStockSendResults.Applied, reviewEnded.AddSeconds(-5)),
            Row(review, w.OfferB, "B", PriceStockSendResults.Rejected, reviewEnded.AddSeconds(-5)),
            Row(partly, w.OfferA, "A", PriceStockSendResults.Rejected, reviewEnded.AddSeconds(-5)),
            Row(partly, offerC, "C", PriceStockSendResults.Rejected, reviewEnded.AddSeconds(-5)),
            Row(selfOnly, w.OfferA, "A", PriceStockSendResults.Applied, reviewEnded.AddSeconds(-5)),
            Row(recent, w.OfferA, "A", PriceStockSendResults.Applied, now.AddMinutes(-41)),
            Row(later, w.OfferB, "B", PriceStockSendResults.Applied, now.AddDays(-1)),
            Row(newest, w.OfferB, "B", PriceStockSendResults.Applied, now.AddMinutes(-10)));

        Assert.Equal(1, await CloseAsync(w));

        var closed = await ReadAsync(review.Id);
        Assert.Equal(JobStatus.Cancelled, closed.Status);
        Assert.Equal(PriceInventoryJobSupersession.Code, closed.LastErrorCode);
        Assert.Contains("inceleme bekleyen bu eski kayıt kapatıldı", closed.LastErrorSummary);
        Assert.Equal(reviewEnded.UtcTicks / 10, closed.CompletedAt!.Value.UtcTicks / 10);
        Assert.Equal(JobStatus.ManualReview, (await ReadAsync(partly.Id)).Status);
        Assert.Equal(JobStatus.ManualReview, (await ReadAsync(selfOnly.Id)).Status);
        Assert.Equal(JobStatus.ManualReview, (await ReadAsync(recent.Id)).Status);
        Assert.Equal(0, await CloseAsync(w));
    }

    // A review whose request is still open or unresolved at the marketplace stays, however well later sends covered it.
    [PostgreSqlFact]
    public async Task A_review_with_an_open_or_unresolved_effect_record_stays()
    {
        var w = NewWorld("pi-review-effect");
        var now = fixture.Now;
        var open = Job(w.Tenant.Id, w.Connection.Id, JobStatus.ManualReview, "PRICE_INVENTORY_BATCH_EXPIRED", now.AddDays(-3), [(w.OfferA, "A")]);
        var unresolved = Job(w.Tenant.Id, w.Connection.Id, JobStatus.ManualReview, "PRICE_INVENTORY_BATCH_EXPIRED", now.AddDays(-3), [(w.OfferA, "A")]);
        var later = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferA, "A")]);
        ExternalEffectRecord Effect(IntegrationJob job, DateTimeOffset? completedAt, string? outcome) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = w.Tenant.Id,
            EffectType = MarketplaceJobTypes.PriceInventorySync,
            IdempotencyKey = job.EffectIdempotencyKey!,
            CreatedAt = now.AddDays(-3),
            CompletedAt = completedAt,
            Outcome = outcome,
            ConnectionId = w.Connection.Id
        };
        await SeedAsync(w, open, unresolved, later, Row(later, w.OfferA, "A", PriceStockSendResults.Applied, now.AddDays(-1)),
            Effect(open, null, null), Effect(unresolved, now.AddDays(-2), ExternalEffectReconcilePolicy.UnresolvedOutcome));

        Assert.Equal(0, await CloseAsync(w));
        Assert.Equal(JobStatus.ManualReview, (await ReadAsync(open.Id)).Status);
        Assert.Equal(JobStatus.ManualReview, (await ReadAsync(unresolved.Id)).Status);
    }

    // A later send whose row says SUPERSEDED (its request was overtaken by a newer one of the same values, which the
    // marketplace took: IND-007) covers like an APPLIED one.
    [PostgreSqlFact]
    public async Task A_later_superseded_send_log_row_covers_the_failed_job_like_an_applied_one()
    {
        var w = NewWorld("pi-superseded-row");
        var now = fixture.Now;
        var failed = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Dead, "REMOTE_5XX", now.AddDays(-2), [(w.OfferA, "A"), (w.OfferB, "B")]);
        var later = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferA, "A"), (w.OfferB, "B")]);
        await SeedAsync(w, failed, later, Row(later, w.OfferA, "A", PriceStockSendResults.Superseded, now.AddDays(-1)), Row(later, w.OfferB, "B", PriceStockSendResults.Applied, now.AddDays(-1)));

        Assert.Equal(1, await CloseAsync(w));
        var closed = await ReadAsync(failed.Id);
        Assert.Equal(JobStatus.Cancelled, closed.Status);
        Assert.Equal(PriceInventoryJobSupersession.Code, closed.LastErrorCode);
    }

    // A round clears CurrentJobId when it reads the batch's answer, so a run stopped before that (a cancel while the batch was
    // no longer waiting) keeps naming its last batch. A run that has ended reads no batch again: the failed batch a later
    // send covered closes like any other send (until 15 Dec 2026 it stayed "Hata" for good while the ended run named it).
    [PostgreSqlTheory]
    [InlineData(FullStockReconcilePolicy.Completed)]
    [InlineData(FullStockReconcilePolicy.Incomplete)]
    [InlineData(FullStockReconcilePolicy.Cancelled)]
    public async Task The_current_batch_of_a_finished_reconcile_run_closes_although_the_run_names_it(string runStatus)
    {
        var w = NewWorld("pi-finished-run");
        var (batch, _) = await SeedNamedBatchAsync(w, runStatus);

        Assert.Equal(1, await CloseAsync(w));
        var closed = await ReadAsync(batch.Id);
        Assert.Equal(JobStatus.Cancelled, closed.Status);
        Assert.Equal(PriceInventoryJobSupersession.Code, closed.LastErrorCode);
    }

    // The mirror: while the run is running or paused it may still read its current batch's status (Devam Et, the next round),
    // so the batch stays as it is; once the run ends, the batch closes.
    [PostgreSqlTheory]
    [InlineData(FullStockReconcilePolicy.Running)]
    [InlineData(FullStockReconcilePolicy.Paused)]
    public async Task The_current_batch_of_an_active_reconcile_run_is_kept(string runStatus)
    {
        var w = NewWorld("pi-active-run");
        var (batch, runId) = await SeedNamedBatchAsync(w, runStatus);

        Assert.Equal(0, await CloseAsync(w));
        Assert.Equal(JobStatus.Blocked, (await ReadAsync(batch.Id)).Status);

        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed));
        Assert.Equal(1, await CloseAsync(w));
        Assert.Equal(JobStatus.Cancelled, (await ReadAsync(batch.Id)).Status);
    }

    // A refused batch of a run that still names it as its current batch, and a later send that confirmed its line.
    private async Task<(IntegrationJob Batch, Guid RunId)> SeedNamedBatchAsync(World w, string runStatus)
    {
        var now = fixture.Now;
        var runId = Guid.CreateVersion7();
        var batch = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Blocked, "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", now.AddDays(-3), [(w.OfferA, "A")], FullStockReconcilePolicy.BatchDedupKey(runId, 0));
        var later = Job(w.Tenant.Id, w.Connection.Id, JobStatus.Succeeded, null, now.AddDays(-1), [(w.OfferA, "A")]);
        var run = new FullStockReconcileRun
        {
            Id = runId,
            TenantId = w.Tenant.Id,
            ConnectionId = w.Connection.Id,
            Status = runStatus,
            Trigger = FullStockReconcilePolicy.ScheduledTrigger,
            RequestKey = $"k-{runId:N}",
            PlannedJson = "[]",
            BatchSize = 500,
            CurrentJobId = batch.Id,
            CreatedAt = now.AddDays(-3),
            UpdatedAt = now.AddDays(-3),
            Version = 1
        };
        await SeedAsync(w, batch, later, run, Row(later, w.OfferA, "A", PriceStockSendResults.Applied, now.AddDays(-1)));
        return (batch, runId);
    }
}
