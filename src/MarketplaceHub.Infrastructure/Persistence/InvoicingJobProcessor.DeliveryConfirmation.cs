using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingJobProcessor
{
    private async Task<MarketplaceDeliveryState?> LoadDeliveryState(Guid tenantId, Guid invoiceId, Guid packageId, CancellationToken cancellationToken)
    {
        var state = await db.MarketplaceDeliveryStates.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoiceId && x.PackageId == packageId, cancellationToken);
        if (state is not null) return state;

        // Bootstrap existing append-only attempts without rewriting them. New
        // processing uses the separate mutable state row from this point on.
        var latest = await db.MarketplaceDeliveries.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoiceId && x.PackageId == packageId)
            .OrderByDescending(x => x.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
        if (latest is null) return null;

        state = new MarketplaceDeliveryState
        {
            Id = Guid.CreateVersion7(),
            TenantId = latest.TenantId,
            InvoiceId = latest.InvoiceId,
            ConnectionId = latest.ConnectionId,
            PackageId = latest.PackageId,
            AttemptNumber = latest.AttemptNumber,
            ExternalIdempotencyKey = latest.ExternalIdempotencyKey ?? latest.IdempotencyKey,
            RequestHash = latest.RequestHash,
            DeliveryType = latest.DeliveryType,
            Status = latest.Status,
            ExternalReference = latest.ExternalReference,
            ErrorCode = latest.ErrorCode,
            CreatedAt = latest.CreatedAt,
            UpdatedAt = latest.CreatedAt,
            CompletedAt = latest.CompletedAt
        };
        db.MarketplaceDeliveryStates.Add(state);
        return state;
    }

    private static Guid? ReadPackageId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.TryGetProperty("packageId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var packageId) ? packageId : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<PermanentInvoiceDocument?> LoadPermanentInvoiceDocumentAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        await (from document in db.InvoiceDocuments.AsNoTracking()
               join asset in db.FileAssets.AsNoTracking() on new { document.TenantId, Id = document.FileAssetId } equals new { asset.TenantId, asset.Id }
               where document.TenantId == tenantId && document.InvoiceId == invoiceId && document.PermanentUrl != null
               orderby document.CreatedAt descending
               select new PermanentInvoiceDocument(document.PermanentUrl, asset.MimeType)).FirstOrDefaultAsync(cancellationToken);

    private async Task<string?> LoadPermanentInvoiceUrlAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        (await LoadPermanentInvoiceDocumentAsync(tenantId, invoiceId, cancellationToken))?.PermanentUrl;

    // Report item 11. An uncertain delivery (UNKNOWN, or STARTED after a crash) on n11, Pazarama or PTT AVM. When it is
    // due (InvoiceDeliveryAutoRetryPolicy.UncertainResendDue; at once after the owner's "Tekrar Gönder"): PTT AVM reads
    // the order first and confirms the delivery when its lines say IsInvoice=true (the package was read without an
    // invoice right before the uncertain write); otherwise, and always on n11 and Pazarama, whose new link replaces the
    // earlier one, the state is reopened (RETRYABLE_FAILURE) and the job sends the stored link again under its usual
    // gates. Returns true when the read confirmed it; false when the job goes on to send. Before it is due, or once the
    // resends are used up, the job ends without writing (true, Finished with its note: the five-minute recovery looks
    // again; Tekrar Gönder stays).
    // Only the issued invoice's stored link is ever sent; no invoice is issued here.
    private async Task<bool> SettleUncertainDeliveryAsync(Guid tenantId, Invoice invoice, ShipmentPackage package, MarketplaceDeliveryState state, string platformCode,
        string? orderNumber, DateTimeOffset? orderedAt, DateTimeOffset? lastRemoteModifiedAt, string? storeFrontCode, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var ownerAsked = string.Equals(state.ErrorCode, InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode, StringComparison.Ordinal);
        if (!ownerAsked)
        {
            switch (InvoiceDeliveryAutoRetryPolicy.UncertainResendDue(invoice.DeliveryRetryAttempts, state.UpdatedAt, invoice.IssuedAt ?? invoice.CreatedAt, now))
            {
                case InvoiceDeliveryAutoRetryPolicy.UncertainResend.Wait:
                    return Finished(InvoiceDeliveryAutoRetryPolicy.UncertainResendScheduledCode,
                        "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik tekrar deneme takvimine alındı, zamanı gelince yeniden gönderilecek.");
                case InvoiceDeliveryAutoRetryPolicy.UncertainResend.Exhausted:
                    return Finished(InvoiceDeliveryAutoRetryPolicy.UncertainResendExhaustedCode,
                        "Belirsiz fatura iletimi için otomatik denemeler bitti; pazaryeri panelini kontrol edip faturadan Tekrar Gönder ile gönderebilirsiniz.");
            }
        }
        if (string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase))
        {
            var read = await marketplace.QueryDeliveryAsync(
                Context(tenantId, package.ConnectionId, correlationId, $"delivery-recovery-read:{invoice.Id:N}"),
                new(package.ExternalPackageId, orderNumber, Lookup: LookupFor(orderedAt, lastRemoteModifiedAt, storeFrontCode, package)),
                cancellationToken);
            if (!read.IsSuccess) throw JobProcessingException.FromAdapter(read.Error!);
            if (MarketplaceInvoiceStatePolicy.FromRemote(read.Value!.RawStatus) == MarketplaceInvoiceStatus.Invoiced)
            {
                AppendDeliveryHistory(state, "CONFIRMED", read.Value.ExternalReference ?? state.ExternalReference ?? package.ExternalPackageId, null, now);
                await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, now);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
        }
        if (!ownerAsked) InvoiceDeliveryRetryReader.RecordAutomaticAttempt(invoice, now);
        AppendDeliveryHistory(state, "RETRYABLE_FAILURE", state.ExternalReference, InvoiceDeliveryAutoRetryPolicy.UncertainResendCode, now);
        InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.MarketplacePending);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return false;
    }

    // The order's date, last change and storefront and the package's last status time, for the marketplace read.
    private static PackageLookup? LookupFor(DateTimeOffset? orderedAt, DateTimeOffset? lastModifiedAt, string? storeFrontCode, ShipmentPackage? package) =>
        orderedAt is null ? null : new PackageLookup(package?.StatusOccurredAt, new OrderLookupHint(orderedAt, lastModifiedAt, storeFrontCode), InvoiceOnly: true);

    private static ExternalInvoiceDeliveryReference WithLookup(ExternalInvoiceDeliveryReference reference, Order? order, ShipmentPackage? package) =>
        reference with { Lookup = LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package) };

    private static string? ShopifyOrderGid(string? externalOrderId)
    {
        if (string.IsNullOrWhiteSpace(externalOrderId)) return null;
        if (externalOrderId.StartsWith("gid://shopify/Order/", StringComparison.Ordinal)) return externalOrderId;
        return long.TryParse(externalOrderId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)
            ? $"gid://shopify/Order/{externalOrderId}"
            : null;
    }

    private static bool HasExactDeliveryProof(InvoiceDeliveryStatus status, string? invoiceNumber, string? invoiceLink) =>
        InvoiceDeliveryProofPolicy.HasExactProof(status, invoiceNumber, invoiceLink);

    private static bool HasExactDeliveryProof(InvoiceDeliveryStatus status, string? invoiceNumber, IReadOnlyCollection<string> ownInvoiceLinks) =>
        InvoiceDeliveryProofPolicy.HasExactProof(status, invoiceNumber, ownInvoiceLinks);

    // The link one delivery carried: the one it recorded, else (recorded before 17 Nov 2026) the latest document's.
    private async Task<string?> DeliveredLinkAsync(Guid tenantId, Guid invoiceId, MarketplaceDeliveryState? state, CancellationToken cancellationToken) =>
        state?.InvoiceLink ?? await LoadPermanentInvoiceUrlAsync(tenantId, invoiceId, cancellationToken);

    private sealed record PermanentInvoiceDocument(string? PermanentUrl, string? MimeType);

    private MarketplaceDelivery AppendDeliveryHistory(MarketplaceDeliveryState state, string status, string? externalReference, string? errorCode, DateTimeOffset now) =>
        InvoiceAdjustmentTracking.AppendDeliveryHistory(db, state, status, externalReference, errorCode, now);

    private async Task<bool> ConfirmDelivery(Guid tenantId, Invoice invoice, ShipmentPackage package, MarketplaceDeliveryState state, string correlationId, CancellationToken cancellationToken, InvoiceDeliveryResult? submittedResult = null)
    {
        if (string.IsNullOrWhiteSpace(state.ExternalReference))
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_REFERENCE_MISSING", "Gönderilmiş fatura bağlantısı için uzak referans bulunamadı."));

        var order = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.OrderId).Select(x => new { x.OrderNumber, x.ExternalOrderId, x.OrderedAt, x.LastRemoteModifiedAt, x.StoreFrontCode }).SingleOrDefaultAsync(cancellationToken);
        var permanentUrl = await DeliveredLinkAsync(tenantId, invoice.Id, state, cancellationToken);
        if (submittedResult?.SameAttemptVerified == true
            && string.Equals(submittedResult.VerifiedInvoiceNumber, invoice.InvoiceNumber, StringComparison.Ordinal)
            && string.Equals(submittedResult.VerifiedInvoiceLink, permanentUrl, StringComparison.Ordinal))
        {
            RecordConfirmedDelivery(package, invoice.InvoiceNumber, permanentUrl, timeProvider.GetUtcNow());
            AppendDeliveryHistory(state, "CONFIRMED", submittedResult.ExternalReference, null, timeProvider.GetUtcNow());
            await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        var confirmation = await marketplace.QueryDeliveryAsync(
            Context(tenantId, package.ConnectionId, correlationId, $"delivery-confirm:{state.Id:N}"),
            new(state.ExternalReference, order?.OrderNumber, ShopifyOrderGid(order?.ExternalOrderId), invoice.InvoiceNumber, permanentUrl, LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
            cancellationToken);
        if (!confirmation.IsSuccess)
        {
            if (confirmation.Error!.Class == AdapterErrorClass.NotSupported)
            {
                // Some marketplaces expose definitive invoice state through order
                // package invoiceStatus/webhook flow, not a delivery query.
                // Do not fail the job or mark the invoice complete here.
                AppendDeliveryHistory(state, "SUBMITTED", state.ExternalReference, null, timeProvider.GetUtcNow());
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplacePending, null);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            AppendDeliveryHistory(state, "CONFIRMATION_RETRYABLE", state.ExternalReference, confirmation.Error.Code, timeProvider.GetUtcNow());
            InvoiceStatusTransition.SetErrorCode(invoice, confirmation.Error.Code);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(confirmation.Error);
        }

        var deliveryStatus = NormalizeRemoteStatus(confirmation.Value!.RawStatus);
        if (deliveryStatus == "INVOICE_MISMATCH")
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "REMOTE_INVOICE_NUMBER_MISMATCH");
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            AppendDeliveryHistory(state, "UNKNOWN", state.ExternalReference, invoice.LastErrorCode, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!, "Pazaryerindeki fatura metafield'ları başka bir fatura gösteriyor; mevcut değerlerin üzerine yazılmadı."));
        }
        if (!confirmation.Value.IsTerminal || deliveryStatus is "NOT_INVOICED" or MarketplaceInvoiceStatePolicy.Unverified)
        {
            AppendDeliveryHistory(state, "CONFIRMATION_RETRYABLE", state.ExternalReference, null, timeProvider.GetUtcNow());
            InvoiceStatusTransition.ClearError(invoice);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Retry("DELIVERY_REMOTE_PENDING", "Fatura bağlantısı pazaryerinde işlenmeye devam ediyor.", TimeSpan.FromMinutes(2), state.ExternalReference));
        }
        if (!AcceptedDeliveryStatuses.Contains(deliveryStatus))
        {
            var errorCode = $"REMOTE_{deliveryStatus}";
            AppendDeliveryHistory(state, "FAILED", state.ExternalReference, errorCode, timeProvider.GetUtcNow());
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.MarketplaceFailed, errorCode);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(errorCode, "Pazaryeri fatura bağlantısı teslimini reddetti.", state.ExternalReference));
        }

        if (!HasExactDeliveryProof(confirmation.Value, invoice.InvoiceNumber, await InvoiceDeliveredLinks.OwnAsync(db, tenantId, invoice.Id, cancellationToken)))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "DELIVERY_PROOF_MISSING");
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            AppendDeliveryHistory(state, "UNKNOWN", state.ExternalReference, invoice.LastErrorCode, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode!, "Pazaryeri yalnızca genel bir 'faturalı' durumu döndürdü; bu mali faturayla eşleşen numara veya bağlantı doğrulanamadı."));
        }

        RecordConfirmedDelivery(package, invoice.InvoiceNumber, permanentUrl, timeProvider.GetUtcNow());
        AppendDeliveryHistory(state, "CONFIRMED", state.ExternalReference, null, timeProvider.GetUtcNow());
        await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    // A delivery proven for this exact invoice is itself the marketplace invoice state: the package shows it at once
    // instead of waiting for the next order read (n11 and PTT AVM read back only invoices sent through the API).
    private void RecordConfirmedDelivery(ShipmentPackage package, string? invoiceNumber, string? invoiceLink, DateTimeOffset at)
    {
        // A hand-set "Fatura Bekliyor" (a package reopened after a cancelled invoice) is answered by this invoice.
        if (string.Equals(package.ManualInvoiceStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            package.ManualInvoiceStatus = null;
            package.UpdatedAt = at;
            package.BumpVersion();
        }
        if (package.MarketplaceInvoiceStatus == MarketplaceInvoiceStatus.Invoiced) return;
        MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(db, package, invoiceNumber, invoiceLink, at, "DELIVERY_CONFIRMED");
        package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
        package.MarketplaceInvoiceRawStatus = "INVOICED";
        package.MarketplaceInvoiceNumber = invoiceNumber;
        package.MarketplaceInvoiceUrl = invoiceLink;
        package.MarketplaceInvoiceObservedAt = at;
        package.UpdatedAt = at;
        package.BumpVersion();
    }

    private async Task SetInvoiceDeliveryOutcome(Guid tenantId, Invoice invoice, CancellationToken cancellationToken, DateTimeOffset? at = null)
    {
        var packageIds = invoice.PackageId is { } packageId
            ? new[] { packageId }
            // The packages the delivery targets: one a resend or a split replaced is not waited for.
            : await DeliveryTargetPackages(db, tenantId, invoice).Select(item => item.Id).ToArrayAsync(cancellationToken);
        var persistedStates = await db.MarketplaceDeliveryStates
            .Where(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id && state.PackageId != null && packageIds.Contains(state.PackageId.Value))
            .ToListAsync(cancellationToken);
        var deliveryStates = persistedStates.Concat(db.ChangeTracker.Entries<MarketplaceDeliveryState>()
            .Where(entry => (entry.State == EntityState.Added || entry.State == EntityState.Modified) && entry.Entity.TenantId == tenantId
                && entry.Entity.InvoiceId == invoice.Id && entry.Entity.PackageId.HasValue && packageIds.Contains(entry.Entity.PackageId.Value))
            .Select(entry => entry.Entity)).DistinctBy(state => state.Id).ToArray();
        var confirmedPackageIds = deliveryStates.Where(state => state.Status == "CONFIRMED" && state.PackageId.HasValue)
            .Select(state => state.PackageId!.Value).ToHashSet();
        var completed = MarketplaceInvoiceDeliveryEvidencePolicy.AllTargetsConfirmed(packageIds, confirmedPackageIds);
        var next = InvoiceDeliveryGuardPolicy.OutcomeStatus(invoice.Status, completed, !string.IsNullOrWhiteSpace(invoice.ExternalReference));
        if (next is null)
        {
            // The invoice left delivery while this job ran (cancelled, being cancelled, refused or to be adjusted): its
            // status stays. A link just confirmed for a cancelled invoice is queued for removal like the earlier ones.
            if (invoice.Status == InvoiceStatus.Cancelled)
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, at ?? timeProvider.GetUtcNow(), cancellationToken);
            return;
        }
        InvoiceStatusTransition.Move(invoice, next.Value, null);
        invoice.UpdatedAt = at ?? timeProvider.GetUtcNow();
        invoice.BumpVersion();
    }

    // The delivery's "micro" mark (Trendyol then requires a GİB-format number): a micro export by the one rule
    // (MicroExportRule), or an order whose kind is unknown; an order no longer found keeps the domestic form, as before.
    private static bool NeedsMicroExportInvoiceFields(string? platformCode, string? storeFrontCode, string? customerSnapshotJson) =>
        InvoiceIssuePolicy.NeedsMicroExportInvoiceFields(MicroExportRule.Classify(platformCode, storeFrontCode, customerSnapshotJson));

    private async Task<bool> FetchDocument(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null || invoice.ProviderConnectionId != connectionId || string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return Rejected("INVOICE_NOT_AT_PROVIDER", "Fatura bulunamadı, başka bir e-Fatura bağlantısına ait ya da sağlayıcıda kaydı yok; belge okunmadı.");
        // A fetch started by the delivery retry (InvoiceDeliveryAutoRetryPolicy) carries its attempt's key; the
        // delivery after the document is keyed by it, so an earlier "after-document" job does not block it.
        var retryKey = InvoiceDeliveryRetryReader.ReadRetryKey(payloadJson);
        var result = await provider.GetDocumentAsync(Context(tenantId, connectionId, correlationId, $"document:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, invoice.InvoiceType), "PDF", cancellationToken);
        // An invoice in the owner's review keeps the reason it waits for; the document is still stored.
        var inReview = invoice.Status == InvoiceStatus.ManualReview;
        if (!result.IsSuccess) { if (!inReview) InvoiceStatusTransition.SetErrorCode(invoice, result.Error!.Code); invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion(); await db.SaveChangesAsync(cancellationToken); throw JobProcessingException.FromAdapter(result.Error!); }
        var document = result.Value!; var hash = Convert.ToHexString(SHA256.HashData(document.Content));
        var existing = await db.InvoiceDocuments.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == document.DocumentKind && x.Sha256 == hash, cancellationToken);
        if (existing is not null)
        {
            existing.PermanentUrl ??= document.PermanentUrl; if (!inReview) InvoiceStatusTransition.ClearError(invoice); invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
            await QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, existing.PermanentUrl, correlationId, cancellationToken, retryKey);
            await db.SaveChangesAsync(cancellationToken); return true;
        }
        await using var content = new MemoryStream(document.Content, writable: false); var assetId = Guid.CreateVersion7(); var stored = await files.SaveAsync(tenantId, $"{assetId:N}-{Path.GetFileName(document.FileName)}", document.MimeType, content, document.Content.LongLength, cancellationToken);
        db.FileAssets.Add(new FileAsset { Id = assetId, TenantId = tenantId, Classification = "INVOICE_DOCUMENT", RelativePath = stored, OriginalNameSafe = Path.GetFileName(document.FileName), MimeType = document.MimeType, SizeBytes = document.Content.LongLength, Sha256 = hash, Status = "ACTIVE", CreatedAt = timeProvider.GetUtcNow() });
        db.InvoiceDocuments.Add(new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = tenantId, InvoiceId = invoice.Id, DocumentType = document.DocumentKind, FileAssetId = assetId, Sha256 = hash, ExternalDocumentId = document.ExternalDocumentId, PermanentUrl = document.PermanentUrl, CreatedAt = timeProvider.GetUtcNow() });
        if (!inReview) InvoiceStatusTransition.ClearError(invoice);
        invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
        await QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, document.PermanentUrl, correlationId, cancellationToken, retryKey);
        await db.SaveChangesAsync(cancellationToken); return true;
    }

    private async Task QueueMarketplaceDeliveryAfterDocument(Guid tenantId, Invoice invoice, string? permanentUrl, string correlationId, CancellationToken cancellationToken, string retryKey = "")
    {
        // Only an accepted invoice is delivered; any other status (cancelled, in review...) has its own path. A retry
        // also delivers one whose earlier delivery failed (MarketplaceFailed) or sent nothing (MarketplacePending without
        // a delivery state, InvoiceDeliveryRetryReader), never one in review or being cancelled.
        var retrying = !string.IsNullOrEmpty(retryKey);
        if (!(invoice.Status == InvoiceStatus.Accepted || retrying && invoice.Status is InvoiceStatus.MarketplaceFailed or InvoiceStatus.MarketplacePending)) return;
        var packages = await DeliveryTargetPackages(db, tenantId, invoice).ToListAsync(cancellationToken);
        var marketplaceConnectionIds = packages.Select(item => item.ConnectionId).Distinct().ToArray();
        if (marketplaceConnectionIds.Length == 0)
        {
            RecordAutomaticDeliverySkip(invoice, InvoiceMarketplaceAutoDeliveryPolicy.PackageMissingCode);
            return;
        }
        if (marketplaceConnectionIds.Length > 1)
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "INVOICE_PACKAGE_CONNECTION_MISMATCH");
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            return;
        }
        var marketplaceConnectionId = marketplaceConnectionIds[0];
        var environments = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Id == invoice.ProviderConnectionId || connection.Id == marketplaceConnectionId))
            .Select(connection => new { connection.Id, connection.Environment })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Environment, cancellationToken);
        environments.TryGetValue(invoice.ProviderConnectionId, out var providerEnvironment);
        environments.TryGetValue(marketplaceConnectionId, out var marketplaceEnvironment);
        if (!InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, marketplaceEnvironment))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            return;
        }
        // Every marketplace with a delivery adapter is gated the same way (InvoiceMarketplaceAutoDeliveryPolicy). The
        // hand-kept INVOICE_DELIVER capability record no longer gates it: a stale "Unknown" (n11 after a credential
        // rotation) silently kept issued invoices off the marketplace.
        var marketplaceConnection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(connection => connection.TenantId == tenantId && connection.Id == marketplaceConnectionId, cancellationToken);
        var skip = marketplaceConnection is null
            ? InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode
            : InvoiceMarketplaceAutoDeliveryPolicy.SkipReason(
                marketplaceConnection.PlatformCode,
                marketplaceConnection.Status,
                marketplaceConnection.Environment,
                marketplaceConnection.SettingsJson,
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"),
                !string.IsNullOrWhiteSpace(permanentUrl),
                await ShopifyWriteScopeVerifiedAsync(tenantId, marketplaceConnection, cancellationToken));
        if ((skip = await WriteGateShadowHooks.InvoiceQueueAsync(db, configuration, tenantId, marketplaceConnection, skip, cancellationToken)) is not null)
        {
            RecordAutomaticDeliverySkip(invoice, skip);
            return;
        }
        await EnqueueAutomaticJob(tenantId, marketplaceConnectionId, invoice.Id, InvoicingJobTypes.MarketplaceDelivery, retrying ? $"after-document:{retryKey}" : "after-document", correlationId, cancellationToken);
    }

    // The invoice stays Accepted; the code tells the invoice screen (and the orders list, IssuedInvoiceNotOnPlatform)
    // that it was not sent to the marketplace and why. A later delivery clears it.
    private void RecordAutomaticDeliverySkip(Invoice invoice, string code)
    {
        InvoiceStatusTransition.SetErrorCode(invoice, code);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
    }
}
