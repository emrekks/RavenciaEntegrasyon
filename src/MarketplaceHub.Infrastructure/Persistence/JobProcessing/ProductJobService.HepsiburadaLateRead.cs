using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The late re-read of a refused Hepsiburada product update (13 Dec 2026). Three SLR007 picture updates were answered
// "MEDIA ... REJECTED" at the first poll (+2 min) and stopped there, yet the owner sees the pictures on Hepsiburada and
// did not upload them himself. Hepsiburada's docs list the statuses (product COMPLETED / UNCOMPLETED; field APPROVED,
// REJECTED, IN_PROGRESS, PARTIAL_APPROVED) without saying which are final, so the panel now observes instead of guessing:
// the refused line's raw answer is kept as codes (RefusedLineCodes), and the same trackingId is read again, read only, at
// about +15 min and +1 h after the refusal. Nothing is sent, nothing is retried; the check runs as an approval check
// (PRODUCT_APPROVAL_RECONCILE, the read-only follow-up the update already queues) whose payload carries LateRead.
// Only positive evidence changes anything: the line answered COMPLETED with every field approved (UPDATE_APPROVED), or
// partly approved with each field it refused now approved. Then the variant is recorded the way a first acceptance is
// (IMPORT_ACCEPTED, the accepted known values, the approval check), and once none of the update's refused variants is
// left the update job is closed with the existing later-success marker. A refusal answered again, an answer still in
// review, an empty or failed read: nothing changes; unknown stays unknown.
internal sealed partial class ProductJobService
{
    internal const string LateReadDedupPrefix = "hepsiburada-update-late-read";
    internal const string LateReadPendingCode = "HEPSIBURADA_UPDATE_LATE_READ_PENDING";
    internal const string LateReadLaterApprovedCode = "HEPSIBURADA_UPDATE_LATER_APPROVED";
    internal const string LateReadUnchangedCode = "HEPSIBURADA_UPDATE_LATE_READ_UNCHANGED";
    internal const string LateReadUnreadCode = "HEPSIBURADA_UPDATE_LATE_READ_UNREAD";
    internal const string LateReadStoppedCode = "HEPSIBURADA_UPDATE_LATE_READ_STOPPED";

    // The update job's text while and after the reads (the web reads the lead, job-outcome.ts): Hepsiburada's report, not
    // a claim that nothing was applied.
    internal const string ReportedLead = "Hepsiburada ret bildirdi";
    internal const string LateReadPendingNote = "sonuç +15 dk ve +1 sa'te yeniden okunacak";
    internal const string LateReadUnchangedNote = "yeniden okumalarda değişmedi";
    internal const string LateReadUnreadNote = "yeniden okunamadı (bağlantı kapalı ya da yanıt alınamadı)";

    // When each read is due, counted from the refusal; at most this many reads per refused update.
    internal static readonly TimeSpan[] LateReadDelays = [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];
    internal static int LateReadMaxReads => LateReadDelays.Length;

    // After this the reads end even if a quota wait held one back.
    internal static readonly TimeSpan LateReadWindow = TimeSpan.FromHours(3);

    private static readonly TimeZoneInfo LateReadZone = DashboardReadService.ResolveTimezone("Europe/Istanbul");

    // Per variant Hepsiburada refused in a product update answer, that answer's codes (productStatus, field results).
    internal static IReadOnlyDictionary<Guid, string>? RefusedLineCodes(IReadOnlyList<ChannelListingVariant> listings, IReadOnlyList<RemoteOperationLine> lines)
    {
        var byKey = lines.Where(line => !line.Succeeded && IsHepsiburadaUpdateLine(line) && !string.IsNullOrWhiteSpace(line.ResultCodes))
            .GroupBy(line => line.ExternalKey.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Last().ResultCodes!, StringComparer.OrdinalIgnoreCase);
        var codes = listings.Where(listing => listing.ActualStatus == "UPDATE_REJECTED" && listing.ExternalSku is { } sku && byKey.ContainsKey(sku.Trim()))
            .ToDictionary(listing => listing.VariantId, listing => byKey[listing.ExternalSku!.Trim()]);
        return codes.Count > 0 ? codes : null;
    }

    // The refused variants' outcome text: Hepsiburada's reason and the answer's codes; null when none was kept (as before).
    internal static IReadOnlyDictionary<Guid, string?>? RefusedLineReasons(ProductUpdateJobPayload payload, IEnumerable<ChannelListingVariant> listings)
    {
        if (payload.RefusedLineCodes is not { Count: > 0 } codes) return null;
        return listings.Where(listing => listing.ActualStatus == "UPDATE_REJECTED" && codes.ContainsKey(listing.VariantId))
            .ToDictionary(listing => listing.VariantId, listing => JobVariantResultPolicy.Reason([listing.RejectionCode, $"Hepsiburada yanıtı: {codes[listing.VariantId]}"]));
    }

    internal static JobExecutionResult HepsiburadaReportedRefusal(bool all, string refusedText, string trackingId) =>
        JobExecutionResult.Blocked(all ? "PRODUCT_UPDATE_REJECTED" : "PRODUCT_UPDATE_PARTIAL_FAILURE",
            $"{ReportedLead} ({(all ? "tüm varyantlar" : "bazı varyantlar")}); {LateReadPendingNote}.{refusedText}", trackingId);

    // Queues the late reads of a refused Hepsiburada product update; false when there is nothing to read again (no
    // refused product update line kept, no trackingId). Saved with the caller's changes.
    private async Task<bool> ScheduleHepsiburadaLateReadAsync(Guid tenantId, Guid connectionId, ProductUpdateJobPayload payload, ChannelListingProfile profile,
        IReadOnlyList<ChannelListingVariant> listings, string? trackingId, string correlationId, CancellationToken cancellationToken)
    {
        if (payload.RefusedLineCodes is not { Count: > 0 } codes || string.IsNullOrWhiteSpace(trackingId)) return false;
        var refused = listings.Where(listing => listing.ActualStatus == "UPDATE_REJECTED" && codes.ContainsKey(listing.VariantId)).Select(listing => listing.VariantId).ToList();
        if (refused.Count == 0) return false;
        var now = timeProvider.GetUtcNow();
        var jobId = Guid.CreateVersion7();
        var late = new HepsiburadaUpdateLateRead(payload.JobId, profile.Id, HasItems(payload.UnapprovedPayloadJson) ? "POLL_UNAPPROVED" : "POLL_CONTENT", now, refused);
        // ProfileId stays empty at the top: this read is no publication success of the card (PublicationJobSupersession).
        var body = JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(jobId, payload.ProductId, Guid.Empty, payload.PayloadHash, now, now + LateReadWindow, trackingId, LateRead: late));
        await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductApprovalReconcile, body,
            $"{LateReadDedupPrefix}:{connectionId:N}:{payload.JobId:N}", correlationId, now + LateReadDelays[0])
        {
            Id = jobId,
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductApprovalReconcile, userInitiated: true),
            MaxAttempts = 12,
            CreatedAt = now
        }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
        return true;
    }

    private async Task<JobExecutionResult> ReReadRefusedHepsiburadaUpdateAsync(Guid tenantId, Guid connectionId, ProductApprovalReconciliationJobPayload payload,
        HepsiburadaUpdateLateRead late, string correlationId, CancellationToken cancellationToken)
    {
        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.JobId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile, cancellationToken);
        var update = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == late.UpdateJobId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductUpdate, cancellationToken);
        if (job is null || update is null || string.IsNullOrWhiteSpace(payload.ExternalOperationId) || late.RefusedVariantIds.Count == 0)
            return JobExecutionResult.SuccessWithNote(LateReadStoppedCode, "Yeniden okunacak Hepsiburada güncellemesi bulunamadı; okunmadı, hiçbir şey değişmedi.");
        var refusedIds = late.RefusedVariantIds.ToArray();
        var listings = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == late.ProfileId && refusedIds.Contains(x.VariantId)).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && refusedIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        // Only a variant still refused by this very send is read for: one sent again since, or settled otherwise, is not.
        var stillRefused = listings.Where(listing => listing.ActualStatus == "UPDATE_REJECTED" && states.TryGetValue(listing.VariantId, out var state)
            && string.Equals(state.PayloadHash, payload.PayloadHash, StringComparison.Ordinal)).ToList();
        if (update.Status != JobStatus.Blocked || stillRefused.Count == 0)
            return JobExecutionResult.SuccessWithNote(LateReadStoppedCode, "Hepsiburada güncellemesi artık bu retle beklemiyor (yeniden gönderildi ya da kapandı); yeniden okunmadı.");
        var now = timeProvider.GetUtcNow();
        if (late.ReadsDone >= LateReadMaxReads || now > payload.DeadlineAt) return await EndLateReadAsync(tenantId, update, late, cancellationToken);

        // The slot is taken before the call, so a crash after it never makes a third read.
        var before = late;
        late = late with { ReadsDone = late.ReadsDone + 1 };
        job.PayloadJson = JsonSerializer.Serialize(payload with { LateRead = late }); job.PayloadHash = Hash(job.PayloadJson);
        await db.SaveChangesAsync(cancellationToken);
        RemoteOperationStatus? answer = null;
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        // A connection turned off is not read: the slot passes without a call.
        if (connection is not null && IntegrationRuntimePolicy.AllowsManualRead(connection))
        {
            TrackRequest();
            var read = await products.GetOperationAsync(Context(tenantId, connectionId, correlationId, $"{LateReadDedupPrefix}:{late.UpdateJobId:N}:{late.ReadsDone}"), payload.ExternalOperationId, cancellationToken);
            if (!read.IsSuccess)
            {
                TrackResultFailure(read.Error);
                // A quota answer is no answer: the slot is given back and waits like any Hepsiburada read (the job keeps its
                // attempt, the connection backs off), within the window.
                if (read.Error!.Class == AdapterErrorClass.RateLimit && now + TimeSpan.FromMinutes(1) < payload.DeadlineAt)
                {
                    job.PayloadJson = JsonSerializer.Serialize(payload with { LateRead = before }); job.PayloadHash = Hash(job.PayloadJson);
                    await db.SaveChangesAsync(cancellationToken);
                    return JobExecutionResult.FromAdapterError(read.Error);
                }
            }
            else { TrackReceived(); answer = read.Value; }
        }
        var answered = answer is not null && string.Equals(answer.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase);
        if (answered) late = late with { ReadsAnswered = late.ReadsAnswered + 1 };
        var lines = answered ? await HepsiburadaLinesByStockCodeAsync(tenantId, connectionId, answer!.Lines, stillRefused, cancellationToken) : [];
        var byStockCode = lines.GroupBy(line => line.ExternalKey.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        ProductUpdateJobPayload? updatePayload;
        try { updatePayload = JsonSerializer.Deserialize<ProductUpdateJobPayload>(update.PayloadJson, JsonOptions); }
        catch (JsonException) { updatePayload = null; }
        var confirmed = updatePayload is null ? [] : stillRefused.Where(listing => byStockCode.TryGetValue(listing.ExternalSku?.Trim() ?? "", out var line)
            && ConfirmsRefusedLine(line, updatePayload.RefusedLineCodes?.GetValueOrDefault(listing.VariantId))).ToList();
        job.PayloadJson = JsonSerializer.Serialize(payload with { LateRead = late }); job.PayloadHash = Hash(job.PayloadJson);
        if (confirmed.Count > 0)
            return await AcceptLaterApprovalAsync(tenantId, connectionId, payload, late, update, updatePayload!, stillRefused, confirmed, byStockCode, answer, correlationId, now, cancellationToken);
        await RecordLateReadResultsAsync(tenantId, payload.JobId, stillRefused, confirmed, byStockCode, answer, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (late.ReadsDone < LateReadMaxReads)
            return JobExecutionResult.Retry(LateReadPendingCode, $"{ReportedLead}; sonuç +1 sa'te yeniden okunacak (okuma {late.ReadsDone}/{LateReadMaxReads}).",
                NextLateReadDelay(late, now));
        return await EndLateReadAsync(tenantId, update, late, cancellationToken);
    }

    internal static TimeSpan NextLateReadDelay(HepsiburadaUpdateLateRead late, DateTimeOffset now)
    {
        var due = late.RejectedAt + LateReadDelays[Math.Min(late.ReadsDone, LateReadDelays.Length - 1)] - now;
        return due > TimeSpan.FromMinutes(1) ? due : TimeSpan.FromMinutes(1);
    }

    // Positive evidence only: the line is answered COMPLETED with every field approved, or partly approved with each field
    // it refused before now approved. In review, refused again, missing or unknown is no evidence.
    internal static bool ConfirmsRefusedLine(RemoteOperationLine? line, string? refusedCodes)
    {
        if (line is not { Succeeded: true } || !IsHepsiburadaUpdateLine(line)) return false;
        if (line.Status == "UPDATE_APPROVED") return true;
        if (line.Status != "UPDATE_PARTIALLY_APPROVED") return false;
        var refusedFields = HepsiburadaJsonMapper.FieldsWithResult(refusedCodes, "REJECTED");
        var approved = (line.ApprovedFields ?? []).Select(HepsiburadaJsonMapper.FieldCode).ToHashSet(StringComparer.Ordinal);
        return refusedFields.Count > 0 && refusedFields.All(approved.Contains);
    }

    private Task RecordLateReadResultsAsync(Guid tenantId, Guid jobId, List<ChannelListingVariant> stillRefused, List<ChannelListingVariant> confirmed,
        IReadOnlyDictionary<string, RemoteOperationLine> byStockCode, RemoteOperationStatus? answer, CancellationToken cancellationToken) =>
        RecordJobVariantResults(tenantId, jobId, MarketplaceJobTypes.ProductApprovalReconcile, stillRefused,
            stillRefused.ToDictionary(listing => listing.VariantId, listing => LateReadOutcome(listing, byStockCode, answer, confirmed.Contains(listing))), cancellationToken);

    private static string? LateReadOutcome(ChannelListingVariant listing, IReadOnlyDictionary<string, RemoteOperationLine> byStockCode, RemoteOperationStatus? answer, bool confirmed)
    {
        if (confirmed) return "Hepsiburada sonradan onayladı (yeniden okumada).";
        var line = byStockCode.GetValueOrDefault(listing.ExternalSku?.Trim() ?? "");
        var read = answer is null ? "okunamadı" : line is null ? $"yanıtta satır yok ({answer.Status})"
            : line.ResultCodes ?? line.Status ?? "durum yok";
        return JobVariantResultPolicy.Reason([listing.RejectionCode, $"Yeniden okuma: {read}"]);
    }

    // The confirmed variants recorded as a first acceptance would record them (CompleteProductUpdate, Hepsiburada): import
    // accepted, the accepted fields as known values, the approval check queued; the update job closed once none is refused.
    private async Task<JobExecutionResult> AcceptLaterApprovalAsync(Guid tenantId, Guid connectionId, ProductApprovalReconciliationJobPayload payload,
        HepsiburadaUpdateLateRead late, IntegrationJob update, ProductUpdateJobPayload updatePayload, List<ChannelListingVariant> stillRefused,
        List<ChannelListingVariant> confirmed, IReadOnlyDictionary<string, RemoteOperationLine> byStockCode, RemoteOperationStatus? answer, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var confirmedIds = confirmed.Select(listing => listing.VariantId).ToArray();
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && confirmedIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        foreach (var listing in confirmed)
        {
            listing.ActualStatus = "IMPORT_ACCEPTED"; listing.RejectionCode = null;
            if (states.TryGetValue(listing.VariantId, out var state)) { state.ActualStatus = ListingSaleStatePolicy.AfterUpdate(state.ActualStatus, listing.ActualStatus); state.LastRejectionCode = null; state.BumpVersion(); }
        }
        await RecordAcceptedListingValuesAsync(tenantId, connectionId, await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), late.Phase, updatePayload,
            confirmed.Select(listing => byStockCode[listing.ExternalSku!.Trim()]), confirmed, now, cancellationToken);
        await RecordLateReadResultsAsync(tenantId, payload.JobId, stillRefused, confirmed, byStockCode, answer, cancellationToken);
        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == late.ProfileId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is not null && profile.ActualStatus is "UPDATE_REJECTED" or "UPDATE_PARTIAL_FAILURE")
        {
            Guid[] notSent = [.. updatePayload.NotSentVariantIds ?? []];
            var sent = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id && !notSent.Contains(x.VariantId)).ToListAsync(cancellationToken);
            var rejected = sent.Count(x => x.ActualStatus == "UPDATE_REJECTED");
            profile.ActualStatus = rejected == 0 ? "IMPORT_ACCEPTED" : rejected == sent.Count ? "UPDATE_REJECTED" : "UPDATE_PARTIAL_FAILURE";
            profile.LastRejectionCode = sent.Select(x => x.RejectionCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)); profile.BumpVersion();
            await EnsureApprovalReconciliationJob(tenantId, connectionId, payload.ProductId, profile.Id, payload.PayloadHash, correlationId, cancellationToken,
                payload.ExternalOperationId, notSentVariantIds: updatePayload.NotSentVariantIds);
        }
        await db.SaveChangesAsync(cancellationToken);
        var when = $"ret {LocalTime(late.RejectedAt)}, onay okundu {LocalTime(now)}";
        var left = stillRefused.Count - confirmed.Count;
        if (left == 0)
        {
            // The update's refusal no longer stands: closed with the later-success marker; its attempts keep the refusal.
            var closed = await Jobs.JobStateMachine.CancelWhereAsync(db.IntegrationJobs.Where(x => x.Id == update.Id && x.TenantId == tenantId && x.Status == JobStatus.Blocked),
                now, PublicationJobSupersession.Code, $"Hepsiburada sonradan onayladı ({when}); bu eski ret kaydı kapatıldı.", keepEarlierCompletedAt: true, cancellationToken);
            await Jobs.JobStateMachine.PublishBulkAsync(db, new Dictionary<Guid, int> { [tenantId] = closed }, now, JobStatus.Cancelled, cancellationToken);
            return JobExecutionResult.SuccessWithNote(LateReadLaterApprovedCode, $"Hepsiburada sonradan onayladı ({when}); {confirmed.Count} varyant kabul edildi olarak kaydedildi.");
        }
        await SetUpdateSummaryAsync(tenantId, update, $"{ReportedLead}; {confirmed.Count} varyantı sonradan onayladı ({when}), {left} varyant için ret sürüyor.", now, cancellationToken);
        if (late.ReadsDone < LateReadMaxReads)
            return JobExecutionResult.Retry(LateReadPendingCode, $"Hepsiburada {confirmed.Count} varyantı sonradan onayladı; kalan {left} varyant +1 sa'te yeniden okunacak.", NextLateReadDelay(late, now));
        return JobExecutionResult.SuccessWithNote(LateReadLaterApprovedCode, $"Hepsiburada {confirmed.Count} varyantı sonradan onayladı ({when}); {left} varyant için ret yeniden okumalarda değişmedi.");
    }

    // The reads are over without a confirmation: the update's text says so, nothing else changes.
    private async Task<JobExecutionResult> EndLateReadAsync(Guid tenantId, IntegrationJob update, HepsiburadaUpdateLateRead late, CancellationToken cancellationToken)
    {
        var note = late.ReadsAnswered > 0 ? LateReadUnchangedNote : LateReadUnreadNote;
        if (update.LastErrorSummary?.Contains(LateReadPendingNote, StringComparison.Ordinal) == true)
            await SetUpdateSummaryAsync(tenantId, update, update.LastErrorSummary.Replace(LateReadPendingNote, note, StringComparison.Ordinal), timeProvider.GetUtcNow(), cancellationToken);
        else await db.SaveChangesAsync(cancellationToken);
        return late.ReadsAnswered > 0
            ? JobExecutionResult.SuccessWithNote(LateReadUnchangedCode, $"{ReportedLead}; {LateReadUnchangedNote} ({late.ReadsAnswered} okuma). Hiçbir şey değiştirilmedi.")
            : JobExecutionResult.SuccessWithNote(LateReadUnreadCode, $"{ReportedLead}; {LateReadUnreadNote}. Sonuç bilinmiyor; hiçbir şey değiştirilmedi.");
    }

    // The blocked update's own text, nothing else of it (status, code, attempts stay).
    private async Task SetUpdateSummaryAsync(Guid tenantId, IntegrationJob update, string summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (update.Status == JobStatus.Blocked && !string.Equals(update.LastErrorSummary, summary, StringComparison.Ordinal))
        {
            update.LastErrorSummary = Short(summary, 2000); update.BumpVersion();
            Jobs.JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Blocked, 1);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string LocalTime(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, LateReadZone).ToString("d MMMM HH:mm", CultureInfo.GetCultureInfo("tr-TR"));
}
