using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The second half of one package's delivery (MarketplaceInvoiceDelivery.DeliverSinglePackage): the read of the marketplace right
// before the write, the link and the body, the STARTED record, the send and what it ended in. It WRITES to the marketplace. Moved
// out of InvoicingJobProcessor unchanged (slice I-f); DI builds it (AddInvoicingJobClasses) on the scope's context, marketplace
// port and clock. A delivery that stops throws a JobProcessingException with its result.
internal sealed class InvoiceDeliverySend(AppDbContext db, IInvoiceMarketplacePort marketplace, TimeProvider timeProvider, InvoiceDeliveryConfirmation confirmation)
{
    // In order: the read of the marketplace right before the write and what it shows, the link and the body, the delivery's identity and the
    // environments, the STARTED record, the send and its answer.
    internal async Task<bool> ReadAndSend(PackageDelivery run, CancellationToken cancellationToken)
    {
        await RefuseManuallyUploadedInvoice(run, cancellationToken);
        var beforeDelivery = await ReadMarketplaceBeforeDelivery(run, cancellationToken);
        if (await JudgeMarketplaceBeforeDelivery(run, beforeDelivery, cancellationToken) is { Stops: true } judged) return judged.Answer;
        if (await CheckLinkToSend(run, cancellationToken) is { Stops: true } unsent) return unsent.Answer;
        await BuildDeliveryPayload(run, cancellationToken);
        await AdoptDeliveryIdentity(run, cancellationToken);
        await CheckDeliveryEnvironments(run, cancellationToken);
        await StartDeliveryRecord(run, cancellationToken);
        await CheckInvoiceStillDeliverable(run, cancellationToken);
        var result = await SendDeliveryLink(run, cancellationToken);
        await CheckInvoiceAfterSend(run, result, cancellationToken);
        await SettleSendFailure(run, result, cancellationToken);
        return await RecordSubmittedDelivery(run, result, cancellationToken);
    }

    // A package the seller marked as holding an uploaded invoice gets no link.
    private async Task RefuseManuallyUploadedInvoice(PackageDelivery run, CancellationToken cancellationToken)
    {
        var invoice = run.Invoice;
        var package = run.Package;
        // A package the seller marked as holding an uploaded invoice gets no link: on Pazarama a new link replaces the
        // seller's own upload, and no marketplace read can tell that the order already holds one.
        if (MarketplaceInvoiceStatePolicy.IsManuallyUploaded(package.ManualInvoiceStatus))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "PLATFORM_INVOICE_ALREADY_PRESENT");
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!,
                "Sipariş fatura yüklendi olarak işaretlenmiş. Üzerine yazılmadı ve yeni belge gönderilmedi."));
        }
    }

    // The read of the marketplace right before the write; a failed read stops the delivery with its reason.
    private async Task<AdapterResult<InvoiceDeliveryStatus>> ReadMarketplaceBeforeDelivery(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        // Each delivery is gated by a fresh read immediately before the write.
        // A previous precheck (including the one before fiscal submission) is
        // not sufficient because the marketplace may have changed meanwhile.
        var beforeDelivery = await marketplace.QueryDeliveryAsync(
            Context(tenantId, package.ConnectionId, correlationId, $"delivery-precheck:{invoice.Id:N}:{package.Id:N}", IntegrationOperation.Automatic),
            new(package.ExternalPackageId, order?.OrderNumber, InvoiceJobReadRules.ShopifyOrderGid(order?.ExternalOrderId), Lookup: InvoiceJobReadRules.LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
            cancellationToken);
        if (!beforeDelivery.IsSuccess)
        {
            // Hepsiburada left the invoice information out on some lines of the order: whether the package already holds
            // an invoice is unknown, so no link is sent and the invoice waits for the owner with the reason.
            if (beforeDelivery.Error!.Code == HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode)
            {
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode, HepsiburadaInvoiceInfoPolicy.Message));
            }
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, "MARKETPLACE_INVOICE_PRECHECK_FAILED");
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(beforeDelivery.Error!);
        }
        return beforeDelivery;
    }

    // What the read says: an invoice shown (this one: confirmed; another one or no clear status: review) or an explicit "not invoiced", which lets the delivery go on.
    private async Task<StageOutcome<bool>> JudgeMarketplaceBeforeDelivery(PackageDelivery run, AdapterResult<InvoiceDeliveryStatus> beforeDelivery, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var package = run.Package;
        var platformCode = run.PlatformCode;
        var state = run.State;
        var permanentUrl = run.PermanentUrl;
        var latestMarketplaceInvoice = beforeDelivery.Value!;
        var observedAt = timeProvider.GetUtcNow();
        var unverified = MarketplaceInvoiceStatePolicy.IsUnverified(latestMarketplaceInvoice.RawStatus);
        // The seller reopened the package after a cancelled invoice (n11, Pazarama, PTT AVM): the invoice it shows is
        // that cancelled one's link, which this delivery replaces.
        var reopened = MarketplaceInvoiceReopen.Overrides(package, await MarketplaceInvoiceReopen.ReopenedPackageIdsAsync(db, tenantId, [package.Id], cancellationToken));
        if (unverified)
        {
            // n11 / PTT AVM cannot show a seller-panel invoice: the package keeps its state, and a link is sent only
            // while nothing local (an observed invoice or a hand-set "uploaded") says the order already holds one.
            if (MarketplaceInvoiceStatePolicy.UnverifiedReadShowsInvoice(package.MarketplaceInvoiceStatus, package.ManualInvoiceStatus) && !reopened)
            {
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "PLATFORM_INVOICE_ALREADY_PRESENT");
                invoice.UpdatedAt = observedAt;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!,
                    "Siparişte pazaryeri faturası var veya fatura yüklendi olarak işaretlenmiş. Üzerine yazılmadı ve yeni belge gönderilmedi."));
            }
        }
        else
        {
            var explicitlyNotInvoiced = MarketplaceInvoiceStatePolicy.FromRemote(
                latestMarketplaceInvoice.RawStatus,
                invoiceNumber: latestMarketplaceInvoice.VerifiedInvoiceNumber,
                invoiceUrl: latestMarketplaceInvoice.VerifiedInvoiceLink) == MarketplaceInvoiceStatus.NotInvoiced;
            package.MarketplaceInvoiceRawStatus = latestMarketplaceInvoice.RawStatus;
            package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatePolicy.FromRemote(
                latestMarketplaceInvoice.RawStatus,
                invoiceNumber: latestMarketplaceInvoice.VerifiedInvoiceNumber,
                invoiceUrl: latestMarketplaceInvoice.VerifiedInvoiceLink);
            var latestReferences = explicitlyNotInvoiced
                ? (InvoiceNumber: (string?)null, InvoiceUrl: (string?)null)
                : MarketplaceInvoiceStatePolicy.MergeReferences(
                    package.MarketplaceInvoiceNumber,
                    package.MarketplaceInvoiceUrl,
                    latestMarketplaceInvoice.VerifiedInvoiceNumber,
                    latestMarketplaceInvoice.VerifiedInvoiceLink,
                    latestMarketplaceInvoice.ReferencesAreAuthoritative);
            MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                db, package, latestReferences.InvoiceNumber, latestReferences.InvoiceUrl, observedAt, "DELIVERY_PRECHECK");
            package.MarketplaceInvoiceNumber = latestReferences.InvoiceNumber;
            package.MarketplaceInvoiceUrl = latestReferences.InvoiceUrl;
            package.MarketplaceInvoiceObservedAt = observedAt;
            package.UpdatedAt = observedAt;
            package.BumpVersion();

            if (!explicitlyNotInvoiced)
            {
                // Any link the panel stored for this invoice is its own: E-Faturam's URL or the panel link, whichever
                // an earlier delivery (or the seller) put there.
                if (InvoiceJobReadRules.HasExactDeliveryProof(latestMarketplaceInvoice, invoice.InvoiceNumber, await InvoiceDeliveredLinks.OwnAsync(db, tenantId, invoice.Id, cancellationToken)))
                {
                    state ??= new MarketplaceDeliveryState
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        InvoiceId = invoice.Id,
                        ConnectionId = package.ConnectionId,
                        PackageId = package.Id,
                        AttemptNumber = 0,
                        ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{package.Id:N}",
                        RequestHash = InvoiceJobReadRules.Hash($"remote-proof:{invoice.Id:N}:{package.Id:N}:{invoice.InvoiceNumber}:{permanentUrl}"),
                        DeliveryType = "LINK",
                        Status = "UNKNOWN",
                        ExternalReference = package.ExternalPackageId,
                        CreatedAt = observedAt,
                        UpdatedAt = observedAt,
                        Version = 1
                    };
                    if (db.Entry(state).State == EntityState.Detached) db.MarketplaceDeliveryStates.Add(state);
                    AppendDeliveryHistory(state, "CONFIRMED", latestMarketplaceInvoice.ExternalReference, null, observedAt);
                    await confirmation.SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, observedAt);
                    await db.SaveChangesAsync(cancellationToken);
                    return StageOutcome.Stop(true);
                }

                var presentButDifferent = package.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received;
                // The invoice shown is the cancelled one's link on a reopened package. PTT AVM's read (IsInvoice per line)
                // cannot tell a second link from the first and its answer to one is not documented, so the seller puts
                // the new link in place in the seller panel; nothing is sent.
                if (reopened && presentButDifferent && !MarketplaceInvoiceReopenPolicy.ApiReplacesLink(platformCode))
                {
                    InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, MarketplaceInvoiceReopenPolicy.PttAvmManualReplacementCode);
                    invoice.UpdatedAt = observedAt;
                    invoice.BumpVersion();
                    await db.SaveChangesAsync(cancellationToken);
                    throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!, MarketplaceInvoiceReopenPolicy.PttAvmManualReplacementMessage));
                }
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, presentButDifferent ? "PLATFORM_INVOICE_ALREADY_PRESENT" : "PLATFORM_INVOICE_STATUS_NOT_CLEAR");
                invoice.UpdatedAt = observedAt;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!,
                    presentButDifferent
                        ? "Pazaryerinde mevcut fatura veya farklı bir belge bulundu. Üzerine yazılmadı ve yeni belge gönderilmedi."
                        : "Pazaryeri açık bir 'fatura yok' cevabı vermedi. Güvenli iletim için işlem durduruldu."));
            }
        }
        run.State = state;
        return StageOutcome.Continue();
    }

    // The saved package read, E-Faturam's URL missing or unusable (nothing is sent, the panel link is not put in its place) and the https link itself.
    private async Task<StageOutcome<bool>> CheckLinkToSend(PackageDelivery run, CancellationToken cancellationToken)
    {
        var invoice = run.Invoice;
        var platformCode = run.PlatformCode;
        var permanentUrl = run.PermanentUrl;
        var providerLinkChosen = run.ProviderLinkChosen;
        await db.SaveChangesAsync(cancellationToken);

        // E-Faturam's URL missing or unusable: nothing is sent and the panel link is not put in its place. The invoice
        // shows why and the owner's Tekrar Gönder (or the Panel setting) sends it again.
        if (providerLinkChosen && MarketplaceInvoiceLinkPolicy.ProviderLinkRejection(platformCode, permanentUrl) is { } rejection)
        {
            if (InvoiceDeliveryGuardPolicy.BackgroundMayMove(invoice.Status, InvoiceStatus.MarketplaceFailed)) InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.MarketplaceFailed);
            InvoiceStatusTransition.SetErrorCode(invoice, rejection.Code);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(rejection.Code, rejection.Message));
        }
        if (string.IsNullOrWhiteSpace(permanentUrl) || !Uri.TryCreate(permanentUrl, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps) return StageOutcome.Stop(false);
        run.Link = link;
        return StageOutcome.Continue();
    }

    // The body the marketplace gets: the package, the link, the invoice's number and date and what each marketplace attaches the link to.
    private async Task BuildDeliveryPayload(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        var platformCode = run.PlatformCode;
        var permanentDocument = run.PermanentDocument;
        var link = run.Link;
        var deliveryPayload = new Dictionary<string, object?>
        {
            ["shipmentPackageId"] = package.ExternalPackageId,
            ["invoiceLink"] = link.AbsoluteUri,
            ["invoiceDateTime"] = invoice.IssuedAt?.ToUnixTimeMilliseconds(),
            ["invoiceNumber"] = invoice.InvoiceNumber,
            ["micro"] = order is not null && InvoiceJobReadRules.NeedsMicroExportInvoiceFields(platformCode, order.StoreFrontCode, order.CustomerSnapshotJson)
        };
        if (string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["arrangementDate"] = invoice.IssuedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            deliveryPayload["contentType"] = permanentDocument?.MimeType;
            deliveryPayload["orderNumber"] = order?.OrderNumber;
        }
        if (string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase))
            deliveryPayload["shopifyOrderId"] = InvoiceJobReadRules.ShopifyOrderGid(order?.ExternalOrderId);
        if (string.Equals(platformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase))
            deliveryPayload["orderNumber"] = order?.OrderNumber;
        // Pazarama attaches the link to the order by its GUID, which the order snapshot keeps.
        if (string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["orderNumber"] = order?.OrderNumber;
            deliveryPayload["pazaramaOrderId"] = InvoiceJobReadRules.PazaramaOrderId(order?.CustomerSnapshotJson);
        }
        // PTT AVM attaches the invoice to order lines: the LineItemId of every line not cancelled.
        if (string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["orderNumber"] = order?.OrderNumber;
            deliveryPayload["lineItemIds"] = await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.OrderId == package.OrderId && x.OrderedQuantity > x.CancelledQuantity)
                .OrderBy(x => x.ExternalLineId)
                .Select(x => x.ExternalLineId)
                .ToListAsync(cancellationToken);
        }
        var payload = JsonSerializer.Serialize(deliveryPayload);
        run.Payload = payload;
    }

    // The delivery is keyed by its identity; a record under another identity stops the delivery in review unless the owner sent it again or the record was revoked.
    private async Task AdoptDeliveryIdentity(PackageDelivery run, CancellationToken cancellationToken)
    {
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var ownerRetryAfterIdentityChange = run.OwnerRetryAfterIdentityChange;
        var package = run.Package;
        var order = run.Order;
        var state = run.State;
        var payload = run.Payload;
        // The delivery is keyed by its identity (invoice, package, invoice number), not by its payload: the latest document
        // link, the customer snapshot and the package's current lines change between attempts of the same delivery, and a
        // payload hash turned every such retry into DELIVERY_RETRY_PAYLOAD_CHANGED.
        var requestHash = InvoiceJobReadRules.Hash(InvoiceMarketplaceRetryPolicy.DeliveryIdentity(invoice.Id, package.ExternalPackageId, invoice.InvoiceNumber));
        if (state is not null && !string.Equals(state.RequestHash, requestHash, StringComparison.Ordinal))
        {
            // A state written before the identity key holds its payload's hash: the same payload is the same delivery.
            var legacySamePayload = string.Equals(state.RequestHash, InvoiceJobReadRules.Hash(payload), StringComparison.Ordinal);
            // REVOKED means a read-back proved the platform does not hold the invoice, so sending again cannot duplicate it.
            var adopt = legacySamePayload
                || state.Status == "REVOKED"
                || ownerRetryAfterIdentityChange
                || state.Status == "FAILED" && oneTimeAuthorization is not null
                    && OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(order?.OrderNumber, invoice.Id);
            if (!adopt)
            {
                // Another invoice number or package is on record for this delivery. Nothing is sent; the invoice shows
                // the stop (it no longer waits silently) and only the owner's "Tekrar Dene" sends it under the new identity.
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged,
                    "Bu paket için daha önce başka bir fatura numarası veya paketle teslim kaydı var; fatura bağlantısı gönderilmedi. Pazaryeri panelinde kontrol edip faturadan Tekrar Dene ile gönderebilirsiniz."));
            }
            state.RequestHash = requestHash;
            state.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }
        run.RequestHash = requestHash;
    }

    // The provider's and the marketplace's environments must match (a STAGE invoice never goes to a PRODUCTION order).
    private async Task CheckDeliveryEnvironments(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var package = run.Package;
        var order = run.Order;
        var environments = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Id == invoice.ProviderConnectionId || connection.Id == package.ConnectionId))
            .Select(connection => new { connection.Id, connection.Environment })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Environment, cancellationToken);
        environments.TryGetValue(invoice.ProviderConnectionId, out var providerEnvironment);
        environments.TryGetValue(package.ConnectionId, out var marketplaceEnvironment);
        if (!InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, marketplaceEnvironment)
            && !(oneTimeAuthorization is not null
                && providerEnvironment == "STAGE" && marketplaceEnvironment == "PRODUCTION"
                && OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(order?.OrderNumber, invoice.Id)))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(
                InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode,
                InvoiceDeliveryEnvironmentPolicy.DescribeMismatch(providerEnvironment, marketplaceEnvironment)));
        }
    }

    // The STARTED record, saved before anything is sent, with the link this delivery sends.
    private async Task StartDeliveryRecord(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var package = run.Package;
        var state = run.State;
        var link = run.Link;
        var requestHash = run.RequestHash;
        var now = timeProvider.GetUtcNow();
        if (state is null)
        {
            state = new MarketplaceDeliveryState
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                InvoiceId = invoice.Id,
                ConnectionId = package.ConnectionId,
                PackageId = package.Id,
                ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{package.Id:N}",
                RequestHash = requestHash,
                DeliveryType = "LINK",
                Status = "STARTED",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.MarketplaceDeliveryStates.Add(state);
        }

        // The link this delivery sends, kept with it: a resend, the confirmation and the Hepsiburada exchange re-send use
        // exactly this link whatever the setting says later.
        state.InvoiceLink = link.AbsoluteUri;
        var stateIsNew = db.Entry(state).State == EntityState.Added;
        var (statusBefore, errorBefore) = (state.Status, state.ErrorCode);
        AppendDeliveryHistory(state, "STARTED", null, null, now);
        await db.SaveChangesAsync(cancellationToken);
        run.State = state;
        run.StateIsNew = stateIsNew;
        run.StatusBefore = statusBefore;
        run.ErrorBefore = errorBefore;
    }

    // The invoice is read again once the STARTED record is saved; a cancellation that began meanwhile stops the send and the record goes back to what it was.
    private async Task CheckInvoiceStillDeliverable(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var state = run.State!;
        var stateIsNew = run.StateIsNew;
        var statusBefore = run.StatusBefore;
        var errorBefore = run.ErrorBefore;
        // Scan 2 Dec 2026, SF-3: the invoice was checked from the row this job loaded at its start. The owner may have
        // asked to cancel it since; the cancellation marks the links to remove from the delivery records it finds. Read
        // after the STARTED record is saved, the invoice either still allows the delivery (and a cancellation from now
        // on finds STARTED and marks it) or no longer does, and nothing is sent: the record goes back to what it was.
        var currentStatus = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == invoice.Id)
            .Select(x => x.Status)
            .SingleAsync(cancellationToken);
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(currentStatus))
        {
            if (stateIsNew) AppendDeliveryHistory(state, "FAILED", null, InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode, timeProvider.GetUtcNow());
            else AppendDeliveryHistory(state, statusBefore, null, errorBefore, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                "Fatura bu iş çalışırken iptal sürecine girdi veya artık gönderilemez; pazaryerine fatura linki gönderilmedi."));
        }
    }

    // The send itself; a timeout, a cancellation or any other exception leaves the record UNKNOWN.
    private async Task<AdapterResult<InvoiceDeliveryResult>> SendDeliveryLink(PackageDelivery run, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var package = run.Package;
        var order = run.Order;
        var state = run.State!;
        var payload = run.Payload;
        AdapterResult<InvoiceDeliveryResult> result;
        try
        {
            var context = Context(tenantId, package.ConnectionId, correlationId, state.ExternalIdempotencyKey,
                oneTimeAuthorization is null ? IntegrationOperation.Automatic : IntegrationOperation.Manual) with
            {
                IsAutomaticInvoiceMarketplaceDelivery = oneTimeAuthorization is null
            };
            if (oneTimeAuthorization is not null)
                context = context with
                {
                    IsOneTimeInvoiceDeliveryAuthorized = true,
                    OneTimeInvoiceDeliveryOrderNumber = oneTimeAuthorization.OrderNumber
                };
            result = await marketplace.DeliverAsync(context, new(package.ExternalPackageId, state.DeliveryType, payload, state.RequestHash, order?.StoreFrontCode), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_TIMEOUT", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_TIMEOUT", "Fatura bağlantısı isteği zaman aşımına uğradı; aynı dış işlem anahtarıyla uzlaştırma yapılmadan yeniden gönderilmedi.", state.ExternalIdempotencyKey));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_CANCELLED", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_RESULT_UNKNOWN", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_RESULT_UNKNOWN", "Fatura bağlantısı sonucu kesinleşmedi; aynı dış işlem körlemesine tekrarlanmadı."));
        }
        return result;
    }

    // The invoice is read once more after the send: a cancellation that began or ended while the link was on its way marks the link for removal.
    private async Task CheckInvoiceAfterSend(PackageDelivery run, AdapterResult<InvoiceDeliveryResult> result, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var invoice = run.Invoice;
        var state = run.State!;
        // Review of 2 Dec 2026 (SF-3): the owner's cancellation may have begun, or even ended, while the link was on its
        // way; its link-removal pass may have looked at the delivery records before this one was saved. The send's outcome
        // is kept on this record alone (the invoice row is the cancellation's now) and, when the cancellation already
        // ended, this record is marked for link removal here, with its notice. A pending one marks it when it ends.
        var statusAfterSend = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == invoice.Id)
            .Select(x => x.Status)
            .SingleAsync(CancellationToken.None);
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(statusAfterSend))
        {
            var refused = !result.IsSuccess && InvoiceDeliveryFailurePolicy.Classify(result.Error!.Class) != InvoiceDeliveryFailureDisposition.Unknown;
            AppendDeliveryHistory(state, result.IsSuccess ? "SUBMITTED" : refused ? "FAILED" : "UNKNOWN", result.Value?.ExternalReference, result.Error?.Code, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            if (statusAfterSend is InvoiceStatus.Cancelled or InvoiceStatus.CancelledLocal && !refused)
            {
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), CancellationToken.None);
                await db.SaveChangesAsync(CancellationToken.None);
            }
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                "Fatura bağlantısı gönderilirken fatura iptal sürecine girdi; bağlantı pazaryerinde kaldıysa kaldırılması için işaretlendi."));
        }
    }

    // A refused or unclear send: uncertain, refused once for the one-time delivery, retryable or final.
    private async Task SettleSendFailure(PackageDelivery run, AdapterResult<InvoiceDeliveryResult> result, CancellationToken cancellationToken)
    {
        var oneTimeAuthorization = run.OneTimeAuthorization;
        var invoice = run.Invoice;
        var platformCode = run.PlatformCode;
        var state = run.State!;
        if (!result.IsSuccess)
        {
            var disposition = InvoiceDeliveryFailurePolicy.Classify(result.Error!.Class);
            if (disposition == InvoiceDeliveryFailureDisposition.Unknown)
            {
                AppendDeliveryHistory(state, "UNKNOWN", result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, result.Error.Code);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(CancellationToken.None);
                if (oneTimeAuthorization is not null)
                    throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_RESULT_UNKNOWN", "Tek seferlik fatura gönderiminin sonucu kesinleşmedi; aynı dış işlem körlemesine tekrarlanmadı.",
                        result.Error.RemoteRequestId ?? state.ExternalIdempotencyKey));
                // n11, Pazarama, PTT AVM: the uncertain delivery goes to the automatic retry schedule (report item 11);
                // the five-minute recovery brings it back to SettleUncertainDeliveryAsync when it is due.
                // With its resends used up or the invoice past the 14-day window, no automatic try follows: the recovery
                // puts the invoice in review (scan 2 Dec 2026, SF-6), and the note says so.
                if (InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(platformCode))
                    throw new JobProcessingException(InvoiceDeliveryAutoRetryPolicy.UncertainResendDue(invoice.DeliveryRetryAttempts, state.UpdatedAt, invoice.IssuedAt ?? invoice.CreatedAt, state.UpdatedAt) ==
                        InvoiceDeliveryAutoRetryPolicy.UncertainResend.Exhausted
                        ? JobExecutionResult.SuccessWithNote(InvoiceDeliveryAutoRetryPolicy.UncertainResendExhaustedCode,
                            "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik deneme hakkı veya süresi bittiği için yeniden gönderilmeyecek, fatura incelemeye alınacak. Pazaryeri panelini kontrol edip Tekrar Gönder ile" +
                                " gönderebilirsiniz.")
                        : JobExecutionResult.SuccessWithNote(InvoiceDeliveryAutoRetryPolicy.UncertainResendScheduledCode,
                            "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik tekrar deneme takvimine alındı."));
                throw new JobProcessingException(JobExecutionResult.Retry("DELIVERY_RESULT_UNKNOWN", "Pazaryerindeki fatura durumu okunana kadar yeniden denenecek; her denemeden önce sipariş durumu doğrulanır.",
                    TimeSpan.FromMinutes(2), result.Error.RemoteRequestId ?? state.ExternalIdempotencyKey));
            }

            if (oneTimeAuthorization is not null && disposition == InvoiceDeliveryFailureDisposition.Retry)
            {
                AppendDeliveryHistory(state, "FAILED", result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplaceFailed, result.Error.Code);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(CancellationToken.None);
                throw new JobProcessingException(JobExecutionResult.Blocked("ONE_TIME_INVOICE_DELIVERY_FAILED", "Tek seferlik fatura iletimi reddedildi; ikinci bir dış istek otomatik olarak gönderilmedi."));
            }

            var status = disposition == InvoiceDeliveryFailureDisposition.Retry ? "RETRYABLE_FAILURE" : "FAILED";
            AppendDeliveryHistory(state, status, result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
            InvoiceStatusTransition.Move(invoice, disposition == InvoiceDeliveryFailureDisposition.Retry ? InvoiceStatus.MarketplacePending : InvoiceStatus.MarketplaceFailed, result.Error.Code);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(result.Error!);
        }
    }

    // The link was accepted: SUBMITTED, then the confirmation read.
    private async Task<bool> RecordSubmittedDelivery(PackageDelivery run, AdapterResult<InvoiceDeliveryResult> result, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var correlationId = run.CorrelationId;
        var invoice = run.Invoice;
        var package = run.Package;
        var state = run.State!;
        AppendDeliveryHistory(state, "SUBMITTED", result.Value?.ExternalReference, null, timeProvider.GetUtcNow());
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, null);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return await confirmation.ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken, result.Value);
    }

    private MarketplaceDelivery AppendDeliveryHistory(MarketplaceDeliveryState state, string status, string? externalReference, string? errorCode, DateTimeOffset now) =>
        InvoiceAdjustmentTracking.AppendDeliveryHistory(db, state, status, externalReference, errorCode, now);

    // The adapter context of a call, as InvoicingJobProcessor.Context builds it (two minutes from the clock's now).
    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey, IntegrationOperation operation = IntegrationOperation.Manual) =>
        new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: operation);
}
