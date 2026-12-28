using System.Collections.Concurrent;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using State = MarketplaceHub.Application.InvoiceProblemNoticePolicy.State;

namespace MarketplaceHub.Infrastructure.Persistence;

// The API marks every request with it (Program.cs): a person waits for its answer on screen, until gone says the browser's
// connection closed (the tab is shut while the server finishes the invoice on its own budget, InlineExecutionBudget).
public static class InvoiceProblemNoticeScope
{
    public static IDisposable UserWatching(CancellationToken gone = default) => InvoiceProblemNotices.UserWatching(gone);
}

// The bell's invoice problem notices (InvoiceProblemNoticePolicy). AppDbContext.SaveChanges captures, before the save, every
// sale invoice row it changes with its state before (the stored values the context read) and after; once the save stood
// (committed: right away outside a transaction, after the caller's commit inside one, never after a rollback) the moves
// into a problem state are written as notices and the notices a stored state proves settled are closed.
// It writes the notification center's rows alone (ops.panel_notifications, through ServerNotices' numbered notice): never an
// invoice, delivery, job or retry row,
// and any failure here is swallowed so the invoice flow it reports on can never fail because of it. A swallowed failure is
// logged (ARC-002 / COD-001, audit 6 Dec 2026): a warning, at most one a minute for each step (LogFailure).
internal static class InvoiceProblemNotices
{
    private const string Savepoint = "invoice_problem_notice";
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private static readonly AsyncLocal<Scope?> Watching = new();

    // A person waits for the outcome on screen (an API request, the invoice dialog's inline run): an invoice refused there is
    // shown to them at once and is not announced again. Every other problem still is (the server owns the follow-up).
    // Once the person is gone nobody saw the refusal, so it is announced.
    internal static IDisposable UserWatching(CancellationToken gone = default) => Watching.Value = new Scope(Watching.Value, gone);

    private sealed class Scope(Scope? outer, CancellationToken gone) : IDisposable
    {
        internal bool StillThere => !gone.IsCancellationRequested;
        public void Dispose() => Watching.Value = outer;
    }

    // EnteredProblem: the invoice moved into a problem state (a new occurrence, even when no notice is raised because the
    // person watching sees it on screen). RowMarkPackageId: a package whose marketplace or hand-set invoice state changed
    // (InvoiceId is empty then). Both end the owner's review mark of that occurrence (InvoiceReviewPolicy).
    internal sealed record Change(Guid TenantId, Guid InvoiceId, Guid OrderId, State? Raise, InvoiceStatus Status, string? LastErrorCode, string? ExternalReference, IReadOnlyList<(State State, InvoiceProblemNoticePolicy.Closing Closing)> Close,
        bool EnteredProblem = false, Guid? RowMarkPackageId = null, Guid? RecheckOrderId = null);

    // The stored code proves the provider created nothing: the two rules the panel's resend gates read, but for the codes that say
    // an earlier send may have issued the order's invoice (InvoiceProblemNoticePolicy.UncertainResultCodes).
    internal static bool ProvenNotIssued(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        !InvoiceProblemNoticePolicy.UncertainResultCodes.Contains(lastErrorCode ?? string.Empty)
        && (InvoiceDeliveryPolicies.IsStoppedBeforeProvider(status, lastErrorCode, externalReference)
            || InvoiceDeliveryPolicies.CanRetryPreProviderFailure(status, lastErrorCode, externalReference));

    // An earlier send of the invoice may have issued it, though the record has no provider reference: its last code says so, or one of its
    // attempts does (InvoiceBillingRules.MayHaveIssued), whatever stopped the invoice since. The owner's own "Sağlayıcıda Fatura Yok" ends it.
    internal static bool MayStillExist(string? lastErrorCode, string? externalReference, bool attemptMayHaveIssued) =>
        string.IsNullOrWhiteSpace(externalReference) && lastErrorCode != InvoiceProblemNoticePolicy.OperatorConfirmedNoRemoteInvoiceCode
        && (attemptMayHaveIssued || InvoiceProblemNoticePolicy.UncertainResultCodes.Contains(lastErrorCode ?? string.Empty));

    // The panel's one problem state of an invoice (InvoiceProblemNoticePolicy.Classify) from its stored fields: the notices,
    // the Faturalar row's InvoiceProblem, the Sorunlu Faturalar card and the PROBLEM tab all read it. A refusal never reads as "none was
    // issued" while an earlier send may have issued the invoice (MayStillExist).
    internal static State? StateOf(InvoiceStatus status, string? lastErrorCode, string? externalReference, int attempts, DateTimeOffset? nextAt, bool attemptMayHaveIssued = false) =>
        InvoiceProblemNoticePolicy.Classify(status, lastErrorCode, externalReference, attempts, nextAt, ProvenNotIssued(status, lastErrorCode, externalReference)) is var state
            && state == State.CreationRefused && MayStillExist(lastErrorCode, externalReference, attemptMayHaveIssued) ? State.ResultUnknown : state;

    // Null when the save changes no sale invoice in a way a notice cares about.
    internal static List<Change>? Capture(ChangeTracker tracker)
    {
        List<Change>? changes = null;
        var watching = Watching.Value is { StillThere: true };
        foreach (var entry in tracker.Entries<Invoice>())
        {
            if (entry.State != EntityState.Modified) continue;
            var invoice = entry.Entity;
            if (invoice.SequencePurpose != "SALE" || invoice.OriginalInvoiceId is not null) continue;
            var original = entry.OriginalValues;
            var beforeStatus = original.GetValue<InvoiceStatus>(nameof(Invoice.Status));
            var beforeCode = original.GetValue<string?>(nameof(Invoice.LastErrorCode));
            var beforeReference = original.GetValue<string?>(nameof(Invoice.ExternalReference));
            var beforeAttempts = original.GetValue<int>(nameof(Invoice.DeliveryRetryAttempts));
            var beforeNextAt = original.GetValue<DateTimeOffset?>(nameof(Invoice.DeliveryRetryNextAt));
            var countersMoved = beforeAttempts != invoice.DeliveryRetryAttempts || beforeNextAt != invoice.DeliveryRetryNextAt;
            var before = StateOf(beforeStatus, beforeCode, beforeReference, beforeAttempts, beforeNextAt);
            // A save that only plans or records an automatic attempt (the counters move) is not that attempt's outcome: the
            // invoice is read with the counters it had, so the last attempt's planning never reads as "the attempts stopped".
            var after = StateOf(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference,
                countersMoved ? beforeAttempts : invoice.DeliveryRetryAttempts, countersMoved ? beforeNextAt : invoice.DeliveryRetryNextAt);
            var stored = beforeStatus != invoice.Status || beforeCode != invoice.LastErrorCode || beforeReference != invoice.ExternalReference
                || entry.Property(x => x.Version).IsModified || entry.Property(x => x.UpdatedAt).IsModified;
            State? raise = after is { } state && state != before ? state : null;
            // The attempts were used up before this save (the last one was planned in an earlier one): the save that stores
            // that attempt's failure is the move, though the state read from the counters alone was already the same.
            if (raise is null && after == State.RetriesStopped && invoice.Status != InvoiceStatus.ManualReview && stored && !countersMoved
                && (beforeStatus != invoice.Status || beforeCode != invoice.LastErrorCode || entry.Property(x => x.Version).IsModified))
                raise = State.RetriesStopped;
            var entered = raise is not null;
            if (raise == State.CreationRefused && watching) raise = null;
            var becameIssued = !string.IsNullOrWhiteSpace(invoice.ExternalReference) && string.IsNullOrWhiteSpace(beforeReference);
            List<(State, InvoiceProblemNoticePolicy.Closing)> close = [];
            if (beforeStatus != invoice.Status || becameIssued)
            {
                foreach (var candidate in Enum.GetValues<State>())
                {
                    if (candidate == after) continue;
                    if (InvoiceProblemNoticePolicy.Resolution(candidate, invoice.Status, invoice.LastErrorCode, becameIssued) is { } closing) close.Add((candidate, closing));
                }
                // Only the invoice scan takes an invoice from there back to its delivery (InvoiceAdjustmentTracking.LiftAdjustmentsAsync); the
                // new status alone does not say so (a Completed one may come from review).
                if (beforeStatus == InvoiceStatus.AdjustmentRequired && invoice.Status is InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.Completed)
                    close.Add((State.AdjustmentRequired, InvoiceProblemNoticePolicy.AdjustmentLifted));
            }
            if (raise is null && !entered && close.Count == 0) continue;
            (changes ??= []).Add(new Change(invoice.TenantId, invoice.Id, invoice.OrderId, raise, invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, close, entered));
        }
        // A package added or moved, or an order's status moved, can end "this order needs no invoice" (InvoiceNoInvoiceDuePolicy):
        // an invoice that was stopped for it becomes a problem again and is announced then (RecheckNoInvoiceDueAsync).
        foreach (var entry in tracker.Entries<ShipmentPackage>())
        {
            if (entry.State == EntityState.Added || entry.State == EntityState.Modified && entry.Property(x => x.Status).IsModified)
                (changes ??= []).Add(new Change(entry.Entity.TenantId, Guid.Empty, Guid.Empty, null, default, null, null, [], RecheckOrderId: entry.Entity.OrderId));
        }
        foreach (var entry in tracker.Entries<Order>())
        {
            if (entry.State == EntityState.Modified && entry.Property(x => x.DerivedStatus).IsModified)
                (changes ??= []).Add(new Change(entry.Entity.TenantId, Guid.Empty, Guid.Empty, null, default, null, null, [], RecheckOrderId: entry.Entity.Id));
        }
        foreach (var entry in tracker.Entries<ShipmentPackage>())
        {
            if (entry.State != EntityState.Modified) continue;
            if (!entry.Property(x => x.MarketplaceInvoiceStatus).IsModified && !entry.Property(x => x.ManualInvoiceStatus).IsModified) continue;
            var original = entry.OriginalValues;
            if (Equals(original.GetValue<MarketplaceInvoiceStatus>(nameof(ShipmentPackage.MarketplaceInvoiceStatus)), entry.Entity.MarketplaceInvoiceStatus)
                && original.GetValue<string?>(nameof(ShipmentPackage.ManualInvoiceStatus)) == entry.Entity.ManualInvoiceStatus) continue;
            (changes ??= []).Add(new Change(entry.Entity.TenantId, Guid.Empty, Guid.Empty, null, default, null, null, [], RowMarkPackageId: entry.Entity.Id));
        }
        return changes;
    }

    // The problem-state codes and the row states a package change ends (InvoiceReviewPolicy).
    private static readonly string[] ProblemReasons = Enum.GetValues<State>().Select(InvoiceProblemNoticePolicy.StateCode).ToArray();
    private static readonly string[] PackageReasons = [InvoiceReviewPolicy.ShopifyUnconfirmed, InvoiceReviewPolicy.FullyReturned];

    internal const string MarkExpiredAction = "INVOICE_REVIEW_MARK_EXPIRED";
    private const string ProblemExpiryCause = "Fatura yeniden bir sorun durumuna girdi; satır İncelenecekler'e döndü.";
    private const string PackageExpiryCause = "Paketin pazaryeri ya da elle girilen fatura durumu değişti; satır İncelenecekler'e döndü.";

    // A new occurrence ends the owner's mark of the last one: the row is listed in İncelenecekler again.
    private static async Task ExpireReviewMarksAsync(AppDbContext db, Change change)
    {
        if (change.EnteredProblem)
        {
            await ExpireAsync(db, change.TenantId, change.InvoiceId, null, ProblemReasons, ProblemExpiryCause, CancellationToken.None);
            // A problem mark another (earlier) invoice of the same order left on its packages no longer holds either (O-2):
            // the listing already ignores it, this removes it with its audit row.
            if (change.OrderId != Guid.Empty)
                await ExpireOtherInvoiceMarksAsync(db, change.TenantId, change.InvoiceId, change.OrderId);
        }
        if (change.RowMarkPackageId is { } packageId)
            await ExpireRowMarksAsync(db, change.TenantId, packageId, CancellationToken.None);
    }

    // The package's marketplace or hand-set invoice state changed outside the change tracker (a guarded ExecuteUpdate):
    // its "İncelenecek" / "İade Edildi, Fatura Kesilmez" mark ends as it does after a tracked save.
    internal static Task ExpireRowMarksAsync(AppDbContext db, Guid tenantId, Guid packageId, CancellationToken cancellationToken) =>
        ExpireAsync(db, tenantId, null, packageId, PackageReasons, PackageExpiryCause, cancellationToken);

    // The removed marks and their audit rows in one statement (the owner can read why a row came back): the mark's reason,
    // who had marked it and the cause. Tenant-scoped.
    private static Task ExpireAsync(AppDbContext db, Guid tenantId, Guid? invoiceId, Guid? packageId, string[] reasons, string cause, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH removed AS (
                DELETE FROM billing.invoice_review_marks
                WHERE "TenantId" = {tenantId}
                  AND (CAST({invoiceId} AS uuid) IS NULL OR "InvoiceId" = {invoiceId})
                  AND (CAST({packageId} AS uuid) IS NULL OR "PackageId" = {packageId})
                  AND split_part("ReasonKey", ':', 1) = ANY({reasons})
                RETURNING "TenantId", "PackageId", "ReasonKey", "MarkedByName", "MarkedAt")
            INSERT INTO ops.audit_logs ("TenantId", "ActorUserId", "Action", "TargetType", "TargetId", "Reason", "CorrelationId", "CreatedAt")
            SELECT removed."TenantId", NULL, {MarkExpiredAction}, 'ShipmentPackage', removed."PackageId"::text,
                left(removed."ReasonKey" || ' (işaretleyen: ' || coalesce(removed."MarkedByName", 'bilinmiyor')
                    || ', ' || to_char(removed."MarkedAt" AT TIME ZONE 'Europe/Istanbul', 'DD.MM.YYYY HH24:MI') || '); ' || {cause}, 512),
                'invoice-review-mark-expiry', now()
            FROM removed
            """, cancellationToken);

    private static Task ExpireOtherInvoiceMarksAsync(AppDbContext db, Guid tenantId, Guid invoiceId, Guid orderId) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH removed AS (
                DELETE FROM billing.invoice_review_marks m
                WHERE m."TenantId" = {tenantId}
                  AND m."InvoiceId" IS NOT NULL AND m."InvoiceId" <> {invoiceId}
                  AND split_part(m."ReasonKey", ':', 1) = ANY({ProblemReasons})
                  AND m."PackageId" IN (SELECT p."Id" FROM sales.shipment_packages p WHERE p."TenantId" = {tenantId} AND p."OrderId" = {orderId})
                RETURNING m."TenantId", m."PackageId", m."ReasonKey", m."MarkedByName", m."MarkedAt")
            INSERT INTO ops.audit_logs ("TenantId", "ActorUserId", "Action", "TargetType", "TargetId", "Reason", "CorrelationId", "CreatedAt")
            SELECT removed."TenantId", NULL, {MarkExpiredAction}, 'ShipmentPackage', removed."PackageId"::text,
                left(removed."ReasonKey" || ' (işaretleyen: ' || coalesce(removed."MarkedByName", 'bilinmiyor')
                    || ', ' || to_char(removed."MarkedAt" AT TIME ZONE 'Europe/Istanbul', 'DD.MM.YYYY HH24:MI') || '); ' || {ProblemExpiryCause}, 512),
                'invoice-review-mark-expiry', now()
            FROM removed
            """, CancellationToken.None);

    // The owner marked the situation handled (Faturalar › İncelenecekler, InvoiceReviewPolicy): its open notice closes as INFO
    // with the owner's statement, never as a solved problem. Never throws.
    internal static Task CloseAsMarkedAsync(AppDbContext db, Guid tenantId, Guid invoiceId, Guid orderId, State state) =>
        RecordAsync(db, [new Change(tenantId, invoiceId, orderId, null, default, null, null,
            [(state, new InvoiceProblemNoticePolicy.Closing(InvoiceReviewPolicy.MarkedNoticeTitle, InvoiceReviewPolicy.MarkedText, PanelNotificationSeverities.Info))])]);

    // Writes the notices of a save that stood. Never throws: a failure costs the notice, not the invoice flow.
    internal static async Task RecordAsync(AppDbContext db, IReadOnlyList<Change> changes)
    {
        foreach (var given in changes)
        {
            if (given.RecheckOrderId is not null) continue;
            using var part = db.ServeTenantIfNone(given.TenantId);
            var change = await WithEarlierSendsAsync(db, given);
            // Owner's rule of 1 Dec 2026: an invoice stopped because its order needs no invoice rings no bell while the order's
            // current data still says so (InvoiceNoInvoiceDuePolicy); the code alone never silences it.
            if (change.Raise == State.CreationRefused && InvoiceNoInvoiceDuePolicy.IsNoInvoiceDueCode(change.LastErrorCode)
                && await NeedsNoInvoiceAsync(db, change.TenantId, change.OrderId))
                change = change with { Raise = null };
            // The mark first and on its own: a notice that cannot be written never keeps a stale mark hiding the row.
            if (change.EnteredProblem || change.RowMarkPackageId is not null) await GuardedAsync(db, () => ExpireReviewMarksAsync(db, change));
            if (change.InvoiceId != Guid.Empty) await GuardedAsync(db, () => RecordOneAsync(db, change));
        }
        foreach (var tenant in changes.Where(change => change.RecheckOrderId is not null).GroupBy(change => change.TenantId))
        {
            using var part = db.ServeTenantIfNone(tenant.Key);
            await GuardedAsync(db, () => RecheckNoInvoiceDueAsync(db, tenant.Key, tenant.Select(change => change.RecheckOrderId!.Value).Distinct().ToArray()));
        }
    }

    // The save's state is read from the record alone; its attempts may say that an earlier send can have issued the invoice (StateOf): then
    // the refusal is announced as an unknown result, and an open notice of that result is not closed as "fatura kesilmedi".
    internal static async Task<Change> WithEarlierSendsAsync(AppDbContext db, Change change)
    {
        var refused = change.Raise == State.CreationRefused || change.Status == InvoiceStatus.Rejected && change.Close.Any(close => close.Item1 == State.ResultUnknown);
        if (!refused || !string.IsNullOrWhiteSpace(change.ExternalReference)) return change;
        // Attempts that cannot be read prove nothing: the result stays unknown, never "fatura kesilmedi".
        var uncertain = await ReadOrAsync(db, EarlierSendsStep, unread: true, () => db.InvoiceSubmissionAttempts.AsNoTracking()
            .Where(attempt => attempt.TenantId == change.TenantId && attempt.InvoiceId == change.InvoiceId).AnyAsync(InvoiceBillingRules.MayHaveIssued, CancellationToken.None));
        if (!MayStillExist(change.LastErrorCode, change.ExternalReference, uncertain)) return change;
        return change with { Raise = change.Raise is null ? null : State.ResultUnknown, Close = [.. change.Close.Where(close => close.Item1 != State.ResultUnknown)] };
    }

    private static Task<bool> NeedsNoInvoiceAsync(AppDbContext db, Guid tenantId, Guid orderId) => ReadOrAsync(db, NoInvoiceDueStep, unread: false, async () =>
    {
        var kinds = await InvoiceNoInvoiceDueReader.OrderKindsAsync(db, tenantId, [orderId], CancellationToken.None);
        return kinds.GetValueOrDefault(orderId) != NoInvoiceDueKind.None;
    });

    // A read a notice needs; unread: the answer when it cannot be made. The notice is written all the same.
    private static async Task<bool> ReadOrAsync(AppDbContext db, string step, bool unread, Func<Task<bool>> read)
    {
        try { return await read(); }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException)
        {
            LogFailure(db, step, exception);
            return unread;
        }
    }

    // A refusal's notice closed because its order needs no invoice (any more): the stored mark of the last classification the
    // bell acted on, so only a real move between "no invoice needed" and "needs an invoice" acts again.
    internal const string NoInvoiceDueClosedTitle = "Fatura Gerekmiyor";
    private const string NoInvoiceDueClosedText = "Siparişin bütün ürünleri iptal ya da iade edildiği için satış faturası kesilmesi gerekmez.";
    // The time of the stop is the invoice's save time (the application's clock); the notice's is the database's.
    private static readonly TimeSpan StopClockTolerance = TimeSpan.FromMinutes(2);

    // The orders whose packages or status just changed, with an invoice stopped as "no invoice needed" (InvoiceNoInvoiceDuePolicy
    // codes). The bell acts only on a real move of the order's classification since that stop (review 1 Dec 2026, O-3):
    // - it now needs an invoice and the stop was not announced yet (no notice since it, or the last one was closed as
    //   "Fatura Gerekmiyor"): a new occurrence (a notice; the row is back in İncelenecekler and its mark expires);
    // - it needs no invoice and the stop's notice is open: that notice closes as "Fatura Gerekmiyor";
    // - otherwise (the classification did not move): nothing, no mark and no notice is touched.
    // Most saves touch orders without such an invoice: one read finds the few that have one.
    private static async Task RecheckNoInvoiceDueAsync(AppDbContext db, Guid tenantId, Guid[] orderIds)
    {
        string[] codes = [InvoiceNoInvoiceDuePolicy.ReturnedCode, InvoiceNoInvoiceDuePolicy.CancelledCode];
        var stopped = (await db.Invoices.AsNoTracking()
                .Where(invoice => invoice.TenantId == tenantId && orderIds.Contains(invoice.OrderId) && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null)
                .OrderByDescending(invoice => invoice.CreatedAt)
                .Select(invoice => new
                {
                    invoice.Id,
                    invoice.OrderId,
                    invoice.Status,
                    invoice.LastErrorCode,
                    invoice.ExternalReference,
                    invoice.DeliveryRetryAttempts,
                    invoice.DeliveryRetryNextAt,
                    invoice.UpdatedAt,
                    MayHaveIssued = db.InvoiceSubmissionAttempts.Where(InvoiceBillingRules.MayHaveIssued).Any(attempt => attempt.TenantId == tenantId && attempt.InvoiceId == invoice.Id)
                })
                .ToListAsync(CancellationToken.None))
            .GroupBy(invoice => invoice.OrderId).Select(group => group.First())
            .Where(invoice => invoice.LastErrorCode is { } code && codes.Contains(code)
                && StateOf(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt, invoice.MayHaveIssued) == State.CreationRefused)
            .ToList();
        if (stopped.Count == 0) return;
        var kinds = await InvoiceNoInvoiceDueReader.OrderKindsAsync(db, tenantId, stopped.Select(invoice => invoice.OrderId).ToArray(), CancellationToken.None);
        var open = InvoiceProblemNoticePolicy.OpenSeverities.ToArray();
        var raised = new List<Change>();
        foreach (var invoice in stopped)
        {
            var since = invoice.UpdatedAt.ToUniversalTime() - StopClockTolerance;
            var target = invoice.Id.ToString("D");
            var stem = InvoiceProblemNoticePolicy.KeyStem(invoice.Id, State.CreationRefused);
            // The classification the bell last acted on since this stop: its own audit row, else whether the stop itself was
            // announced (a notice since it means the order needed its invoice then; none means it was silenced).
            var seen = await db.AuditLogs.AsNoTracking()
                .Where(row => row.TenantId == tenantId && row.Action == ClassificationAction && row.TargetType == "Invoice" && row.TargetId == target && row.CreatedAt >= since)
                .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
                .Select(row => row.Reason)
                .FirstOrDefaultAsync(CancellationToken.None);
            var latest = await db.PanelNotifications.AsNoTracking()
                .Where(notice => notice.TenantId == tenantId && notice.UserId == null && notice.ClientKey.StartsWith(stem) && notice.CreatedAt >= since)
                .OrderByDescending(notice => notice.CreatedAt)
                .Select(notice => new { notice.Severity })
                .FirstOrDefaultAsync(CancellationToken.None);
            var neededBefore = seen is not null ? seen == NeedsInvoiceSeen : latest is not null;
            var needsInvoice = kinds.GetValueOrDefault(invoice.OrderId) == NoInvoiceDueKind.None;
            if (neededBefore == needsInvoice) continue;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO ops.audit_logs ("TenantId", "ActorUserId", "Action", "TargetType", "TargetId", "Reason", "CorrelationId", "CreatedAt")
                VALUES ({tenantId}, NULL, {ClassificationAction}, 'Invoice', {target}, {(needsInvoice ? NeedsInvoiceSeen : NoInvoiceDueSeen)}, 'invoice-no-invoice-due-recheck', now())
                """, CancellationToken.None);
            if (needsInvoice)
                raised.Add(new Change(tenantId, invoice.Id, invoice.OrderId, State.CreationRefused, invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, [], EnteredProblem: true));
            else if (latest is not null && open.Contains(latest.Severity))
                raised.Add(new Change(tenantId, invoice.Id, invoice.OrderId, null, invoice.Status, invoice.LastErrorCode, invoice.ExternalReference,
                    [(State.CreationRefused, new InvoiceProblemNoticePolicy.Closing(NoInvoiceDueClosedTitle, NoInvoiceDueClosedText, PanelNotificationSeverities.Info))]));
        }
        if (raised.Count > 0) await RecordAsync(db, raised);
    }

    // The audit row of a move of a stopped invoice's order between "no invoice needed" and "needs an invoice" (RecheckNoInvoiceDueAsync).
    internal const string ClassificationAction = "INVOICE_NO_INVOICE_DUE_RECHECKED";
    private const string NeedsInvoiceSeen = "Sipariş yeniden fatura gerektiriyor.";
    private const string NoInvoiceDueSeen = "Siparişin bütün ürünleri iptal ya da iade edildi. Fatura gerekmiyor.";

    internal static async Task GuardedAsync(AppDbContext db, Func<Task> write)
    {
        var transaction = db.Database.CurrentTransaction;
        try
        {
            if (transaction is not null) await transaction.CreateSavepointAsync(Savepoint, CancellationToken.None);
            await write();
            if (transaction is not null) await transaction.ReleaseSavepointAsync(Savepoint, CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogFailure(db, WriteStep, exception);
            if (transaction is not null)
            {
                try { await transaction.RollbackToSavepointAsync(Savepoint, CancellationToken.None); }
                // The transaction is the caller's; its own outcome decides.
                catch (Exception rollback) when (DatabaseFaults.IsStoreFault(rollback)) { LogFailure(db, SavepointStep, rollback); }
            }
        }
    }

    // The steps whose failure is swallowed (the invoice flow never fails because of a notice) and logged.
    internal const string CaptureStep = "capture";
    internal const string NoInvoiceDueStep = "no-invoice-due-read";
    internal const string EarlierSendsStep = "earlier-sends-read";
    internal const string WriteStep = "write";
    internal const string SavepointStep = "savepoint-rollback";
    private static readonly ConcurrentDictionary<string, RateLimitedLog> FailureLogs = new(StringComparer.Ordinal);

    // A notice that could not be captured or written: a warning, at most one a minute for each step (OfferWriteModel's
    // pattern); the next warning of a step counts its failures not logged in between. Never throws.
    internal static void LogFailure(AppDbContext db, string step, Exception exception)
    {
        try
        {
            if (!FailureLogs.GetOrAdd(step, _ => new RateLimitedLog(TimeSpan.FromMinutes(1))).TryEnter(Environment.TickCount64, out var unlogged)) return;
            db.GetService<ILoggerFactory>().CreateLogger(typeof(InvoiceProblemNotices)).LogWarning(exception,
                "Invoice problem notice step {Step} failed and was skipped; the invoice flow is not affected, the bell may miss this notice ({Unlogged} more failures of this step since its last warning)",
                step, unlogged);
        }
        catch (Exception) { /* logging never fails the save it reports on */ }
    }

    // Tests: the next failure of every step is logged again.
    internal static void ResetFailureLogs() => FailureLogs.Clear();

    private static async Task RecordOneAsync(AppDbContext db, Change change)
    {
        if (await SubjectAsync(db, change.TenantId, change.OrderId) is not { } subject) return;
        var now = subject.Now.ToUniversalTime();
        var platformCode = subject.PlatformCode?.Trim().ToUpperInvariant();
        var platformName = platformCode is null ? "Pazaryeri" : AttentionNoticePolicy.PlatformName(platformCode);
        var storeName = NewOrderNotice.Clip(subject.DisplayName, 160);
        var orderNumber = subject.OrderNumber.Trim();
        var href = InvoiceProblemNoticePolicy.Href(orderNumber);
        var invoiceSubject = new NoticeSubject("invoice", change.InvoiceId.ToString("D"), $"#{orderNumber}", href);

        var open = InvoiceProblemNoticePolicy.OpenSeverities.ToArray();
        foreach (var (state, closing) in change.Close)
        {
            var stem = InvoiceProblemNoticePolicy.KeyStem(change.InvoiceId, state);
            // The card shows the order on its subject row; a row whose payload could not be written names it in the text.
            var message = InvoiceProblemNoticePolicy.ResolvedMessage(state, platformName, null, closing.Text);
            var payload = Payload(stem, message, closing.Severity == PanelNotificationSeverities.Success ? "success" : "info", now, closing.Title, href, platformCode, storeName, invoiceSubject, null);
            if (payload is null) message = InvoiceProblemNoticePolicy.ResolvedMessage(state, platformName, orderNumber, closing.Text);
            await ServerNotices.SettleNumberedAsync(db, change.TenantId, stem, open, closing.Severity, closing.Title, message, payload, now, CancellationToken.None);
        }

        if (change.Raise is not { } raised) return;
        var raiseStem = InvoiceProblemNoticePolicy.KeyStem(change.InvoiceId, raised);
        var title = InvoiceProblemNoticePolicy.Title(raised, change.LastErrorCode);
        var severity = InvoiceProblemNoticePolicy.Severity(raised, change.LastErrorCode);
        var text = InvoiceProblemNoticePolicy.Message(raised, platformName, null, change.Status, change.LastErrorCode, change.ExternalReference);
        var cardPayload = Payload(raiseStem, text, severity == PanelNotificationSeverities.Error ? "error" : "warning", now, title, href, platformCode, storeName, invoiceSubject, change.LastErrorCode);
        if (cardPayload is null) text = InvoiceProblemNoticePolicy.Message(raised, platformName, orderNumber, change.Status, change.LastErrorCode, change.ExternalReference);
        // One open notice per invoice and state: none is added while one of that stem is still open (not closed), and the
        // next one takes the highest number of the stem plus one (the door's numbered notice).
        await ServerNotices.RaiseNumberedAsync(db, new ServerNotices.Notice(change.TenantId, raiseStem, severity, "INVOICE", title, text, href,
            InvoiceProblemNoticePolicy.ActionLabel, platformCode, storeName, 1, cardPayload, now), open, CancellationToken.None);
    }

    // The order a notice is about, with its store and the database's time.
    internal static async Task<SubjectRow?> SubjectAsync(AppDbContext db, Guid tenantId, Guid orderId) => (await db.Database.SqlQuery<SubjectRow>($"""
            SELECT o."OrderNumber", c."PlatformCode", c."DisplayName", now() AS "Now"
            FROM sales.orders o
            LEFT JOIN integration.platform_connections c ON c."TenantId" = o."TenantId" AND c."Id" = o."ConnectionId"
            WHERE o."TenantId" = {tenantId} AND o."Id" = {orderId}
            """).ToListAsync(CancellationToken.None)).SingleOrDefault();

    // The bell's card (shared/notifications.ts AppNotification), so the bell and the center show it alike. Its id is the
    // stem: the browser takes the row's own key as the id.
    internal static string? Payload(string stem, string message, string kind, DateTimeOffset now, string title, string href, string? platformCode, string? storeName, NoticeSubject subject, string? code)
    {
        var payload = JsonSerializer.Serialize(new NoticeCard(stem, message, kind, now, false, title, InvoiceProblemNoticePolicy.Operation, href, InvoiceProblemNoticePolicy.ActionLabel,
            platformCode, storeName, subject, stem, true, "Otomatik", code), PayloadJson);
        return payload.Length > PanelNotificationPolicy.MaximumPayloadLength ? null : payload;
    }

    internal sealed record SubjectRow(string OrderNumber, string? PlatformCode, string? DisplayName, DateTimeOffset Now);

    internal sealed record NoticeSubject(string Kind, string Id, string Label, string Href);

    private sealed record NoticeCard(string Id, string Message, string Kind, DateTimeOffset CreatedAt, bool Read, string Title, string Operation, string Href, string ActionLabel,
        string? PlatformCode, string? StoreName, NoticeSubject Subject, string GroupKey, bool Recorded, string Source, string? Code);
}
