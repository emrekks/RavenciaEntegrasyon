using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The bell of an exchange's invoice re-send (ExchangeInvoiceResendNoticeTexts), written once the save of the claim's note stood
// (HepsiburadaExchangeInvoiceResend.NoteAsync). It rings once per open of the record (NotifiedOpenCount < OpenCount, kept with the
// record, so a notice the owner removed or the retention deleted never rings again) and closes with the record, or when the record stops
// being a problem. The notice and the mark that it rang are one transaction: a notice that cannot be written leaves the open unannounced,
// for the next read or attempt to ring, and never fails the read or the delivery (the invoice notices' guard).
internal static class ExchangeInvoiceResendNotices
{
    // Saves the note with what else the caller holds, then rings or closes. invoiceId: the invoice of the re-send; null (nothing was
    // queued): the order's newest issued sale invoice. result: the failed attempt's, for a job that may try again by itself: a failure
    // it still retries is no news yet (InvoiceProblemNoticePolicy) and rings with the last attempt's.
    internal static async Task SaveAsync(AppDbContext db, ReturnClaim claim, CancellationToken cancellationToken, Guid? invoiceId = null, JobExecutionResult? result = null)
    {
        var note = await HepsiburadaExchangeInvoiceResend.FindNoteAsync(db, claim, cancellationToken);
        var ring = note is { Kind: OperationalIssueKinds.InvoiceResendFailed } && note.Status != IssueStatus.Resolved && note.NotifiedOpenCount < note.OpenCount
            && !await RetriedByItselfAsync(db, claim, result, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (ring) await InvoiceProblemNotices.GuardedAsync(db, () => RingAsync(db, claim, invoiceId, note!));
        else if (note is { Status: IssueStatus.Resolved } or { Kind: null }) await InvoiceProblemNotices.GuardedAsync(db, () => CloseAsync(db, claim, note.Code));
    }

    private static async Task RingAsync(AppDbContext db, ReturnClaim claim, Guid? invoiceId, OperationalIssue note)
    {
        // Inside a caller's transaction the guard's savepoint holds the two together.
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(CancellationToken.None) : null;
        try
        {
            if (!await RaiseAsync(db, claim, invoiceId, note.Code)) return;
            note.NotifiedOpenCount = note.OpenCount;
            await db.SaveChangesAsync(CancellationToken.None);
            if (transaction is not null) await transaction.CommitAsync(CancellationToken.None);
        }
        catch
        {
            // Read again by whoever needs it: neither the mark nor its row version stood.
            db.Entry(note).State = EntityState.Detached;
            throw;
        }
    }

    // As the lease's own completion decides it (JobLeaseService.CompleteAsync): a retry, unless the attempts are used up.
    private static async Task<bool> RetriedByItselfAsync(AppDbContext db, ReturnClaim claim, JobExecutionResult? result, CancellationToken cancellationToken)
    {
        if (result is not { Kind: JobCompletionKind.Retry }) return false;
        if (result.RefundAttempt) return true;
        var jobKey = ExchangeInvoiceResendPolicy.JobKey(claim.Id);
        return await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == claim.TenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
            && job.JobDedupKey == jobKey && job.AttemptCount < job.MaxAttempts, cancellationToken);
    }

    // False: there is no invoice or order to name, so nothing rang.
    private static async Task<bool> RaiseAsync(AppDbContext db, ReturnClaim claim, Guid? invoiceId, string code)
    {
        invoiceId ??= await db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == claim.TenantId && invoice.OrderId == claim.OrderId && invoice.SequencePurpose == "SALE" && invoice.InvoiceNumber != null)
            .OrderByDescending(invoice => invoice.CreatedAt).ThenByDescending(invoice => invoice.Id)
            .Select(invoice => (Guid?)invoice.Id)
            .FirstOrDefaultAsync(CancellationToken.None);
        if (invoiceId is not { } id) return false;
        var (title, message, severity) = (ExchangeInvoiceResendNoticeTexts.Title(code), ExchangeInvoiceResendNoticeTexts.Message(code), ExchangeInvoiceResendNoticeTexts.Severity(code));
        if (await CardAsync(db, claim, id, title, message, severity, code) is not { } card) return false;
        await ServerNotices.RaiseNumberedAsync(db, new ServerNotices.Notice(claim.TenantId, card.Stem, severity, "INVOICE", title, message, card.Href,
            InvoiceProblemNoticePolicy.ActionLabel, card.PlatformCode, card.StoreName, 1, card.Payload, card.Now), InvoiceProblemNoticePolicy.OpenSeverities, CancellationToken.None);
        return true;
    }

    // Every open notice of the claim, whichever invoice it was raised for.
    private static async Task CloseAsync(AppDbContext db, ReturnClaim claim, string code)
    {
        var open = InvoiceProblemNoticePolicy.OpenSeverities.ToArray();
        var claimPart = ExchangeInvoiceResendNoticeTexts.ClaimPart(claim.Id);
        var keys = await db.PanelNotifications.AsNoTracking()
            .Where(notice => notice.TenantId == claim.TenantId && notice.UserId == null && notice.ClientKey.StartsWith(InvoiceProblemNoticePolicy.KeyPrefix)
                && notice.ClientKey.Contains(claimPart) && open.Contains(notice.Severity))
            .Select(notice => notice.ClientKey)
            .ToListAsync(CancellationToken.None);
        var closing = ExchangeInvoiceResendNoticeTexts.Closing(code);
        foreach (var key in keys)
        {
            if (!Guid.TryParseExact(key[InvoiceProblemNoticePolicy.KeyPrefix.Length..].Split(':')[0], "N", out var invoiceId)) continue;
            if (await CardAsync(db, claim, invoiceId, closing.Title, closing.Text, closing.Severity, null) is not { } card) continue;
            await ServerNotices.SettleNumberedAsync(db, claim.TenantId, card.Stem, open, closing.Severity, closing.Title, closing.Text, card.Payload, card.Now, CancellationToken.None);
        }
    }

    private sealed record Card(string Stem, string Href, string? PlatformCode, string? StoreName, string? Payload, DateTimeOffset Now);

    private static async Task<Card?> CardAsync(AppDbContext db, ReturnClaim claim, Guid invoiceId, string title, string message, string severity, string? code)
    {
        if (await InvoiceProblemNotices.SubjectAsync(db, claim.TenantId, claim.OrderId) is not { } subject) return null;
        var now = subject.Now.ToUniversalTime();
        var platformCode = subject.PlatformCode?.Trim().ToUpperInvariant();
        var storeName = ServerNotices.Clip(subject.DisplayName, ServerNotices.StoreNameLength);
        var orderNumber = subject.OrderNumber.Trim();
        var href = InvoiceProblemNoticePolicy.Href(orderNumber);
        var stem = ExchangeInvoiceResendNoticeTexts.KeyStem(invoiceId, claim.Id);
        var payload = InvoiceProblemNotices.Payload(stem, message, severity.ToLowerInvariant(), now, title, href, platformCode, storeName,
            new InvoiceProblemNotices.NoticeSubject("invoice", invoiceId.ToString("D"), $"#{orderNumber}", href), code);
        return new Card(stem, href, platformCode, storeName, payload, now);
    }
}
