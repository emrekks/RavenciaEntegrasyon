using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Faturalar › İncelenecekler: "Çözüldü Olarak İşaretle" and "İşareti Kaldır" (InvoiceReviewPolicy). A mark is the owner's
// statement only. It writes the mark, its audit record, the closing of the matching open bell notice (INFO, "sahibi çözüldü
// olarak işaretledi") and the resolving of the matching open operational issue; it never changes an invoice, its retry
// counters, or anything sent to E-Faturam or a marketplace.
internal sealed class InvoiceReviewMarkService(AppDbContext db, TimeProvider timeProvider,
    Func<Guid, IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyList<WorkspaceCandidate>>> reviewCandidates)
{
    public async Task<ServiceResult<InvoiceReviewMarkResult>> MarkReviewedAsync(Guid tenantId, Guid userId, InvoiceReviewMarkCommand command, string correlationId, CancellationToken cancellationToken)
    {
        var seen = new Dictionary<Guid, string?>();
        foreach (var item in command.Items ?? []) seen.TryAdd(item.PackageId, item.ReviewKey?.Trim());
        if (seen.Count is 0 or > InvoiceReviewPolicy.MaximumBatch)
            return ServiceResult<InvoiceReviewMarkResult>.Fail("INVOICE_REVIEW_SELECTION_INVALID", $"İşaretlemek için 1 ile {InvoiceReviewPolicy.MaximumBatch} arasında satır seçin.", 400);
        var note = command.Note?.Trim();
        if (note?.Length > InvoiceReviewPolicy.MaximumNoteLength)
            return ServiceResult<InvoiceReviewMarkResult>.Fail("INVOICE_REVIEW_NOTE_TOO_LONG", $"Not en çok {InvoiceReviewPolicy.MaximumNoteLength} karakter uzunluğunda olabilir.", 400);
        if (string.IsNullOrEmpty(note)) note = null;
        try
        {
            return await MarkOnceAsync(tenantId, userId, seen, note, correlationId, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Two marks of the same row at once: the other one stands; this one is read again and answers as usual.
            db.ChangeTracker.Clear();
            return await MarkOnceAsync(tenantId, userId, seen, note, correlationId, cancellationToken);
        }
    }

    private async Task<ServiceResult<InvoiceReviewMarkResult>> MarkOnceAsync(Guid tenantId, Guid userId, IReadOnlyDictionary<Guid, string?> seen, string? note, string correlationId, CancellationToken cancellationToken)
    {
        var packageIds = seen.Keys.ToArray();
        var candidates = await ReviewCandidatesAsync(tenantId, packageIds, cancellationToken);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var userName = await db.Users.AsNoTracking().Where(user => user.Id == userId).Select(user => user.DisplayName).SingleOrDefaultAsync(cancellationToken);
        var existing = await db.InvoiceReviewMarks.Where(mark => mark.TenantId == tenantId && packageIds.Contains(mark.PackageId)).ToDictionaryAsync(mark => mark.PackageId, cancellationToken);
        var marked = new List<(WorkspaceCandidate Candidate, string Reason)>();
        var changed = 0;
        foreach (var candidate in candidates)
        {
            // Only a row that needs review now, in the situation the owner looked at.
            if (WorkspaceReviewKey(candidate) is not { } key) continue;
            if (!string.Equals(seen[candidate.Package.Id], key, StringComparison.Ordinal)) { changed++; continue; }
            var reason = WorkspaceReviewReason(candidate)!;
            if (!existing.TryGetValue(candidate.Package.Id, out var mark))
            {
                mark = new InvoiceReviewMark { Id = Guid.CreateVersion7(), TenantId = tenantId, PackageId = candidate.Package.Id, ReasonKey = key };
                db.InvoiceReviewMarks.Add(mark);
            }
            mark.InvoiceId = candidate.Invoice?.Id;
            mark.ReasonKey = key;
            mark.Note = note;
            mark.MarkedByUserId = userId;
            mark.MarkedByName = userName;
            mark.MarkedAt = now;
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = "INVOICE_REVIEW_MARKED",
                TargetType = "ShipmentPackage",
                TargetId = candidate.Package.Id.ToString("D"),
                Reason = Clip($"{key}{(note is null ? "" : $" · {note}")}", 500),
                CorrelationId = correlationId,
                CreatedAt = now
            });
            if (candidate.Invoice is { } invoice) await ResolveReviewIssueAsync(tenantId, invoice.Id, reason, now, cancellationToken);
            marked.Add((candidate, reason));
        }
        await db.SaveChangesAsync(cancellationToken);
        // The open bell notice of a marked problem state closes as the owner's statement (never as verified).
        foreach (var (candidate, reason) in marked)
        {
            if (candidate.Invoice is not { } invoice || !TryProblemState(reason, out var state)) continue;
            await InvoiceProblemNotices.CloseAsMarkedAsync(db, tenantId, invoice.Id, candidate.Order.Id, state);
        }
        return ServiceResult<InvoiceReviewMarkResult>.Ok(new(marked.Count, packageIds.Length - marked.Count - changed, changed));
    }

    public async Task<ServiceResult<InvoiceReviewClearResult>> ClearReviewMarksAsync(Guid tenantId, Guid userId, InvoiceReviewClearCommand command, string correlationId, CancellationToken cancellationToken)
    {
        var ids = (command.PackageIds ?? []).Distinct().ToArray();
        if (ids.Length is 0 or > InvoiceReviewPolicy.MaximumBatch)
            return ServiceResult<InvoiceReviewClearResult>.Fail("INVOICE_REVIEW_SELECTION_INVALID", $"İşaretini kaldırmak için 1 ile {InvoiceReviewPolicy.MaximumBatch} arasında satır seçin.", 400);
        var marks = await db.InvoiceReviewMarks.Where(mark => mark.TenantId == tenantId && ids.Contains(mark.PackageId)).ToListAsync(cancellationToken);
        var currentKeys = marks.Count == 0 ? new Dictionary<Guid, string?>()
            : (await ReviewCandidatesAsync(tenantId, marks.Select(mark => mark.PackageId).ToArray(), cancellationToken)).ToDictionary(candidate => candidate.Package.Id, WorkspaceReviewKey);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        foreach (var mark in marks)
        {
            db.InvoiceReviewMarks.Remove(mark);
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = "INVOICE_REVIEW_MARK_CLEARED",
                TargetType = "ShipmentPackage",
                TargetId = mark.PackageId.ToString("D"),
                Reason = Clip(mark.ReasonKey, 500),
                CorrelationId = correlationId,
                CreatedAt = now
            });
            // The issue the mark resolved is open again (the situation was not settled after all), only while that situation
            // still holds: a row that moved on since keeps its issue as it is.
            var stillHolds = currentKeys.TryGetValue(mark.PackageId, out var currentKey) && string.Equals(currentKey, mark.ReasonKey, StringComparison.Ordinal);
            if (stillHolds && mark.InvoiceId is { } invoiceId) await ReopenReviewIssueAsync(tenantId, invoiceId, InvoiceReviewPolicy.ReasonOf(mark.ReasonKey), now, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<InvoiceReviewClearResult>.Ok(new(marks.Count));
    }

    private static bool TryProblemState(string reason, out InvoiceProblemNoticePolicy.State state)
    {
        foreach (var candidate in Enum.GetValues<InvoiceProblemNoticePolicy.State>())
        {
            if (InvoiceProblemNoticePolicy.StateCode(candidate) != reason) continue;
            state = candidate;
            return true;
        }
        state = default;
        return false;
    }

    // The operational issue of the marked situation: "Fatura Düzeltme Gerekli" and "İade Belgesi Gerekli". Its words stay
    // as they are (a changed note is a new situation, InvoiceAdjustmentTracking reopens it then); the audit record holds who
    // marked it and why (InvoiceReviewPolicy.MarkedText).
    private async Task ResolveReviewIssueAsync(Guid tenantId, Guid invoiceId, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ReviewIssueKey(invoiceId, reason) is not { } key) return;
        var issue = await db.OperationalIssues.SingleOrDefaultAsync(item => item.TenantId == tenantId && item.DedupeKey == key, cancellationToken);
        if (issue is null || issue.Status == IssueStatus.Resolved) return;
        issue.Status = IssueStatus.Resolved;
        issue.ResolvedAt = now;
        issue.LastSeenAt = now;
    }

    private async Task ReopenReviewIssueAsync(Guid tenantId, Guid invoiceId, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ReviewIssueKey(invoiceId, reason) is not { } key) return;
        var issue = await db.OperationalIssues.SingleOrDefaultAsync(item => item.TenantId == tenantId && item.DedupeKey == key, cancellationToken);
        if (issue is null || issue.Status != IssueStatus.Resolved) return;
        issue.Status = IssueStatus.Open;
        issue.ResolvedAt = null;
        issue.LastSeenAt = now;
    }

    private static string? ReviewIssueKey(Guid invoiceId, string reason) => reason switch
    {
        _ when reason == InvoiceProblemNoticePolicy.StateCode(InvoiceProblemNoticePolicy.State.AdjustmentRequired) => InvoiceAdjustmentTracking.AdjustmentIssueKey(invoiceId),
        InvoiceReviewPolicy.ReturnDocument => InvoiceAdjustmentTracking.ReturnDocumentIssueKey(invoiceId),
        _ => null
    };

    private static string Clip(string value, int maximum) => value.Length > maximum ? value[..maximum] : value;

    private Task<IReadOnlyList<WorkspaceCandidate>> ReviewCandidatesAsync(Guid tenantId, IReadOnlyCollection<Guid> packageIds, CancellationToken cancellationToken) => reviewCandidates(tenantId, packageIds, cancellationToken);

    private static string? WorkspaceReviewReason(WorkspaceCandidate candidate) => InvoicingBillingService.WorkspaceReviewReason(candidate);

    private static string? WorkspaceReviewKey(WorkspaceCandidate candidate) => InvoicingBillingService.WorkspaceReviewKey(candidate);
}
