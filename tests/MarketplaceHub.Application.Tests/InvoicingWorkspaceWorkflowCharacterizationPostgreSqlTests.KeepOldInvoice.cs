using System.Globalization;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 23 Dec 2026 ("Eski Faturayı Kullan"): the old invoice turned up at E-Faturam and stopped the new draft. After he read the
// difference and confirmed, the old one is the order's invoice again and the draft, never sent, is closed (InvoiceOldInvoiceAdoption).
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // What the owner reads in the portal: the panel does not know the number (the answer that carried it was lost).
    private string PortalNumber => NumberOf("ABC{0}000000001", fixture.Now.AddMinutes(-10));

    // {0}: the year of the day the old invoice was sent (the tests run on the real date).
    private static string NumberOf(string pattern, DateTimeOffset sentAt) => pattern.Replace("{0}", sentAt.ToOffset(TurkeyClock.Offset).Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    private const string FromPortal = "from-portal";

    // A redrafted order whose old invoice was found right before the new draft's send.
    private async Task<(Guid Old, Guid New)> StoppedForOldInvoiceAsync(World world, string changed = "receiver")
    {
        var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", changed);
        var newId = await RedraftedAsync(world, oldId);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.TenantId == world.Tenant.Id && x.Status == JobStatus.Pending).ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, JobStatus.Blocked));
        Assert.Equal(InvoiceReplacedDraftRead.FoundCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, OldInvoiceIs(ProviderSays("ACCEPTED")))).ErrorCode);
        return (oldId, newId);
    }

    private async Task<ServiceResult<OldInvoiceComparisonView>> ComparedAsync(World world)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world).CompareOldInvoiceAsync(world.Tenant.Id, world.Order.Id, CancellationToken.None);
    }

    private async Task<ServiceResult<OldInvoiceUsedView>> UseOldAsync(World world, Guid oldId, Guid newId, SubmissionPorts provider, string? number = FromPortal)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world, provider).UseOldInvoiceAsync(world.Tenant.Id, ActorId, world.Order.Id, oldId, newId, number == FromPortal ? PortalNumber : number, "use-old", CancellationToken.None);
    }

    private async Task<InvoiceWorkspaceItemView> OrderRowAsync(World world)
    {
        await using var db = fixture.CreateContext();
        return Assert.Single((await Service(db, world).WorkspacePageAsync(world.Tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: "ALL"), CancellationToken.None)).Items);
    }

    private Task<List<string>> UsedAuditsAsync(World world) =>
        ReadAsync(read => read.AuditLogs.Where(x => x.TenantId == world.Tenant.Id && x.Action == InvoiceOldInvoiceAdoption.AuditAction && x.ActorUserId == ActorId).Select(x => x.Reason!).ToListAsync());

    [PostgreSqlTheory]
    [InlineData("receiver", "Adres")]
    [InlineData("amount", "Fatura Tutarı")]
    [InlineData("nothing", null)]
    public async Task OldInvoice_BecomesTheOrdersInvoice_AndTheDraftIsNeverSent(string changed, string? difference)
    {
        var world = NewWorld($"keep-old-{changed}");
        await WithWorldAsync(world, async () =>
        {
            Guid oldId, newId;
            if (changed == "nothing")
            {
                // The buyer was corrected back: the two records say the same.
                (oldId, newId) = await StoppedForOldInvoiceAsync(world);
                await using var db = fixture.CreateContext();
                var frozen = await db.InvoicePartySnapshots.AsNoTracking().SingleAsync(x => x.InvoiceId == oldId && x.Role == "RECEIVER");
                await db.InvoicePartySnapshots.Where(x => x.InvoiceId == newId && x.Role == "RECEIVER").ExecuteUpdateAsync(x => x.SetProperty(s => s.ProtectedContent, frozen.ProtectedContent));
            }
            else (oldId, newId) = await StoppedForOldInvoiceAsync(world, changed);
            Assert.True((await OrderRowAsync(world)).CanUseOldInvoice);
            var saleKey = (await StoredInvoiceAsync(newId)).IdempotencyKey;

            var compared = (await ComparedAsync(world)).Value!;
            Assert.Equal((oldId, newId, true), (compared.OldInvoiceId, compared.NewInvoiceId, compared.IssueDateCertain));
            Assert.Equal((null, null), (compared.OldInvoiceNumber, compared.DeliveryHold));
            if (difference is null) Assert.Empty(compared.Differences);
            else Assert.Contains(compared.Differences, item => item.Label == difference);
            if (changed == "receiver") Assert.Contains("Bursa", Assert.Single(compared.Differences).New, StringComparison.Ordinal);

            var provider = OldInvoiceIs(ProviderSays("ACCEPTED"));
            var used = await UseOldAsync(world, oldId, newId, provider);
            Assert.True(used.Succeeded, used.Error?.Message);
            Assert.Equal([InvoiceProviderIdentityPolicy.UuidFor(oldId).ToString("D")], provider.Read);
            Assert.Empty(provider.Sent);

            var (old, draft) = (await StoredInvoiceAsync(oldId), await StoredInvoiceAsync(newId));
            Assert.Equal((InvoiceStatus.Submitted, null, "SALE", true, saleKey), (old.Status, old.LastErrorCode, old.SequencePurpose, old.OrderFiscalGuarded, old.IdempotencyKey));
            Assert.Equal(InvoiceProviderIdentityPolicy.UuidFor(oldId).ToString("D"), old.ExternalReference);
            Assert.NotNull(old.EttnUuid);
            Assert.Equal(PortalNumber, old.InvoiceNumber);
            // The draft's stopped send is settled with it: no open problem, no bell a day later.
            await using (var db = fixture.CreateContext())
                Assert.DoesNotContain(await OpenJobFailures.Query(db, world.Tenant.Id).ToListAsync(), job => job.PayloadJson.Contains(newId.ToString(), StringComparison.Ordinal));
            Assert.NotNull(old.IssuedAt);
            Assert.Equal((InvoiceStatus.CancelledLocal, InvoiceOldInvoiceAdoption.ClosedDraftCode, "REPLACED", false), (draft.Status, draft.LastErrorCode, draft.SequencePurpose, draft.OrderFiscalGuarded));

            // The closed draft is dead on every path: its old job, a new submission, the row's retry and the bulk list.
            var again = OldInvoiceIs(NotAtProvider);
            Assert.False((await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, again)).Succeeded);
            Assert.Empty(again.Sent);
            await using (var db = fixture.CreateContext())
                Assert.False((await Service(db, world, again).EnqueueSubmitAsync(world.Tenant.Id, newId, draft.Version, "again", "again", CancellationToken.None)).Succeeded);
            var row = await OrderRowAsync(world);
            Assert.Equal(((Guid?)oldId, false, null), (row.InvoiceId, row.CanUseOldInvoice, row.ReviewReason));

            // Both notices are closed; the audit names the fields and who decided, never what they hold.
            Assert.False(await ReadAsync(read => read.PanelNotifications.AnyAsync(x => x.TenantId == world.Tenant.Id && (x.Severity == PanelNotificationSeverities.Warning || x.Severity == PanelNotificationSeverities.Error))));
            var audit = Assert.Single(await UsedAuditsAsync(world));
            Assert.Contains(difference ?? "farklar: yok", audit, StringComparison.Ordinal);
            Assert.DoesNotContain("Bursa", audit, StringComparison.Ordinal);

            // Pressed again (or in another tab): the same answer, nothing written, no provider read.
            var silent = new SubmissionPorts();
            Assert.True((await UseOldAsync(world, oldId, newId, silent)).Succeeded);
            Assert.Equal(old.Version, (await StoredInvoiceAsync(oldId)).Version);
            Assert.Single(await UsedAuditsAsync(world));

            // From here it is any issued invoice: the status read accepts it and its document, then the link, follow.
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceReconcile));
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceReconcile, oldId, OldInvoiceIs(ProviderSays("ACCEPTED")))).Succeeded);
            Assert.Equal(InvoiceStatus.Accepted, (await StoredInvoiceAsync(oldId)).Status);
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceDocumentFetch));
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            await ScanAsync(world, fixture.Now.AddDays(1));
            Assert.Empty(await WatchJobsAsync(world, newId));
        });
    }

    // Read again at the moment he decides: unless E-Faturam calls it valid now, nothing changes and he is told why.
    [PostgreSqlTheory]
    [InlineData("not-found", "OLD_INVOICE_NOT_VALID_AT_PROVIDER", "bulamadı")]
    [InlineData("unreadable", "OLD_INVOICE_UNREAD", "okunamadı")]
    [InlineData("CANCELLED", "OLD_INVOICE_NOT_VALID_AT_PROVIDER", "iptal edilmiş")]
    [InlineData("REJECTED", "OLD_INVOICE_NOT_VALID_AT_PROVIDER", "hatalı")]
    [InlineData("PENDING", "OLD_INVOICE_NOT_VALID_AT_PROVIDER", "henüz işliyor")]
    [InlineData("MANUAL_REVIEW", "OLD_INVOICE_NOT_VALID_AT_PROVIDER", "tanımadığı")]
    public async Task OldInvoice_NotReadAsValidNow_ChangesNothing(string answer, string code, string says)
    {
        var world = NewWorld($"keep-old-{answer.ToLowerInvariant()}");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            var before = (await StoredInvoiceAsync(oldId), await StoredInvoiceAsync(newId));
            var used = await UseOldAsync(world, oldId, newId, OldInvoiceIs(answer switch { "not-found" => NotAtProvider, "unreadable" => ProviderFails("EFATURAM_SERVER_ERROR"), _ => ProviderSays(answer) }));
            Assert.Equal((code, 409), (used.Error?.Code, used.Error?.Status));
            Assert.Contains(says, used.Error!.Message, StringComparison.Ordinal);
            var after = (await StoredInvoiceAsync(oldId), await StoredInvoiceAsync(newId));
            Assert.Equal((before.Item1.Version, before.Item1.Status, before.Item1.SequencePurpose), (after.Item1.Version, after.Item1.Status, after.Item1.SequencePurpose));
            Assert.Equal((before.Item2.Version, before.Item2.Status, before.Item2.SequencePurpose), (after.Item2.Version, after.Item2.Status, after.Item2.SequencePurpose));
            Assert.Empty(await UsedAuditsAsync(world));
        });
    }

    // Two tabs at the same moment: one change, one status read job, and no error that hides what happened.
    [PostgreSqlFact]
    public async Task OldInvoice_DecidedInTwoTabsAtOnce_IsUsedOnce()
    {
        var world = NewWorld("keep-old-twice");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => UseOldAsync(world, oldId, newId, OldInvoiceIs(ProviderSays("ACCEPTED"))))));
            Assert.Contains(answers, answer => answer.Succeeded);
            Assert.All(answers.Where(answer => !answer.Succeeded), answer => Assert.Equal("OLD_INVOICE_CHANGED", answer.Error?.Code));
            Assert.Single(await UsedAuditsAsync(world));
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceReconcile));
            Assert.Equal(1, await ReadAsync(read => read.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id && x.SequencePurpose == "SALE")));
        });
    }

    // The statement cleared an earlier day's stamp. One send day gives it back; sends of two days leave the date open, so the invoice is
    // the order's but waits for the owner and nothing goes to the marketplace; so it does beside an invoice he added by hand.
    [PostgreSqlTheory]
    [InlineData("one-day", InvoiceStatus.Submitted, null)]
    [InlineData("two-days", InvoiceStatus.ManualReview, InvoiceIssueDatePolicy.IssueDateUnverifiedCode)]
    [InlineData("by-hand", InvoiceStatus.ManualReview, InvoiceDeliveryRecoveryRules.ManualDocumentPresentCode)]
    public async Task OldInvoice_GoesToTheMarketplaceOnlyWithACertainDateAndNoManualInvoice(string story, InvoiceStatus status, string? code)
    {
        var world = NewWorld($"keep-old-{story}");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            // PostgreSQL keeps microseconds.
            var sentAt = new DateTimeOffset(fixture.Now.UtcDateTime.Date.AddDays(-3).AddHours(9), TimeSpan.Zero);
            await using (var db = fixture.CreateContext())
            {
                await db.Invoices.Where(x => x.Id == oldId).ExecuteUpdateAsync(x => x.SetProperty(i => i.IssuedAt, (DateTimeOffset?)null));
                await db.InvoiceSubmissionAttempts.Where(x => x.InvoiceId == oldId).ExecuteUpdateAsync(x => x.SetProperty(a => a.StartedAt, sentAt));
                if (story == "two-days")
                    db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, InvoiceId = oldId, AttemptNumber = 2, RequestHash = "h", Outcome = "UNKNOWN", StartedAt = sentAt.AddDays(1) });
                if (story == "by-hand")
                    await db.ShipmentPackages.Where(x => x.Id == world.Package.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.ManualInvoiceStatus, "UPLOADED"));
                await db.SaveChangesAsync();
            }
            // Said in the window, before he decides.
            Assert.Equal((story != "two-days", story switch { "two-days" => OldInvoiceDeliveryHolds.IssueDateUnverified, "by-hand" => OldInvoiceDeliveryHolds.ManualDocument, _ => null }),
                ((await ComparedAsync(world)).Value!.IssueDateCertain, (await ComparedAsync(world)).Value!.DeliveryHold));
            var used = await UseOldAsync(world, oldId, newId, OldInvoiceIs(ProviderSays("ACCEPTED")), NumberOf("ABC{0}000000001", sentAt));
            Assert.True(used.Succeeded, used.Error?.Message);
            var old = await StoredInvoiceAsync(oldId);
            Assert.Equal((status, code, "SALE"), (old.Status, old.LastErrorCode, old.SequencePurpose));
            Assert.Equal(story == "two-days" ? null : sentAt, old.IssuedAt);
            Assert.Equal(code is null ? 1 : 0, (await TenantJobsAsync(world, InvoicingJobTypes.InvoiceReconcile)).Count);
            Assert.Equal(code is not null, await OpenReviewNoticeAsync(world, oldId));
            if (code is null) return;
            Assert.Contains("kendiliğinden gönderilmez", used.Value!.Message, StringComparison.Ordinal);
            // Its PDF is fetched for him all the same; it stays in review and nothing goes to the marketplace.
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceDocumentFetch));
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceDocumentFetch, oldId, new SubmissionPorts { Delivers = true })).Succeeded);
            Assert.Equal((status, code), await StateAsync(oldId));
            Assert.Equal(1, await ReadAsync(read => read.InvoiceDocuments.CountAsync(x => x.InvoiceId == oldId)));
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
        });
    }

    // A connection where E-Faturam keeps its own ids: the invoice is read by the reference it was found under, not by the panel's UUID. An
    // order cancelled afterwards asks for the adjustment of this invoice, the order's one sale invoice now.
    [PostgreSqlFact]
    public async Task OldInvoice_FoundUnderTheProvidersOwnId_IsReadByIt_AndIsTheOneALaterCancellationAdjusts()
    {
        var world = NewWorld("keep-old-own-id");
        await WithWorldAsync(world, async () =>
        {
            const string own = "own-reference-7";
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "receiver");
            await using (var db = fixture.CreateContext())
                await db.InvoiceSubmissionAttempts.Where(x => x.InvoiceId == oldId).ExecuteUpdateAsync(x => x.SetProperty(a => a.ExternalReference, own));
            var newId = await RedraftedAsync(world, oldId);
            SubmissionPorts OwnIdIs(AdapterResult<InvoiceRemoteStatus> answer) => new() { Status = reference => reference == own ? answer : NotAtProvider };
            Assert.Equal(InvoiceReplacedDraftRead.FoundCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, OwnIdIs(ProviderSays("ACCEPTED")))).ErrorCode);
            await ProviderTurnsOutToKeepItsOwnIdsAsync(world);

            var provider = OwnIdIs(ProviderSays("ACCEPTED"));
            var used = await UseOldAsync(world, oldId, newId, provider);
            Assert.True(used.Succeeded, used.Error?.Message);
            Assert.Equal([own], provider.Read);
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceReconcile, oldId, OwnIdIs(ProviderSays("ACCEPTED")))).Succeeded);
            Assert.Equal((InvoiceStatus.Accepted, own), ((await StoredInvoiceAsync(oldId)).Status, (await StoredInvoiceAsync(oldId)).ExternalReference));

            await using (var db = fixture.CreateContext())
                await db.Orders.Where(x => x.Id == world.Order.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.DerivedStatus, "CANCELLED"));
            await ScanAsync(world, fixture.Now.AddDays(1));
            Assert.Equal((InvoiceStatus.AdjustmentRequired, InvoiceAdjustmentTracking.AdjustmentRequiredCode), await StateAsync(oldId));
            Assert.Equal((InvoiceStatus.CancelledLocal, InvoiceOldInvoiceAdoption.ClosedDraftCode), await StateAsync(newId));
        });
    }

    // Two old invoices of the order are valid at E-Faturam: the panel does not pick one.
    [PostgreSqlFact]
    public async Task OldInvoice_TwoFoundForOneOrder_AreNotChosenBetween()
    {
        var world = NewWorld("keep-old-two");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            await using (var db = fixture.CreateContext())
            {
                var second = NewInvoice(world, InvoiceStatus.ManualReview, issued: false);
                (second.SequencePurpose, second.OrderFiscalGuarded, second.IdempotencyKey) = ("REPLACED", false, $"replaced:{second.Id:N}");
                (second.LastErrorCode, second.ExternalReference) = (InvoiceReplacedDraftRead.FoundCode, "second-old");
                db.Invoices.Add(second);
                await db.SaveChangesAsync();
            }
            Assert.Equal("OLD_INVOICE_AMBIGUOUS", (await ComparedAsync(world)).Error?.Code);
            Assert.Equal("OLD_INVOICE_AMBIGUOUS", (await UseOldAsync(world, oldId, newId, new SubmissionPorts())).Error?.Code);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode), await StateAsync(newId));
        });
    }

    // The number is asked where the panel has none, checked, and never guessed: E-Faturam's own number stands before the typed one.
    [PostgreSqlTheory]
    [InlineData(null, null, "OLD_INVOICE_NUMBER_REQUIRED")]
    [InlineData("  ", "ABC{0}000000001", "OLD_INVOICE_NUMBER_REQUIRED")]
    [InlineData("ABC-1", null, "OLD_INVOICE_NUMBER_INVALID")]
    [InlineData("ABC2019000000001", null, "OLD_INVOICE_NUMBER_YEAR")]
    [InlineData("ABC{0}000000001", "ABC{0}000000002", "OLD_INVOICE_NUMBER_DIFFERS")]
    [InlineData(" abc{0}000000001 ", "ABC{0}000000001", null)]
    [InlineData("ABC{0}000000001", "not-a-number", null)]
    public async Task OldInvoice_NumberIsAskedAndChecked(string? typed, string? read, string? code)
    {
        (typed, read) = (typed is null ? null : NumberOf(typed, fixture.Now.AddMinutes(-10)), read is null ? null : NumberOf(read, fixture.Now.AddMinutes(-10)));
        var world = NewWorld("keep-old-number");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            var before = (await StoredInvoiceAsync(oldId)).Version;
            var provider = OldInvoiceIs(AdapterResult<InvoiceRemoteStatus>.Success(new("remote", "205", "ACCEPTED", read, null, true)));
            var used = await UseOldAsync(world, oldId, newId, provider, typed);
            Assert.Equal(code, used.Error?.Code);
            Assert.Equal(code is null or "OLD_INVOICE_NUMBER_DIFFERS" ? 1 : 0, provider.Read.Count);
            var old = await StoredInvoiceAsync(oldId);
            Assert.Equal(code is null ? PortalNumber : null, old.InvoiceNumber);
            if (code is null) return;
            Assert.Equal((before, "REPLACED"), (old.Version, old.SequencePurpose));
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode), await StateAsync(newId));
        });
    }

    // A number another invoice of the panel holds: the whole change is taken back.
    [PostgreSqlFact]
    public async Task OldInvoice_NumberOfAnotherInvoice_ChangesNothing()
    {
        var world = NewWorld("keep-old-taken");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            await using (var db = fixture.CreateContext())
            {
                var other = NewInvoice(world, InvoiceStatus.Rejected, issued: false);
                (other.SequencePurpose, other.OrderFiscalGuarded, other.IdempotencyKey, other.InvoiceNumber) = ("REPLACED", false, $"replaced:{other.Id:N}", PortalNumber);
                db.Invoices.Add(other);
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var used = await Service(db, world, OldInvoiceIs(ProviderSays("ACCEPTED"))).UseOldInvoiceAsync(world.Tenant.Id, ActorId, world.Order.Id, oldId, newId, PortalNumber, "use-old", CancellationToken.None);
                Assert.Equal(("OLD_INVOICE_NUMBER_TAKEN", 409), (used.Error?.Code, used.Error?.Status));
                // The request saves its own record afterwards: nothing of the refused change goes with it.
                await db.SaveChangesAsync();
            }
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode), await StateAsync(oldId));
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode, "SALE"), ((await StoredInvoiceAsync(newId)).Status, (await StoredInvoiceAsync(newId)).LastErrorCode, (await StoredInvoiceAsync(newId)).SequencePurpose));
            Assert.Empty(await UsedAuditsAsync(world));
        });
    }

    // Hepsiburada and n11 take no link without the number: without it nothing starts and he is told why; with it the link goes out complete.
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Hepsiburada)]
    [InlineData(PlatformCodes.N11)]
    public async Task OldInvoice_GoesToAMarketplaceThatNeedsTheNumber_WithIt(string platformCode)
    {
        var world = NewWorld($"keep-old-{platformCode.ToLowerInvariant()}", platformCode);
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            var refused = await UseOldAsync(world, oldId, newId, new SubmissionPorts(), number: null);
            Assert.Contains("E-Faturam portalındaki fatura numarasını yazın", refused.Error?.Message, StringComparison.Ordinal);
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceReconcile));
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));

            Assert.True((await UseOldAsync(world, oldId, newId, OldInvoiceIs(ProviderSays("ACCEPTED")))).Succeeded);
            var ports = new SubmissionPorts { Status = _ => ProviderSays("ACCEPTED"), Delivers = true };
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceReconcile, oldId, ports)).Succeeded);
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceDocumentFetch, oldId, ports)).Succeeded);
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            var delivery = await RunAsync(world, InvoicingJobTypes.MarketplaceDelivery, oldId, ports, world.Marketplace.Id);
            Assert.True(ports.Delivered.Count == 1, $"{delivery.ErrorCode}: {delivery.ErrorSummary}");
            var sent = ports.Delivered[0];
            if (platformCode == PlatformCodes.Hepsiburada)
            {
                Assert.True(HepsiburadaInvoiceDeliveryPolicy.TryCreate(sent, out var request, out var error), error);
                Assert.Equal(PortalNumber, request!.InvoiceNumber);
            }
            else
            {
                var link = N11HttpClient.InvoiceLinkRequest(sent.PayloadJson);
                Assert.Equal((null, PortalNumber), (link.Error, link.InvoiceNumber));
            }
        });
    }

    // The new draft was sent once too and nobody knows its result: no button, and the answer says what to settle first.
    [PostgreSqlFact]
    public async Task OldInvoice_WhereTheNewOneMayHaveBeenSentToo_IsNotOffered()
    {
        var world = NewWorld("keep-old-both-sent");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            await using (var db = fixture.CreateContext())
            {
                db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, InvoiceId = newId, AttemptNumber = 1, RequestHash = "h", Outcome = "UNKNOWN", StartedAt = fixture.Now });
                await db.SaveChangesAsync();
            }
            var row = await OrderRowAsync(world);
            Assert.False(row.CanUseOldInvoice);
            Assert.Contains("yeni fatura da gönderilmiş olabilir", row.ReviewReasonHelp, StringComparison.Ordinal);
            Assert.DoesNotContain("Eski Faturayı Kullan", row.ReviewReasonHelp, StringComparison.Ordinal);
            // Tekrar Dene on it: the job's own summary does not name the button either.
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(x => x.Id == newId).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, InvoiceStatus.Submitting));
            var stopped = await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, OldInvoiceIs(ProviderSays("ACCEPTED")));
            Assert.Equal((InvoiceReplacedDraftRead.FoundCode, InvoiceReplacedDraftRead.FoundBesideASentOneMessage), (stopped.ErrorCode, stopped.ErrorSummary));
            var used = await UseOldAsync(world, oldId, newId, new SubmissionPorts());
            Assert.Equal(("OLD_INVOICE_NEW_ALSO_SENT", "Yeni fatura da gönderilmiş olabilir; önce onu portalda netleştirin."), (used.Error?.Code, used.Error?.Message));
        });
    }

    // A micro export's label waits for its invoice, which is the old one: held until that is delivered, free afterwards. The newer draft closed
    // for it reads as cancelled, and a cancelled invoice holds no label: judged by it, the label would go out before the invoice.
    [PostgreSqlFact]
    public async Task OldInvoice_HoldsTheLabelUntilItIsDelivered_ThoughTheClosedDraftIsNewer()
    {
        var world = NewWorld("keep-old-label");
        world.Order.CustomerSnapshotJson = IndividualCustomer.Replace("\"micro\":false", "\"micro\":true", StringComparison.Ordinal);
        OrderCustomerSearchNames.Apply(world.Order);
        var (old, draft) = (NewInvoice(world, InvoiceStatus.Submitted), NewInvoice(world, InvoiceStatus.CancelledLocal, issued: false));
        old.CreatedAt = fixture.Now.AddDays(-2);
        draft.CreatedAt = fixture.Now.AddDays(-1);
        (draft.SequencePurpose, draft.OrderFiscalGuarded, draft.IdempotencyKey, draft.LastErrorCode) = ("REPLACED", false, $"replaced:{draft.Id:N}", InvoiceOldInvoiceAdoption.ClosedDraftCode);
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var sales = new MarketplaceSalesService(db, new CursorCodec(world.Protection, fixture.TimeProvider), new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), null!, null!, null!, null!, fixture.TimeProvider);
            Assert.Equal(LabelInvoiceGatePolicy.Code, (await sales.MarkLabelPrintedAsync(world.Tenant.Id, world.Order.Id, CancellationToken.None)).Error?.Code);

            await db.Invoices.Where(x => x.Id == old.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, InvoiceStatus.Completed));
            db.MarketplaceDeliveryStates.Add(DeliveryState(world, world.Package, old.Id, "CONFIRMED", 5));
            await db.SaveChangesAsync();
            var printed = await sales.MarkLabelPrintedAsync(world.Tenant.Id, world.Order.Id, CancellationToken.None);
            Assert.True(printed.Succeeded, printed.Error?.Message);
        }, db => db.Invoices.AddRange(old, draft));
    }

    // Siparişler and İadeler show the order's own invoice, though the closed draft is the newer record.
    [PostgreSqlFact]
    public async Task OldInvoice_IsTheOneOrdersAndReturnsShow_NotTheClosedDraft()
    {
        var world = NewWorld("keep-old-orders");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            Assert.True((await UseOldAsync(world, oldId, newId, OldInvoiceIs(ProviderSays("ACCEPTED")))).Succeeded);
            await using var db = fixture.CreateContext();
            var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ConnectionId = world.Marketplace.Id, OrderId = world.Order.Id, ExternalClaimId = "keep-old-claim", Status = ReturnClaimStatus.Requested, RawStatus = "Created", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ClaimId = claim.Id, OrderLineId = world.Lines[0].Id, ExternalLineId = "keep-old-line", Quantity = 1m, RawStatus = "Created" });
            await db.SaveChangesAsync();
            var sales = new MarketplaceSalesService(db, new CursorCodec(world.Protection, fixture.TimeProvider), new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), null!, null!, null!, null!, fixture.TimeProvider);

            Assert.Equal("FATURA_ISLENIYOR", Assert.Single((await sales.OrdersAsync(world.Tenant.Id, 50, 1, null, new OrderListQuery(), CancellationToken.None)).Items).InvoiceStatus);
            Assert.Empty((await sales.OrdersAsync(world.Tenant.Id, 50, 1, null, new OrderListQuery(Invoice: "FATURA_IPTAL"), CancellationToken.None)).Items);
            Assert.Single((await sales.OrdersAsync(world.Tenant.Id, 50, 1, null, new OrderListQuery(Invoice: "FATURA_ISLENIYOR"), CancellationToken.None)).Items);
            Assert.Equal("FATURA_ISLENIYOR", (await sales.OrderAsync(world.Tenant.Id, world.Order.Id, CancellationToken.None)).Value!.InvoiceStatus);
            Assert.Equal("FATURA_ISLENIYOR", Assert.Single((await sales.ReturnsAsync(world.Tenant.Id, 50, null, new ReturnListQuery(), false, CancellationToken.None)).Items).InvoiceStatus);
            Assert.Single((await sales.ReturnsAsync(world.Tenant.Id, 50, null, new ReturnListQuery(InvoiceStatus: "FATURA_ISLENIYOR"), false, CancellationToken.None)).Items);

            // A cancelled invoice that left the slot and has no successor yet is still what the row shows, and the filter finds it.
            await db.Invoices.Where(x => x.Id == oldId).ExecuteUpdateAsync(x => x.SetProperty(i => i.SequencePurpose, "REPLACED").SetProperty(i => i.OrderFiscalGuarded, false).SetProperty(i => i.Status, InvoiceStatus.Cancelled));
            Assert.Single((await sales.OrdersAsync(world.Tenant.Id, 50, 1, null, new OrderListQuery(Invoice: "FATURA_IPTAL"), CancellationToken.None)).Items);
        });
    }

    // The old invoice waits for review with its number, next to the draft that replaced it: the row shows the draft, so neither
    // "İnceleme Gerekli" nor "Reddedildi" lists the order for the old one. Without an invoice of its own it is listed.
    [PostgreSqlFact]
    public async Task OldInvoice_InReviewWithItsNumber_DoesNotPutTheOrderInAFilterItsRowDoesNotShow()
    {
        var world = NewWorld("keep-old-review-filter");
        await WithWorldAsync(world, async () =>
        {
            var (oldId, newId) = await StoppedForOldInvoiceAsync(world);
            await using var db = fixture.CreateContext();
            await db.Invoices.Where(x => x.Id == oldId).ExecuteUpdateAsync(x => x.SetProperty(i => i.InvoiceNumber, PortalNumber).SetProperty(i => i.Status, InvoiceStatus.ManualReview));
            await db.Invoices.Where(x => x.Id == newId).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, InvoiceStatus.Submitted));
            var sales = new MarketplaceSalesService(db, new CursorCodec(world.Protection, fixture.TimeProvider), new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), null!, null!, null!, null!, fixture.TimeProvider);
            async Task<int> ListedAsync(string filter) =>
                (await sales.OrdersAsync(world.Tenant.Id, 50, 1, null, new OrderListQuery(Invoice: filter), CancellationToken.None)).Items.Count;

            Assert.Equal((0, 0), (await ListedAsync("FATURA_INCELEME_GEREKLI"), await ListedAsync("FATURA_REDDEDILDI")));

            await db.Invoices.Where(x => x.Id == newId).ExecuteUpdateAsync(x => x.SetProperty(i => i.SequencePurpose, "REPLACED").SetProperty(i => i.OrderFiscalGuarded, false));
            Assert.Equal((1, 0), (await ListedAsync("FATURA_INCELEME_GEREKLI"), await ListedAsync("FATURA_REDDEDILDI")));
        });
    }

    // Offered only while the draft waits for the old invoice; another pair, or a receiver the panel cannot read, is refused.
    [PostgreSqlFact]
    public async Task OldInvoice_IsRefusedOutsideItsOneSituation()
    {
        var world = NewWorld("keep-old-refused");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "receiver");
            var newId = await RedraftedAsync(world, oldId);
            Assert.False((await OrderRowAsync(world)).CanUseOldInvoice);
            Assert.Equal("OLD_INVOICE_NOT_AVAILABLE", (await ComparedAsync(world)).Error?.Code);
            Assert.Equal("OLD_INVOICE_NOT_AVAILABLE", (await UseOldAsync(world, oldId, newId, new SubmissionPorts())).Error?.Code);

            Assert.Equal(InvoiceReplacedDraftRead.FoundCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, OldInvoiceIs(ProviderSays("ACCEPTED")))).ErrorCode);
            Assert.Equal("OLD_INVOICE_CHANGED", (await UseOldAsync(world, newId, oldId, new SubmissionPorts())).Error?.Code);

            // A running job of the draft: nothing is taken from under it.
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.TenantId == world.Tenant.Id && x.PayloadJson.Contains(newId.ToString())).ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, JobStatus.Leased));
            Assert.Equal("INVOICE_JOB_STILL_RUNNING", (await UseOldAsync(world, oldId, newId, OldInvoiceIs(ProviderSays("ACCEPTED")))).Error?.Code);

            await using (var db = fixture.CreateContext())
                await db.InvoicePartySnapshots.Where(x => x.InvoiceId == oldId && x.Role == "RECEIVER").ExecuteUpdateAsync(x => x.SetProperty(s => s.ProtectedContent, "unreadable"));
            Assert.Equal("OLD_INVOICE_RECEIVER_UNREADABLE", (await ComparedAsync(world)).Error?.Code);
            Assert.Equal("OLD_INVOICE_RECEIVER_UNREADABLE", (await UseOldAsync(world, oldId, newId, new SubmissionPorts())).Error?.Code);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode), await StateAsync(oldId));
        });
    }
}
