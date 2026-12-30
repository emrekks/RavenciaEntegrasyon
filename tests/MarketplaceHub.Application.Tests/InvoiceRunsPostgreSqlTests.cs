using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The life of an invoice run (owner, 27 Dec 2026): from the owner's press to the end of the chain, one row in Çalışanlar and one
// notice in the bell, whoever finishes the invoice. Every time here is relative to one fixed moment, never to the clock.
[Collection("postgres-integration")]
public sealed class InvoiceRunsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 13, 23, 0, TimeSpan.Zero);

    private sealed record World(Guid TenantId, Guid MarketplaceId, Guid ProviderId, Guid ProfileId, Guid PolicyId);
    private sealed record Sale(Guid InvoiceId, Guid JobId, string OrderNumber);

    // The tab is closed, the api restarts: nothing but the sweep looks at the run, and it ends all the same.
    [PostgreSqlFact]
    public Task The_sweep_ends_a_run_nobody_watches_and_tells_it_once() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var runId = await StartAsync(world, Now, sale);
        Assert.Equal(("Fatura Kesiliyor", "TEST-1", "ISSUING", 1), await RowAsync(world, Now));

        await MoveAsync(sale, InvoiceStatus.Submitted);
        await SweepAsync(Now.AddMinutes(2));
        Assert.Equal("AWAITING_PROVIDER", (await RowAsync(world, Now.AddMinutes(2)))!.Value.Step);
        await MoveAsync(sale, InvoiceStatus.Accepted, reference: "remote");
        Assert.Equal("DELIVERING", (await RowAsync(world, Now.AddMinutes(9)))!.Value.Step);
        await MoveAsync(sale, InvoiceStatus.Completed);
        await EndJobAsync(sale);
        await SweepAsync(Now.AddMinutes(10));
        await SweepAsync(Now.AddMinutes(12));

        Assert.Null(await RowAsync(world, Now.AddMinutes(12)));
        var notice = Assert.Single(await NoticesAsync(world));
        Assert.Equal((BackgroundRunPolicy.NoticeKey(runId!.Value), "SUCCESS", "INVOICE", "Fatura Kesildi", "Fatura kesildi ve Hepsiburada'ya iletildi.", (Guid?)null),
            (notice.ClientKey, notice.Severity, notice.Category, notice.Title, notice.Message, notice.UserId));
        Assert.Contains("#TEST-1", notice.Payload, StringComparison.Ordinal);
    });

    // Two workers and the request settle at the same moment: the run's row is locked, one of them ends it.
    [PostgreSqlFact]
    public Task Two_workers_that_settle_at_once_end_the_run_once() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var runId = (await StartAsync(world, Now, sale))!.Value;
        await MoveAsync(sale, InvoiceStatus.Completed, reference: "remote");
        var settled = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var db = fixture.CreateContext();
            return await InvoiceRuns.SettleAsync(db, world.TenantId, runId, Now.AddMinutes(1), CancellationToken.None);
        }));
        Assert.Single(settled, ended => ended);
        Assert.Single(await NoticesAsync(world));
    });

    [PostgreSqlFact]
    public Task The_same_order_confirmed_twice_is_one_row() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        Assert.NotNull(await StartAsync(world, Now, sale));
        // The same answer again, then a second press with a job of its own while the first one runs.
        Assert.Null(await StartAsync(world, Now.AddSeconds(1), sale));
        Assert.Null(await StartAsync(world, Now.AddSeconds(2), sale with { JobId = Guid.CreateVersion7() }));
        await MoveAsync(sale, InvoiceStatus.Completed, reference: "remote");
        await SweepAsync(Now.AddMinutes(2));
        // The first answer once more after the end: no new run, no second notice.
        Assert.Null(await StartAsync(world, Now.AddMinutes(3), sale));
        await SweepAsync(Now.AddMinutes(4));
        Assert.Single(await NoticesAsync(world));
        Assert.Equal(1, await CountRunsAsync(world));
    });

    // The marketplace refuses for hours and the panel tries again by itself: the row stays, and nothing is told until it ends.
    [PostgreSqlFact]
    public Task A_delivery_tried_again_for_hours_keeps_its_row_until_it_is_there() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Accepted, reference: "remote");
        await StartAsync(world, Now, sale);
        await EndJobAsync(sale);
        await ChangeAsync(sale, invoice => { invoice.DeliveryRetryAttempts = 3; invoice.DeliveryRetryNextAt = Now.AddHours(8); });
        await SweepAsync(Now.AddHours(7));
        Assert.Equal("DELIVERING", (await RowAsync(world, Now.AddHours(7)))!.Value.Step);
        Assert.Empty(await NoticesAsync(world));
        await MoveAsync(sale, InvoiceStatus.Completed);
        await SweepAsync(Now.AddHours(8));
        Assert.Equal("Fatura Kesildi", Assert.Single(await NoticesAsync(world)).Title);
    });

    [PostgreSqlFact]
    public Task An_invoice_that_goes_to_review_ends_the_run_and_is_told_by_its_problem_notice_alone() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitted);
        await StartAsync(world, Now, sale);
        await MoveAsync(sale, InvoiceStatus.ManualReview, code: InvoiceProblemNoticePolicy.RemoteStatusMappingRequiredCode, reference: "remote");
        // Its job still runs: the row waits for it.
        await SweepAsync(Now.AddMinutes(2));
        Assert.NotNull(await RowAsync(world, Now.AddMinutes(2)));
        await EndJobAsync(sale);
        await SweepAsync(Now.AddMinutes(4));
        Assert.Null(await RowAsync(world, Now.AddMinutes(4)));
        var notice = Assert.Single(await NoticesAsync(world));
        Assert.StartsWith(InvoiceProblemNoticePolicy.KeyPrefix, notice.ClientKey, StringComparison.Ordinal);
        Assert.Equal(BackgroundRunItemStatuses.Unknown, await ReadAsync(db => db.Set<BackgroundRunItem>().Where(x => x.TenantId == world.TenantId).Select(x => x.Status).SingleAsync()));
    });

    // "Tekrar Gönder" of an invoice in trouble: the old problem does not end the new run; delivered, its problem notice closes as solved and says so.
    [PostgreSqlFact]
    public Task A_resend_that_arrives_is_told_once_by_the_problem_it_solves() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.MarketplacePending, reference: "remote");
        await MoveAsync(sale, InvoiceStatus.MarketplaceFailed, code: "TEST_REFUSED");
        await StartAsync(world, Now, deliveryOnly: true, sale);
        await SweepAsync(Now.AddMinutes(2));
        Assert.Equal(("Fatura İletiliyor", "TEST-1", "DELIVERING", 1), await RowAsync(world, Now.AddMinutes(2)));
        await MoveAsync(sale, InvoiceStatus.Completed);
        await SweepAsync(Now.AddMinutes(4));
        Assert.Null(await RowAsync(world, Now.AddMinutes(4)));
        Assert.Equal((InvoiceProblemNoticePolicy.ResolvedTitle, "SUCCESS"), Assert.Single(await NoticesAsync(world)) is var notice ? (notice.Title, notice.Severity) : default);
    });

    // Refused again: the open problem notice stays as it was and raises no second one, so the run says that this try failed too.
    [PostgreSqlFact]
    public Task A_resend_that_is_refused_again_is_told() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.MarketplacePending, reference: "remote");
        await MoveAsync(sale, InvoiceStatus.MarketplaceFailed, code: "TEST_REFUSED");
        var runId = await StartAsync(world, Now, deliveryOnly: true, sale);
        await MoveAsync(sale, InvoiceStatus.MarketplacePending);
        await MoveAsync(sale, InvoiceStatus.MarketplaceFailed, code: "TEST_REFUSED");
        await EndJobAsync(sale);
        await SweepAsync(Now.AddMinutes(2));
        var told = Assert.Single(await NoticesAsync(world), notice => notice.ClientKey == BackgroundRunPolicy.NoticeKey(runId!.Value));
        Assert.Equal(("WARNING", "Fatura Hepsiburada'ya iletilemedi; nedeni Faturalar sayfasında."), (told.Severity, told.Message));
    });

    [PostgreSqlFact]
    public Task A_bulk_counts_as_it_goes_and_ends_with_one_notice() => WithWorldAsync(async world =>
    {
        var done = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var refused = await SaleAsync(world, "TEST-2", InvoiceStatus.Submitting);
        var last = await SaleAsync(world, "TEST-3", InvoiceStatus.Submitting);
        var runId = await StartAsync(world, Now, done, refused, last);
        await MoveAsync(done, InvoiceStatus.Completed, reference: "remote-1");
        await MoveAsync(refused, InvoiceStatus.Rejected, code: "REMOTE_STATUS_40");
        await EndJobAsync(refused);
        await SweepAsync(Now.AddMinutes(2));
        await using (var db = fixture.CreateContext())
        {
            var view = Assert.Single(await new BackgroundRunService(db, TimeProvider.System).ActiveAsync(world.TenantId, CancellationToken.None));
            Assert.Equal(("3 Fatura Kesiliyor", 3, 1, 1, (string?)null), (view.Title, view.Total, view.Succeeded, view.Failed, view.Step));
            // The returns list asks which returns a bulk decision holds: an invoice is none of them.
            Assert.Empty(await new BackgroundRunService(db, TimeProvider.System).OpenSubjectsAsync(world.TenantId, CancellationToken.None));
        }
        await MoveAsync(last, InvoiceStatus.Completed, reference: "remote-3");
        await SweepAsync(Now.AddMinutes(4));
        var notice = Assert.Single(await NoticesAsync(world), row => row.ClientKey == BackgroundRunPolicy.NoticeKey(runId!.Value));
        Assert.Equal(("WARNING", "2 fatura kesildi ve Hepsiburada'ya iletildi, 1 fatura kesilmedi; nedenleri ayrıntısında.", 3), (notice.Severity, notice.Message, notice.Count));
    });

    // An invoice issued long ago goes with a new one in one press: the row and the end say which was issued now.
    [PostgreSqlFact]
    public Task A_bulk_that_only_delivers_some_says_so() => WithWorldAsync(async world =>
    {
        var issued = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var before = await SaleAsync(world, "TEST-2", InvoiceStatus.Accepted, reference: "remote-2");
        await using (var db = fixture.CreateContext())
            await InvoiceRuns.StartAsync(db, world.TenantId, Guid.NewGuid(), [new(issued.InvoiceId, issued.JobId, false), new(before.InvoiceId, before.JobId, true)], Now, CancellationToken.None);
        Assert.Equal("2 Fatura İşleniyor", (await RowAsync(world, Now))!.Value.Title);
        await MoveAsync(issued, InvoiceStatus.Completed, reference: "remote-1");
        await MoveAsync(before, InvoiceStatus.Completed);
        await SweepAsync(Now.AddMinutes(2));
        Assert.Equal(("1 Fatura Kesildi, 1 Fatura İletildi", "1 fatura kesildi ve Hepsiburada'ya iletildi, 1 önceden kesilmiş fatura Hepsiburada'ya iletildi."),
            Assert.Single(await NoticesAsync(world)) is var notice ? (notice.Title, notice.Message) : default);
    });

    // Its job died and the bell said so: two hours later the run ends without saying "unknown" a second time.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_stopped_job_is_told_once(bool alerted) => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var other = await SaleAsync(world, "TEST-2", InvoiceStatus.Submitting);
        await StartAsync(world, Now, sale);
        var stopped = alerted ? sale : other;
        await ReadAsync(db => db.IntegrationJobs.Where(x => x.Id == sale.JobId || x.Id == other.JobId).ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, job => job.Id == stopped.JobId ? JobStatus.Dead : JobStatus.Succeeded)
            .SetProperty(job => job.CompletedAt, Now.AddMinutes(1)).SetProperty(job => job.LastErrorCode, "TEST_STOPPED")));
        // The pass reads every workspace, also the stopped jobs other classes left in this database: only this one's bell is judged.
        await using (var db = fixture.CreateContext()) await JobFailureAlerts.RaiseAsync(db, Now.AddMinutes(2), TimeSpan.FromMinutes(30), CancellationToken.None);
        Assert.Equal("Arka Plan İşi Durdu", Assert.Single(await NoticesAsync(world)).Title);
        await SweepAsync(Now + InvoiceRunPolicy.QuietBeforeIssue + TimeSpan.FromMinutes(1));
        Assert.Null(await RowAsync(world, Now.AddHours(3)));
        var titles = (await NoticesAsync(world)).Select(notice => notice.Title).Order(StringComparer.Ordinal);
        Assert.Equal(alerted ? ["Arka Plan İşi Durdu"] : ["Arka Plan İşi Durdu", "Fatura Sonucu Bilinmiyor"], titles);
    });

    // A worker of the release before this one still sweeps while a deploy replaces it: it takes an item with an ended job for a lost
    // return decision, and leaves one without a job id alone for five minutes.
    [PostgreSqlFact]
    public Task The_item_names_no_job_for_the_sweep_of_the_release_before() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitted);
        await StartAsync(world, Now, sale);
        Assert.Null(await ReadAsync(db => db.Set<BackgroundRunItem>().Where(x => x.TenantId == world.TenantId).Select(x => x.JobId).SingleAsync()));
    });

    [PostgreSqlFact]
    public Task A_run_closes_at_its_limit_whatever_its_job_does() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        await StartAsync(world, Now, sale);
        await SweepAsync(Now + InvoiceRunPolicy.MaximumAge - TimeSpan.FromMinutes(1));
        Assert.Empty(await NoticesAsync(world));
        await SweepAsync(Now + InvoiceRunPolicy.MaximumAge);
        Assert.Equal(("WARNING", "Fatura Sonucu Bilinmiyor"), Assert.Single(await NoticesAsync(world)) is var notice ? (notice.Severity, notice.Title) : default);
        Assert.Null(await RowAsync(world, Now + InvoiceRunPolicy.MaximumAge));
    });

    // The opened notice (owner, 30 Dec 2026): every invoice with its amount, what became of it, why, what to do and the job that tells it.
    [PostgreSqlFact]
    public Task The_opened_run_tells_each_invoice_as_it_stands_now() => WithWorldAsync(async world =>
    {
        var done = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var refused = await SaleAsync(world, "TEST-2", InvoiceStatus.Submitting);
        var runId = (await StartAsync(world, Now, done, refused))!.Value;
        await MoveAsync(done, InvoiceStatus.Completed, reference: "remote-1");
        await EndJobAsync(done);
        await MoveAsync(refused, InvoiceStatus.Rejected, code: "EFATURAM_REQUEST_REJECTED");
        await StopJobAsync(refused, "EFATURAM_REQUEST_REJECTED");
        await SweepAsync(Now.AddMinutes(2));

        var issued = await OpenedAsync(world, runId, "TEST-1");
        Assert.Equal((InvoiceRunOutcomes.Delivered, false, 120m, "TRY", (string?)null, (string?)null, done.JobId),
            (issued.Invoice!.Outcome, issued.Invoice.SettledLater, issued.Invoice.Amount, issued.Invoice.Currency, issued.Invoice.Reason, issued.Invoice.NextStep, issued.JobId));
        var stopped = await OpenedAsync(world, runId, "TEST-2");
        Assert.Equal((InvoiceRunOutcomes.NotIssued, false, refused.JobId), (stopped.Invoice!.Outcome, stopped.Invoice.SettledLater, stopped.JobId));
        Assert.Contains("hiçbir fatura kesilmedi. Neden: E-Faturam isteği reddetti.", stopped.Invoice.Reason, StringComparison.Ordinal);
        Assert.StartsWith("Nedenini düzeltin", stopped.Invoice.NextStep, StringComparison.Ordinal);

        // Issued by a try of its own after the run had ended: never told as not issued, and the job to open is the one that did it.
        var again = await JobAsync(world, refused, Now.AddHours(1), JobStatus.Succeeded);
        await MoveAsync(refused, InvoiceStatus.Completed, reference: "remote-2");
        var later = await OpenedAsync(world, runId, "TEST-2");
        Assert.Equal((InvoiceRunOutcomes.Delivered, true, "E-Faturam isteği reddetti.", (string?)null, (string?)null, again),
            (later.Invoice!.Outcome, later.Invoice.SettledLater, later.Invoice.FirstReason, later.Invoice.Reason, later.Invoice.NextStep, later.JobId));
        Assert.Equal(BackgroundRunItemStatuses.Failed, later.Status);

        // Nothing is written by the reading, and another workspace gets nothing.
        Assert.Equal(1, await CountRunsAsync(world));
        await using var db = fixture.CreateContext();
        Assert.Null(await new BackgroundRunService(db, new At(Now)).DetailAsync(Guid.CreateVersion7(), runId, CancellationToken.None));
    });

    [PostgreSqlFact]
    public Task An_invoice_still_going_names_its_open_job_and_no_problem() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var runId = (await StartAsync(world, Now, sale))!.Value;
        var going = await OpenedAsync(world, runId, "TEST-1");
        Assert.Equal((InvoiceRunOutcomes.Issuing, (string?)null, (string?)null, sale.JobId), (going.Invoice!.Outcome, going.Invoice.Reason, going.Invoice.NextStep, going.JobId));
    });

    // A set-aside record speaks for the invoice that took its place: a newer draft, or the older invoice found at E-Faturam and taken back.
    [PostgreSqlTheory]
    [InlineData(1)]
    [InlineData(-1)]
    public Task A_record_set_aside_is_told_by_the_invoice_in_its_place(int days) => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var runId = (await StartAsync(world, Now, sale))!.Value;
        await ChangeAsync(sale, invoice => { invoice.Status = InvoiceStatus.CancelledLocal; invoice.SequencePurpose = "REPLACED"; invoice.IdempotencyKey = $"replaced:{invoice.Id:N}"; invoice.OrderFiscalGuarded = false; });
        await EndJobAsync(sale);
        await SweepAsync(Now.AddMinutes(2));
        Assert.Equal(InvoiceRunOutcomes.Withdrawn, (await OpenedAsync(world, runId, "TEST-1")).Invoice!.Outcome);

        await using (var db = fixture.CreateContext())
        {
            var set = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == sale.InvoiceId);
            set.Id = Guid.CreateVersion7();
            (set.SequencePurpose, set.PackageId, set.IdempotencyKey, set.OrderFiscalGuarded, set.Status, set.CreatedAt) = ("SALE", null, $"run:{set.Id:N}", true, InvoiceStatus.Completed, Now.AddDays(days));
            set.ExternalReference = $"remote-{set.Id:N}";
            db.Invoices.Add(set);
            await db.SaveChangesAsync();
        }
        var told = (await OpenedAsync(world, runId, "TEST-1")).Invoice!;
        Assert.Equal((InvoiceRunOutcomes.Delivered, true, (string?)null, (string?)null), (told.Outcome, told.SettledLater, told.Reason, told.NextStep));
    });

    // The notice is kept seven days: a try of the fourth day is going on, although the run itself closed at three.
    [PostgreSqlFact]
    public Task A_try_of_today_on_an_old_run_is_still_going() => WithWorldAsync(async world =>
    {
        var sale = await SaleAsync(world, "TEST-1", InvoiceStatus.Rejected);
        var runId = (await StartAsync(world, Now, sale))!.Value;
        await StopJobAsync(sale, "EFATURAM_REQUEST_REJECTED");
        await SweepAsync(Now.AddMinutes(2));
        var again = await JobAsync(world, sale, Now.AddDays(4), JobStatus.Pending);
        await MoveAsync(sale, InvoiceStatus.Submitting);
        var going = await OpenedAsync(world, runId, "TEST-1", Now.AddDays(4));
        Assert.Equal((InvoiceRunOutcomes.Issuing, (string?)null, again), (going.Invoice!.Outcome, going.Invoice.Reason, going.JobId));
    });

    // Nothing is left to do: the owner added the order's invoice by hand, or the order was cancelled and needs none.
    [PostgreSqlFact]
    public Task An_order_that_waits_for_no_invoice_is_not_told_to_issue_one() => WithWorldAsync(async world =>
    {
        var byHand = await SaleAsync(world, "TEST-1", InvoiceStatus.Submitting);
        var cancelled = await SaleAsync(world, "TEST-2", InvoiceStatus.Submitting);
        var runId = (await StartAsync(world, Now, byHand, cancelled))!.Value;
        await MoveAsync(byHand, InvoiceStatus.Rejected, code: InvoiceProblemNoticePolicy.BuyerRejectedCode, reference: "remote");
        await MoveAsync(cancelled, InvoiceStatus.Rejected, code: "EFATURAM_REQUEST_REJECTED");
        await EndJobAsync(byHand);
        await EndJobAsync(cancelled);
        await SweepAsync(Now.AddMinutes(2));
        Assert.Equal(InvoiceRunOutcomes.BuyerRejected, (await OpenedAsync(world, runId, "TEST-1")).Invoice!.Outcome);

        await ChangeAsync(byHand, invoice => { invoice.SequencePurpose = "REPLACED"; invoice.IdempotencyKey = $"replaced:{invoice.Id:N}"; invoice.OrderFiscalGuarded = false; });
        await using (var db = fixture.CreateContext())
        {
            var orderId = await db.Invoices.Where(x => x.Id == byHand.InvoiceId).Select(x => x.OrderId).SingleAsync();
            db.ManualOrderInvoiceDocuments.Add(new ManualOrderInvoiceDocument
            {
                Id = Guid.CreateVersion7(),
                TenantId = world.TenantId,
                OrderId = orderId,
                ConnectionId = world.MarketplaceId,
                IdempotencyKey = $"manual:{orderId:N}",
                DocumentType = "PDF",
                DocumentUrl = "https://example.test/fatura.pdf",
                Status = "ACTIVE",
                CreatedAt = Now,
                UpdatedAt = Now
            });
            await db.SaveChangesAsync();
            var cancelledOrder = await db.Invoices.Where(x => x.Id == cancelled.InvoiceId).Select(x => x.OrderId).SingleAsync();
            await db.ShipmentPackages.Where(x => x.OrderId == cancelledOrder).ExecuteUpdateAsync(x => x.SetProperty(package => package.Status, ShipmentPackageStatus.Cancelled));
        }
        var added = (await OpenedAsync(world, runId, "TEST-1")).Invoice!;
        Assert.Equal((InvoiceRunOutcomes.ManualDocument, (string?)null, (string?)null), (added.Outcome, added.NextStep, added.InvoiceNumber));
        var due = (await OpenedAsync(world, runId, "TEST-2")).Invoice!;
        Assert.Equal((InvoiceRunOutcomes.NoInvoiceDue, (string?)null), (due.Outcome, due.NextStep));
    });

    private async Task<BackgroundRunItemView> OpenedAsync(World world, Guid runId, string orderNumber, DateTimeOffset? at = null)
    {
        await using var db = fixture.CreateStrictContext();
        var detail = await new BackgroundRunService(db, new At(at ?? Now.AddHours(2))).DetailAsync(world.TenantId, runId, CancellationToken.None);
        return Assert.Single(detail!.Items, item => item.Label == orderNumber);
    }

    private async Task StopJobAsync(Sale sale, string code) =>
        await ReadAsync(db => db.IntegrationJobs.Where(x => x.Id == sale.JobId).ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, JobStatus.ManualReview).SetProperty(job => job.CompletedAt, Now)
            .SetProperty(job => job.LastErrorCode, code)));

    private async Task<Guid> JobAsync(World world, Sale sale, DateTimeOffset at, JobStatus status)
    {
        var job = SubmitJob(world, sale.InvoiceId, at);
        await using var db = fixture.CreateContext();
        db.Add(job);
        await db.SaveChangesAsync();
        await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(x => x.SetProperty(row => row.Status, status).SetProperty(row => row.CompletedAt, at));
        return job.Id;
    }

    // The store cannot be reached: the caller gets no run and no exception, so the issuing goes on.
    [Fact]
    public async Task A_run_that_cannot_be_written_never_reaches_the_invoice()
    {
        await using var services = new ServiceCollection().AddScoped<AppDbContext>(_ => throw new InvalidOperationException("no database in this test")).BuildServiceProvider();
        var runs = new InvoiceRunService(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<InvoiceRunService>.Instance);
        Assert.Null(await runs.StartAsync(Guid.NewGuid(), Guid.NewGuid(), [new(Guid.NewGuid(), Guid.NewGuid(), false)]));
        await runs.SettleAsync(Guid.NewGuid(), Guid.NewGuid());
        await runs.SettleInvoiceAsync(Guid.NewGuid(), $"{{\"invoiceId\":\"{Guid.NewGuid()}\"}}");
        await runs.SettleInvoiceAsync(Guid.NewGuid(), "not json");
    }

    private Task<Guid?> StartAsync(World world, DateTimeOffset at, params Sale[] sales) => StartAsync(world, at, deliveryOnly: false, sales);

    private async Task<Guid?> StartAsync(World world, DateTimeOffset at, bool deliveryOnly, params Sale[] sales)
    {
        await using var db = fixture.CreateContext();
        return await InvoiceRuns.StartAsync(db, world.TenantId, Guid.NewGuid(), [.. sales.Select(sale => new InvoiceRunStart(sale.InvoiceId, sale.JobId, deliveryOnly))], at, CancellationToken.None);
    }

    private async Task SweepAsync(DateTimeOffset at)
    {
        await using var db = fixture.CreateStrictContext();
        await BackgroundRunSweep.SweepAsync(db, new At(at), CancellationToken.None);
    }

    private sealed class At(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private async Task<(string Title, string? Label, string? Step, int Total)?> RowAsync(World world, DateTimeOffset at)
    {
        await using var db = fixture.CreateContext();
        var view = (await new BackgroundRunService(db, new At(at)).ActiveAsync(world.TenantId, CancellationToken.None)).SingleOrDefault();
        return view is null ? null : (view.Title, view.Label, view.Step, view.Total);
    }

    private async Task<T> ReadAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        await using var db = fixture.CreateContext();
        return await read(db);
    }

    private Task<List<PanelNotification>> NoticesAsync(World world) =>
        ReadAsync(db => db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == world.TenantId).OrderBy(x => x.ClientKey).ToListAsync());

    private Task<int> CountRunsAsync(World world) => ReadAsync(db => db.Set<BackgroundRun>().CountAsync(x => x.TenantId == world.TenantId));

    private Task MoveAsync(Sale sale, InvoiceStatus status, string? code = null, string? reference = null) => ChangeAsync(sale, invoice =>
    {
        invoice.Status = status;
        invoice.LastErrorCode = code;
        invoice.ExternalReference = reference is null ? invoice.ExternalReference : $"{reference}-{sale.InvoiceId:N}";
    });

    private async Task ChangeAsync(Sale sale, Action<Invoice> change)
    {
        await using var db = fixture.CreateContext();
        var invoice = await db.Invoices.SingleAsync(x => x.Id == sale.InvoiceId);
        change(invoice);
        invoice.BumpVersion();
        await db.SaveChangesAsync();
    }

    private async Task EndJobAsync(Sale sale) =>
        await ReadAsync(db => db.IntegrationJobs.Where(x => x.Id == sale.JobId).ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, JobStatus.Succeeded).SetProperty(job => job.CompletedAt, Now)));

    private async Task WithWorldAsync(Func<World, Task> story)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"invrun-{Guid.NewGuid():N}"[..30], DisplayName = "invoice runs", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var marketplace = Connection(tenant.Id, PlatformCodes.Hepsiburada);
        var provider = Connection(tenant.Id, PlatformCodes.TrendyolEFaturam);
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now };
        var policy = new InvoicePolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProviderConnectionId = provider.Id,
            TriggerState = "MANUAL_CONFIRMED",
            PackageScope = "SHIPMENT_PACKAGE",
            DueRule = "IMMEDIATE",
            RoundingRule = "LINE_HALF_AWAY_FROM_ZERO",
            AdjustmentRule = "REJECT_OVER_ONE_KURUS",
            CreatedAt = Now,
            UpdatedAt = Now
        };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.AddRange(marketplace, provider);
            db.LegalEntityProfiles.Add(profile);
            db.InvoicePolicies.Add(policy);
            await db.SaveChangesAsync();
        }
        try { await story(new(tenant.Id, marketplace.Id, provider.Id, profile.Id, policy.Id)); }
        finally { await DeleteAsync(tenant.Id); }
    }

    private static PlatformConnection Connection(Guid tenantId, string platformCode) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = platformCode,
        ExternalStoreId = $"{platformCode}-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "1.0.0",
        SettingsJson = "{}"
    };

    // An order with its invoice and the job the owner's press queued.
    private async Task<Sale> SaleAsync(World world, string orderNumber, InvoiceStatus status, string? reference = null)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.TenantId,
            ConnectionId = world.MarketplaceId,
            ExternalOrderId = $"{orderNumber}-ext",
            OrderNumber = orderNumber,
            Currency = "TRY",
            GrossAmount = 120m,
            NetAmount = 120m,
            OrderedAt = Now.AddDays(-3),
            LastRemoteModifiedAt = Now.AddDays(-3),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = Now,
            UpdatedAt = Now,
            Version = 1
        }.Derived();
        var package = new ShipmentPackage
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.TenantId,
            ConnectionId = world.MarketplaceId,
            OrderId = order.Id,
            ExternalPackageId = $"{orderNumber}-pkg",
            GrossAmount = 120m,
            NetAmount = 120m,
            CargoProviderExternalId = "YKMP",
            Status = ShipmentPackageStatus.Delivered,
            RawStatus = "Delivered",
            StatusOccurredAt = Now.AddDays(-1),
            CreatedAt = Now,
            UpdatedAt = Now,
            Version = 1
        };
        var invoice = new Invoice
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.TenantId,
            OrderId = order.Id,
            PackageId = package.Id,
            OrderFiscalGuarded = true,
            ProviderConnectionId = world.ProviderId,
            LegalEntityProfileId = world.ProfileId,
            InvoicePolicyId = world.PolicyId,
            InvoiceType = "EARSIVFATURA",
            SequencePurpose = "SALE",
            Status = status,
            Currency = "TRY",
            TaxExclusiveTotal = 100m,
            TaxTotal = 20m,
            PayableTotal = 120m,
            Note = InvoiceAmounts.TurkishInvoiceNote(120m),
            IdempotencyKey = $"run:{Guid.NewGuid():N}",
            CreatedAt = Now,
            UpdatedAt = Now,
            Version = 1
        };
        if (reference is not null) invoice.ExternalReference = $"{reference}-{invoice.Id:N}";
        var job = SubmitJob(world, invoice.Id, Now);
        await using var db = fixture.CreateContext();
        db.AddRange(order, package, invoice, job);
        await db.SaveChangesAsync();
        return new(invoice.Id, job.Id, orderNumber);
    }

    private static IntegrationJob SubmitJob(World world, Guid invoiceId, DateTimeOffset at) => new IntegrationJob
    {
        Id = Guid.CreateVersion7(),
        TenantId = world.TenantId,
        ConnectionId = world.ProviderId,
        JobType = InvoicingJobTypes.InvoiceSubmit,
        PayloadJson = $"{{\"invoiceId\":\"{invoiceId}\"}}",
        PayloadVersion = 1,
        PayloadHash = "h",
        JobDedupKey = $"run:{Guid.NewGuid():N}",
        EffectIdempotencyKey = $"run:{Guid.NewGuid():N}",
        Status = JobStatus.Pending,
        AvailableAt = at,
        CorrelationId = "invoice-run",
        CreatedAt = at,
        Version = 1
    }.Stamped();

    private async Task DeleteAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.Set<BackgroundRun>().Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ManualOrderInvoiceDocuments.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }
}
