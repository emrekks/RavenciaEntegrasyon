using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The owner's three statements about an issued or lost invoice: he saw it on the marketplace, he cancelled it in the provider
// portal, the portal shows no invoice for a submission whose answer was lost.
internal sealed class InvoiceOwnerStatements(AppDbContext db, TimeProvider timeProvider, IInvoiceProviderPort invoiceProvider, InvoiceJobCommands jobCommands)
{
    // The operator saw this invoice on the platform's own seller panel; the platform cannot report which invoice a package holds, so this is the proof.
    public async Task<ServiceResult<bool>> ConfirmMarketplaceDeliveredAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.Where(item => item.TenantId == tenantId && item.OrderId == orderId && item.SequencePurpose == "SALE" && item.OriginalInvoiceId == null)
            .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (invoice is null) return InvoicingResults.NotFound<bool>();
        if (invoice.Status is not (InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.ManualReview) || string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
            return ServiceResult<bool>.Fail("INVOICE_STATE_INVALID", "Bu fatura için platform teslimi doğrulanamaz; fatura sağlayıcıda kabul edilmiş ve numaralı olmalıdır.", 409);
        var needle = invoice.Id.ToString();
        // A delivery job of the invoice that only waits does not hold the owner's confirmation back: it is closed with it
        // (InvoiceDeliveryJobHygiene). A running job, or any other job of the invoice still open, does.
        var deliveryPrefix = InvoiceDeliveryJobHygiene.KeyPrefix(invoice.Id);
        if (await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.PayloadJson.Contains(needle)
            && (job.Status == JobStatus.Leased
                || (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled)
                    && !(job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.JobDedupKey.StartsWith(deliveryPrefix))), cancellationToken))
            return ServiceResult<bool>.Fail("INVOICE_JOB_STILL_RUNNING", "Bu fatura için işlem hâlâ sürüyor. Birkaç dakika bekleyip tekrar deneyin.", 409);
        var packages = await db.ShipmentPackages.Where(item => item.TenantId == tenantId && (invoice.PackageId == null
                ? item.OrderId == invoice.OrderId && item.Status != ShipmentPackageStatus.Cancelled
                : item.Id == invoice.PackageId.Value)).ToListAsync(cancellationToken);
        if (packages.Count == 0) return ServiceResult<bool>.Fail("INVOICE_PACKAGE_NOT_ELIGIBLE", "Faturaya bağlı etkin paket bulunamadı.", 409);
        var now = timeProvider.GetUtcNow();
        foreach (var package in packages)
        {
            var state = await db.MarketplaceDeliveryStates.SingleOrDefaultAsync(item => item.TenantId == tenantId && item.InvoiceId == invoice.Id && item.PackageId == package.Id, cancellationToken);
            if (state is null)
            {
                state = new MarketplaceDeliveryState
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    InvoiceId = invoice.Id,
                    ConnectionId = package.ConnectionId,
                    PackageId = package.Id,
                    ExternalIdempotencyKey = $"operator-confirmed:{invoice.Id:N}:{package.Id:N}",
                    RequestHash = InvoiceBillingRules.Hash($"operator-confirmed:{invoice.Id:N}:{package.Id:N}:{invoice.InvoiceNumber}"),
                    DeliveryType = "LINK",
                    Status = "UNKNOWN",
                    ExternalReference = package.ExternalPackageId,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Version = 1
                };
                db.MarketplaceDeliveryStates.Add(state);
            }
            var sequence = state.AttemptNumber + 1;
            db.MarketplaceDeliveries.Add(new MarketplaceDelivery
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                InvoiceId = invoice.Id,
                ConnectionId = state.ConnectionId,
                PackageId = package.Id,
                AttemptNumber = sequence,
                IdempotencyKey = $"delivery-operator-confirmed:{state.Id:N}:{sequence}",
                ExternalIdempotencyKey = state.ExternalIdempotencyKey,
                RequestHash = state.RequestHash,
                DeliveryType = state.DeliveryType,
                Status = "CONFIRMED",
                ExternalReference = package.ExternalPackageId,
                CreatedAt = now,
                CompletedAt = now
            });
            state.AttemptNumber = sequence;
            state.Status = "CONFIRMED";
            state.ErrorCode = null;
            state.ExternalReference = package.ExternalPackageId;
            state.UpdatedAt = now;
            state.CompletedAt = now;
            state.BumpVersion();
            // A hand-set "Fatura Bekliyor" (a package reopened after a cancelled invoice) is answered by this invoice.
            if (string.Equals(package.ManualInvoiceStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
            {
                package.ManualInvoiceStatus = null;
                package.UpdatedAt = now;
                package.BumpVersion();
            }
        }
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.Completed, null);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            Action = "INVOICE_MARKETPLACE_DELIVERY_OPERATOR_CONFIRMED",
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = $"operator-saw-invoice-on-platform:{invoice.InvoiceNumber}",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        // The invoice's delivery jobs that wait or stopped have nothing left to do once the owner confirmed the delivery.
        await InvoiceDeliveryJobHygiene.CloseWaitingJobsAsync(db, tenantId, invoice.Id, now, cancellationToken, ownerConfirmed: true);
        return ServiceResult<bool>.Ok(true);
    }

    // The operator cancelled the issued invoice in the provider portal. The record is kept for audit but leaves the sale slot, so a new invoice can be issued.
    public async Task<ServiceResult<bool>> ReplaceCancelledInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.Where(item => item.TenantId == tenantId && item.OrderId == orderId && item.SequencePurpose == "SALE" && item.OriginalInvoiceId == null)
            .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (invoice is null) return InvoicingResults.NotFound<bool>();
        // E-Faturam 105: a commercial invoice the buyer rejected is never read as cancelled (only an e-Archive is cancelled on
        // the portal): refused before any provider read.
        if (InvoiceProblemNoticePolicy.IsBuyerRejected(invoice.Status, invoice.LastErrorCode)) return InvoicingResults.BuyerRejected<bool>();
        if (invoice.Status is InvoiceStatus.Draft or InvoiceStatus.Validating or InvoiceStatus.Ready or InvoiceStatus.Submitting or InvoiceStatus.CancellationPending)
            return ServiceResult<bool>.Fail("INVOICE_STATE_INVALID", "Bu faturanın gönderimi tamamlanmadı; önce sonucunu netleştirin.", 409);
        if (string.IsNullOrWhiteSpace(invoice.ExternalReference) && string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
            return ServiceResult<bool>.Fail("INVOICE_NOT_ISSUED", "Bu fatura sağlayıcıda oluşturulmamış; yeniden gönderim işlemini kullanın.", 409);
        var needle = invoice.Id.ToString();
        var now = timeProvider.GetUtcNow();
        var activeJob = await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.PayloadJson.Contains(needle)
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled), cancellationToken);
        if (activeJob) return ServiceResult<bool>.Fail("INVOICE_JOB_STILL_RUNNING", "Bu fatura için işlem hâlâ sürüyor. Birkaç dakika bekleyip tekrar deneyin.", 409);
        // Freeing the order's fiscal slot on the operator's word alone could issue a second invoice for goods
        // whose first invoice is still valid: when the provider can be asked, it must report the cancellation.
        // B14A-05: an invoice the provider refused (Rejected) is replaced only on a fresh read of a document error (29) or
        // a faulty document (405) (providerRejected), or of a cancellation as before; anything else is refused.
        var wasRejected = invoice.Status == InvoiceStatus.Rejected;
        var (refusal, providerRejected) = await VerifyProviderCancellationAsync(invoice, correlationId, now, cancellationToken);
        if (refusal is not null) return refusal;
        invoice.SequencePurpose = "REPLACED";
        invoice.IdempotencyKey = $"replaced:{invoice.Id:N}";
        invoice.OrderFiscalGuarded = false;
        // A refused invoice keeps its status and the provider's code (REMOTE_STATUS_29 / _405): it was never a valid
        // document, so it is not recorded as cancelled.
        if (!providerRejected)
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.Cancelled, "OPERATOR_CONFIRMED_CANCELLED_AT_PROVIDER");
        }
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        db.AuditLogs.Add(providerRejected
            ? new AuditLog
            {
                TenantId = tenantId,
                Action = InvoiceProviderRejectionPolicy.ReplacedAuditAction,
                TargetType = "Invoice",
                TargetId = invoice.Id.ToString("D"),
                Reason = $"provider-rejected:{invoice.LastErrorCode}:{invoice.InvoiceNumber}",
                CorrelationId = correlationId,
                CreatedAt = now
            }
            : new AuditLog
            {
                TenantId = tenantId,
                Action = "INVOICE_REPLACED_AFTER_PROVIDER_CANCELLATION",
                TargetType = "Invoice",
                TargetId = invoice.Id.ToString("D"),
                Reason = $"operator-cancelled-in-provider-portal:{invoice.InvoiceNumber}",
                CorrelationId = correlationId,
                CreatedAt = now
            });
        await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        // Its delivery jobs stopped for review, blocked or dead have nothing left to do.
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsAfterCancellationAsync(db, tenantId, invoice.Id, invoice.Status, now, correlationId, cancellationToken);
        // A refused invoice's "could not be issued" notice: the record left the sale slot, so no later save of it closes the
        // notice (InvoiceProblemNotices watches sale invoices only); it is closed here.
        if (wasRejected)
            await InvoiceProblemNotices.RecordAsync(db, [new InvoiceProblemNotices.Change(tenantId, invoice.Id, invoice.OrderId, null, default, null, null,
                [(InvoiceProblemNoticePolicy.State.CreationRefused, new InvoiceProblemNoticePolicy.Closing("Yeni Fatura Kesimi Açıldı",
                    providerRejected
                        ? "E-Faturam faturayı hatalı bildirdi, geçerli bir belge oluşmadı; kayıt kapatıldı ve sipariş için yeni fatura kesilebilir."
                        : "Fatura E-Faturam'da iptal görünüyor; kayıt kapatıldı ve sipariş için yeni fatura kesilebilir.", PanelNotificationSeverities.Info))])]);
        return ServiceResult<bool>.Ok(true);
    }

    // Refusal: why the record stays. ProviderRejected: the read found a refused invoice's document faulty (B14A-05), so it
    // is set aside as refused, not as cancelled.
    private async Task<(ServiceResult<bool>? Refusal, bool ProviderRejected)> VerifyProviderCancellationAsync(Invoice invoice, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (invoice.Status == InvoiceStatus.Cancelled) return (null, false);
        var remoteId = !string.IsNullOrWhiteSpace(invoice.ExternalReference) ? invoice.ExternalReference : invoice.EttnUuid;
        // A refused invoice is replaced only on the provider's own word: without an identifier to read it by, never.
        if (string.IsNullOrWhiteSpace(remoteId) && invoice.Status == InvoiceStatus.Rejected)
            return (ServiceResult<bool>.Fail("INVOICE_PROVIDER_STATUS_UNAVAILABLE", "Faturanın sağlayıcı kimliği yok; reddedildiği E-Faturam'dan doğrulanamadığı için kayıt değiştirilmedi.", 409), false);
        // Without any provider identifier the existing operator confirmation is all there is.
        if (string.IsNullOrWhiteSpace(remoteId)) return (null, false);
        if (!await jobCommands.ReadGate(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken))
            return (ServiceResult<bool>.Fail("INVOICE_PROVIDER_STATUS_UNAVAILABLE", "Fatura sağlayıcısı bağlantısı durum sorgusuna uygun değil; iptal doğrulanamadığı için kayıt değiştirilmedi.", 409), false);
        var remote = await invoiceProvider.QueryStatusAsync(
            new AdapterContext(invoice.TenantId, invoice.ProviderConnectionId, correlationId, $"replace-cancelled-check:{invoice.Id:N}", now.AddMinutes(1)),
            new ExternalInvoiceReference(remoteId, invoice.EttnUuid, invoice.InvoiceType), cancellationToken);
        if (!remote.IsSuccess)
            return (ServiceResult<bool>.Fail("INVOICE_PROVIDER_STATUS_UNAVAILABLE", $"Faturanın sağlayıcıdaki durumu okunamadı ({remote.Error!.Code}); iptal doğrulanamadığı için kayıt değiştirilmedi.", 409), false);
        if (string.Equals(remote.Value!.CanonicalStatus, "CANCELLED", StringComparison.Ordinal)) return (null, false);
        if (invoice.Status == InvoiceStatus.Rejected)
        {
            if (InvoiceProviderRejectionPolicy.AllowsReissue(remote.Value.CanonicalStatus, remote.Value.RawStatus, remote.Value.GibStatus, invoice.InvoiceType))
                return (null, true);
            // B14A-05 (second review): the order's one refused invoice reads as accepted now (this record is still the
            // order's sale invoice, so it is the only one): no new invoice, and a status read is queued that takes it on
            // the accepted path (Reconcile), never silently left refused.
            if (string.Equals(remote.Value.CanonicalStatus, "ACCEPTED", StringComparison.Ordinal))
            {
                await jobCommands.AddJob(invoice, InvoicingJobTypes.InvoiceReconcile, $"rejected-read-accepted:{now:yyyyMMddHHmmss}", correlationId, cancellationToken);
                return (ServiceResult<bool>.Fail(InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode, InvoiceProviderRejectionPolicy.NowAcceptedRefusal, 409), false);
            }
            return (ServiceResult<bool>.Fail(InvoiceProviderRejectionPolicy.NotReissuableCode,
                InvoiceProviderRejectionPolicy.NotReissuableMessage(remote.Value.RawStatus, remote.Value.GibStatus, invoice.InvoiceType), 409), false);
        }
        return (ServiceResult<bool>.Fail("INVOICE_NOT_CANCELLED_AT_PROVIDER", "E-Faturam bu faturayı iptal edilmiş göstermiyor. Portalda iptal tamamlanmadan yeni fatura kesilemez.", 409), false);
    }

    // The audit reason of a statement given after a portal search by the order number.
    internal const string SearchedByOrderNumberReason = "operator-searched-provider-portal-by-order-number";
    internal const string NoRemoteInvoiceAuditAction = "EFATURAM_NO_REMOTE_INVOICE_CONFIRMED";

    // The operator checked the provider portal and saw no invoice for a submission whose result was lost; only then may it be sent
    // again, or, when the order's receiver or amounts changed since, be drafted anew with them on the owner's next approval
    // (InvoiceWorkspaceConfirmedIssue). Only this request writes the statement: no job, retry or scan does.
    public async Task<ServiceResult<bool>> ConfirmNoRemoteInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken, bool searchedByOrderNumber = false, Guid? actorUserId = null)
    {
        var invoice = await db.Invoices.Where(item => item.TenantId == tenantId && item.OrderId == orderId && item.SequencePurpose == "SALE")
            .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (invoice is null) return InvoicingResults.NotFound<bool>();
        // E-Faturam holds a commercial invoice the buyer rejected (105): "no invoice at the provider" is false there.
        if (InvoiceProblemNoticePolicy.IsBuyerRejected(invoice.Status, invoice.LastErrorCode)) return InvoicingResults.BuyerRejected<bool>();
        var attempts = await db.InvoiceSubmissionAttempts.Where(item => item.TenantId == tenantId && item.InvoiceId == invoice.Id).ToListAsync(cancellationToken);
        // Refused for lack of credit: the documentation does not say that nothing was created, so it is an uncertain send too, as any refusal
        // after an uncertain send is (InvoiceBillingRules.MayHaveIssued); without the statement it could never take the order's new content (owner, 23 Dec 2026).
        if (invoice.Status is not (InvoiceStatus.Submitting or InvoiceStatus.UnknownResult or InvoiceStatus.ManualReview)
            && !(invoice.Status == InvoiceStatus.Rejected && (invoice.LastErrorCode == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode || attempts.Any(InvoiceBillingRules.AttemptMayHaveIssued))))
            return ServiceResult<bool>.Fail("INVOICE_STATE_INVALID", "Bu faturanın gönderim sonucu belirsiz değil; yeniden gönderim açılamaz.", 409);
        if (!string.IsNullOrWhiteSpace(invoice.ExternalReference) || !string.IsNullOrWhiteSpace(invoice.EttnUuid) || !string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
            return ServiceResult<bool>.Fail("INVOICE_REMOTE_REFERENCE_EXISTS", "Faturanın sağlayıcıda kaydı var; yeniden gönderilemez. Durumu uzlaştırın.", 409);
        if (attempts.Any(item => item.Outcome == "SUCCEEDED"))
            return ServiceResult<bool>.Fail("INVOICE_REMOTE_REFERENCE_EXISTS", "Bu fatura için başarılı bir gönderim kaydı var; yeniden gönderilemez.", 409);
        // E-Faturam took the request (2xx) and only its answer was lost: the invoice may exist, so its result is awaited.
        if (invoice.LastErrorCode == InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode || attempts.Any(item => item.ErrorCode == InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode))
            return ServiceResult<bool>.Fail("INVOICE_PROVIDER_ANSWER_AWAITED", "E-Faturam bu fatura isteğini kabul etti ancak yanıtı okunamadı; fatura oluşmuş olabilir. Sonuç E-Faturam'dan okunana kadar yeniden gönderim açılamaz.", 409);
        // D-2: where the provider keeps its own reference, a lost answer cannot be read back by our UUID; the resend opens
        // only on the operator's statement that the portal shows no invoice for the order number.
        if (!searchedByOrderNumber
            && (invoice.LastErrorCode == InvoiceProviderIdentityPolicy.UuidNotHonouredCode
                || await InvoiceBillingRules.ProviderKeepsOwnIdAsync(db, tenantId, invoice.ProviderConnectionId, cancellationToken)))
        {
            var orderNumber = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && order.Id == orderId).Select(order => order.OrderNumber).SingleOrDefaultAsync(cancellationToken) ?? "bu";
            return ServiceResult<bool>.Fail(InvoiceProviderIdentityPolicy.OrderNumberSearchRequiredCode, InvoiceProviderIdentityPolicy.OrderNumberSearchRequiredMessage(orderNumber), 409);
        }
        var now = timeProvider.GetUtcNow();
        var needle = invoice.Id.ToString();
        var activeJob = await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.PayloadJson.Contains(needle)
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled), cancellationToken);
        if (activeJob || invoice.UpdatedAt > now.AddMinutes(-2))
            return ServiceResult<bool>.Fail("INVOICE_SUBMISSION_STILL_RUNNING", "Bu fatura için işlem hâlâ sürüyor olabilir. Birkaç dakika bekleyip tekrar deneyin.", 409);
        foreach (var attempt in attempts.Where(item => item.Outcome == "STARTED"))
        {
            attempt.Outcome = "FAILED";
            attempt.ErrorCode = InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode;
            attempt.CompletedAt = now;
        }
        // B14A-06: the owner states the portal shows no invoice under the UUID. A stamp of an earlier day goes (whether or
        // not the send already stopped for it), and the next send is dated when it is sent. Should an earlier attempt have
        // issued it after all, the read that then finds it holds the invoice for the owner (IssueDateUnverifiedCode).
        if (invoice.IssuedAt is { } stamp && InvoiceIssueDatePolicy.IsEarlierDay(stamp, now)) invoice.IssuedAt = null;
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = NoRemoteInvoiceAuditAction,
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = searchedByOrderNumber ? SearchedByOrderNumberReason
            : "operator-checked-provider-portal",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<bool>.Ok(true);
    }
}
