using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// An instant action whose marketplace response was unclear (timeout, 5xx) leaves an open effect
// record. This job reads the marketplace instead of sending again: if the action took effect the
// record is completed; if it clearly did not, the record is released so the user can try again;
// if the marketplace cannot tell after several reads over 30 minutes of verification (or a day after the action,
// when the reads came too far apart to count), it is closed as unresolved and reported.
// ISLEYICI-9 stage 5 step 2 (16 Nov 2026): moved out of the job processor as it was, before any write job moves, so the
// write services settle their effect records with the same check. It works for one run of one job (run) on the job's
// AppDbContext; it reads the marketplace and stores what it read through the run's order and return ingestion, and never
// sends anything again.
internal sealed class ExternalEffectReconcileService(
    AppDbContext db,
    IssueRecorder issues,
    IOrderPort orders,
    IReturnPort returns,
    TimeProvider timeProvider,
    OrderIngestionService orderIngestion,
    ReturnIngestionService returnIngestion,
    JobRunContext run)
{
    private const string NotAppliedMessage = "Pazaryerine gönderilen işlem uygulanmamış görünüyor; panelden yeniden deneyebilirsiniz.";

    // What the moved code used from the processor: the same classes and helpers the processor calls.
    private Task RecordEffectIssue(ExternalEffectRecord effect, string code, string summary, CancellationToken cancellationToken) =>
        ExternalEffectIssues.RecordAsync(db, issues, effect, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    private Task ResolveIssue(Guid tenantId, string key, CancellationToken cancellationToken) =>
        issues.ResolveAsync(tenantId, key, timeProvider.GetUtcNow(), cancellationToken);

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotency) => new(tenantId, connectionId, correlationId, idempotency, timeProvider.GetUtcNow().AddMinutes(2));

    private void TrackRequest() => run.TrackRequest();

    private void TrackReceived() => run.TrackReceived();

    private void TrackResultFailure(AdapterError? error) => run.TrackResultFailure(error);

    private Task<bool> UpsertOrder(Guid tenantId, Guid connectionId, RemoteOrder remote, CancellationToken cancellationToken) =>
        orderIngestion.UpsertOrder(tenantId, connectionId, remote, cancellationToken);

    private Task UpsertReturn(Guid tenantId, Guid connectionId, RemoteReturnClaim remote, CancellationToken cancellationToken) =>
        returnIngestion.UpsertReturn(tenantId, connectionId, remote, cancellationToken);

    internal async Task<JobExecutionResult> ReconcileExternalEffect(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        Guid effectId;
        try
        {
            using var payload = JsonDocument.Parse(payloadJson);
            effectId = payload.RootElement.GetProperty("effectId").GetGuid();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return JobExecutionResult.Blocked("EFFECT_RECONCILE_PAYLOAD_INVALID", "Doğrulanacak işlem kaydı belirtilmemiş.");
        }
        var effect = await db.ExternalEffectRecords.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == effectId, cancellationToken);
        if (effect is null) return JobExecutionResult.Success();
        if (effect.CompletedAt is not null) return await ExternalEffectUnresolvedNotice.AgainAsync(db, effect, timeProvider.GetUtcNow(), cancellationToken);
        // The job that wrote the record was queued again or leased after this check was queued: a read now could come
        // before its request goes out. It settles the record itself; the check reads after it.
        if (await ExternalEffectSweep.OwnerJobOpenAsync(db, effect, cancellationToken))
            return JobExecutionResult.Continue("Asıl işlem sürüyor; sonuç ondan sonra okunacak.", TimeSpan.FromSeconds(30));

        var now = timeProvider.GetUtcNow();
        // Every return action (approve, reject, Hepsiburada's send-for-review)
        // has a decision row that must leave its in-progress state with the effect.
        var decision = effect.Action?.StartsWith("RETURN_", StringComparison.Ordinal) == true
            ? await db.ReturnDecisions.Where(x => x.TenantId == tenantId && x.IdempotencyKey == effect.IdempotencyKey).OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken)
            : null;
        // A claim read (the return list, on n11 and Pazarama the only one there is) may have confirmed the decision already:
        // nothing is left to ask, and an unreadable claim must not turn the confirmed decision into a failed one.
        var verdict = decision?.Status == "SUCCEEDED" ? EffectVerdict.Applied : effect.Action switch
        {
            "PICKING" or "CHANGE_CARGO_PROVIDER" => await PackageEffectVerdictAsync(tenantId, connectionId, effect, correlationId, cancellationToken),
            "CREATE_PACKAGE" => await PackageCreationVerdictAsync(tenantId, connectionId, effect, correlationId, cancellationToken),
            "RETURN_APPROVE" or "RETURN_REJECT" => await ReturnEffectVerdictAsync(tenantId, connectionId, effect, correlationId, cancellationToken),
            _ => EffectVerdict.Unknown
        };
        if (decision is not null && ExternalEffectJudgement.IsSettled(decision)) decision = null;
        // Unclear reads are counted with the verification time actually spent (a gap while the worker was
        // stopped does not count), so a single unclear read after a restart cannot close an older action.
        if (verdict == EffectVerdict.Unknown)
            (effect.UnclearChecks, effect.VerificationSeconds) = ExternalEffectReconcilePolicy.RecordUnclearCheck(effect.UnclearChecks, effect.VerificationSeconds, effect.LastCheckedAt, now);
        effect.LastCheckedAt = now;
        // KUYRUK-2: the age counts from when the request went out (SentAt, written by ExternalEffectGuard), as the sweep
        // does; a record written long before its request was sent (a wait for quota) is not judged by its creation time.
        var outcome = ExternalEffectReconcilePolicy.Decide(verdict, now - (effect.SentAt ?? effect.CreatedAt), effect.UnclearChecks, TimeSpan.FromSeconds(effect.VerificationSeconds));
        switch (outcome)
        {
            case ExternalEffectOutcome.Applied:
                effect.CompletedAt = now;
                effect.Outcome = ExternalEffectReconcilePolicy.AppliedOutcome;
                if (decision is not null) { decision.Status = "SUBMITTED"; decision.ErrorCode = null; }
                await ResolveIssue(tenantId, $"external-effect:{effect.Id}", cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.Success();
            case ExternalEffectOutcome.NotApplied:
                db.ExternalEffectRecords.Remove(effect);
                // The owner may decide again. The approval may still show later (ReturnNotAppliedDecisions), so its
                // "Stoğa Ekle" is kept: the next claim read that shows it approved adds the stock.
                if (decision is not null) { decision.Status = "FAILED"; decision.ErrorCode = ReturnPendingStockPolicy.NotAppliedCode; decision.CompletedAt = now; }
                await RecordEffectIssue(effect, ReturnPendingStockPolicy.NotAppliedCode,
                    NotAppliedMessage, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                // The check did its work, the action did not: the job says so and the bell tells the owner.
                await ExternalEffectNotAppliedNotice.RaiseAsync(db, effect, now, cancellationToken);
                return JobExecutionResult.SuccessWithNote(ReturnPendingStockPolicy.NotAppliedCode, NotAppliedMessage);
            case ExternalEffectOutcome.Unresolved:
                effect.CompletedAt = now;
                effect.Outcome = ExternalEffectReconcilePolicy.UnresolvedOutcome;
                // The decision must not stay "in progress" forever: it fails
                // with a code the next claim read can still upgrade to success.
                if (decision is not null) { decision.Status = "FAILED"; decision.ErrorCode = "EXTERNAL_EFFECT_UNRESOLVED"; decision.CompletedAt = now; }
                await RecordEffectIssue(effect, ReturnPendingStockPolicy.UnresolvedCode, ExternalEffectUnresolvedNotice.Summary, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                // Nobody knows whether the action took effect: the check waits for review and the bell tells the owner.
                await ExternalEffectUnresolvedNotice.RaiseAsync(db, effect, now, cancellationToken);
                return ExternalEffectUnresolvedNotice.Review();
            default:
                // The read count and verification time are kept for the next read.
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.Continue("İşlemin sonucu pazaryerinden kısa süre içinde yeniden okunacak.", TimeSpan.FromSeconds(30));
        }
    }

    // Judged by the package as this read brought it (ExternalEffectJudgement.Package).
    internal async Task<EffectVerdict> PackageEffectVerdictAsync(Guid tenantId, Guid connectionId, ExternalEffectRecord effect, string correlationId, CancellationToken cancellationToken)
    {
        var target = await db.ShipmentPackages.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id == effect.TargetId)
            .Select(x => new { x.OrderId, x.ExternalPackageId })
            .SingleOrDefaultAsync(cancellationToken);
        if (target is null) return EffectVerdict.Unknown;
        if (await RefreshOrderAsync(tenantId, connectionId, target.OrderId, $"{effect.IdempotencyKey}:verify", correlationId, cancellationToken) is not { } remote) return EffectVerdict.Unknown;
        // The read's own package was refused (its quantities break the order's lines): the stored one is from before.
        if (run.RefusedPackageIds.Contains(target.ExternalPackageId)) return EffectVerdict.Unknown;
        var package = await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == effect.TargetId, cancellationToken);
        var read = remote.Packages.FirstOrDefault(x => string.Equals(x.ExternalPackageId, target.ExternalPackageId, StringComparison.Ordinal));
        return ExternalEffectJudgement.Package(effect.Action, effect.ExpectedValue, read, package.Status, package.CargoProviderExternalId);
    }

    // A package creation shows as more packages on the order than before the request; with one of the read's packages refused
    // (it is not stored, and may be the new one) the count says nothing.
    private async Task<EffectVerdict> PackageCreationVerdictAsync(Guid tenantId, Guid connectionId, ExternalEffectRecord effect, string correlationId, CancellationToken cancellationToken)
    {
        if (effect.TargetId is not { } orderId || !int.TryParse(effect.ExpectedValue, out var packagesBefore)) return EffectVerdict.Unknown;
        if (await RefreshOrderAsync(tenantId, connectionId, orderId, $"{effect.IdempotencyKey}:verify", correlationId, cancellationToken) is null || run.RefusedPackageIds.Count > 0) return EffectVerdict.Unknown;
        var packages = await db.ShipmentPackages.AsNoTracking().CountAsync(x => x.TenantId == tenantId && x.OrderId == orderId && x.Status != ShipmentPackageStatus.Cancelled, cancellationToken);
        return packages > packagesBefore ? EffectVerdict.Applied : EffectVerdict.NotApplied;
    }

    // A return decision takes the claim out of the state that waited for the seller's action; while the marketplace itself
    // looks at the return (a fraud check) the read says neither.
    private async Task<EffectVerdict> ReturnEffectVerdictAsync(Guid tenantId, Guid connectionId, ExternalEffectRecord effect, string correlationId, CancellationToken cancellationToken)
    {
        var claim = await db.ReturnClaims.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id == effect.TargetId)
            .Select(x => new { x.Id, x.ExternalClaimId })
            .SingleOrDefaultAsync(cancellationToken);
        if (claim is null) return EffectVerdict.Unknown;
        TrackRequest();
        var remote = await returns.GetAsync(Context(tenantId, connectionId, correlationId, $"{effect.IdempotencyKey}:verify"), claim.ExternalClaimId, cancellationToken);
        if (!remote.IsSuccess) { TrackResultFailure(remote.Error); return EffectVerdict.Unknown; }
        TrackReceived();
        await UpsertReturn(tenantId, connectionId, remote.Value!, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        // A decision on some of the claim's lines is judged by those lines: the claim stays actionable while its other
        // lines wait for their own decision.
        var decisionLineIds = await db.ReturnDecisions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.IdempotencyKey == effect.IdempotencyKey)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => x.ReturnLineIds)
            .FirstOrDefaultAsync(cancellationToken);
        if (decisionLineIds is { Length: > 0 })
        {
            var lineStatuses = await db.ReturnLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ClaimId == claim.Id && decisionLineIds.Contains(x.Id))
                .Select(x => x.RawStatus)
                .ToListAsync(cancellationToken);
            if (lineStatuses.Count == decisionLineIds.Length && lineStatuses.All(status => !string.IsNullOrWhiteSpace(status)))
                return ExternalEffectJudgement.ReturnLines(lineStatuses);
        }
        var stored = await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == claim.Id).Select(x => new { x.Status, x.RawStatus }).SingleAsync(cancellationToken);
        return ExternalEffectJudgement.ReturnClaim(stored.Status, stored.RawStatus);
    }

    // The order as this read brought it, stored; null when it could not be read, or when the ingestion refused the read (a line
    // missing or without a package, an invalid quantity): nothing of it is stored, so the panel's old state judges nothing.
    private async Task<RemoteOrder?> RefreshOrderAsync(Guid tenantId, Guid connectionId, Guid orderId, string purpose, string correlationId, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == orderId)
            .Select(x => new { x.ExternalOrderId, Hint = new OrderLookupHint(x.OrderedAt, x.LastRemoteModifiedAt, x.StoreFrontCode) })
            .SingleOrDefaultAsync(cancellationToken);
        if (order is null) return null;
        TrackRequest();
        var remote = await orders.GetAsync(Context(tenantId, connectionId, correlationId, purpose), order.ExternalOrderId, order.Hint, cancellationToken);
        if (!remote.IsSuccess) { TrackResultFailure(remote.Error); return null; }
        TrackReceived();
        run.RefusedPackageIds.Clear();
        return await UpsertOrder(tenantId, connectionId, remote.Value!, cancellationToken) ? remote.Value : null;
    }
}
