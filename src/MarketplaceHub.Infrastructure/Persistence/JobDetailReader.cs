using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.ErrorMapping;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.JobOperationsService;

namespace MarketplaceHub.Infrastructure.Persistence;

// A job's detail as the İşler screen opens it (split out of JobOperationsService, 19 Dec 2026): its attempts, the read and
// write summaries with the sent items and variant results, the invoice, order and scan context and the import's failure
// reasons. Read-only over the scope's DbContext; JobOperationsService answers every detail through it.
internal sealed class JobDetailReader(AppDbContext db)
{
    internal async Task<JobDetailView> DetailAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        var attempts = await db.JobAttempts.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.JobId == job.Id)
            .OrderByDescending(x => x.AttemptNumber)
            .Select(x => new JobAttemptDetailView(x.AttemptNumber, x.StartedAt, x.CompletedAt, x.Succeeded, x.ErrorCode, x.ErrorSummary, "FAILED"))
            .ToListAsync(cancellationToken);
        var platformCode = job.ConnectionId is Guid connectionId
            ? (await ConnectionPlatformsAsync(job.TenantId, [job], cancellationToken)).GetValueOrDefault(connectionId) : null;
        attempts = attempts.Select(x => x with { Outcome = AttemptOutcome(job, x), ErrorSummary = OperationalIssueShownText.ForMarketplace(JobErrorMessages.DisplayWhole(x.ErrorCode, x.ErrorSummary), platformCode) }).ToList();
        // A waiting check (the marketplace was still processing) and a run still in progress are not errors.
        var failure = attempts.Where(x => x.Outcome == "FAILED").ToList();
        var failureTimes = new FailureTime(
            failure.Count == 0 ? null : failure.Min(x => x.StartedAt),
            failure.Count == 0 ? null : failure.Max(x => x.CompletedAt ?? x.StartedAt),
            attempts.Count(x => x.Outcome == "WAITING"));
        var currentOrder = await OrderContext(job, cancellationToken);
        var invoice = await InvoiceContext(job, cancellationToken);
        var related = db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == job.TenantId && x.CorrelationId == job.CorrelationId);
        // A product job shares its correlation id with every card of its send (a bulk publish: up to a thousand), a scheduled
        // stock check's job with its run's rounds and batches; neither has an order: only their number is read, not the jobs
        // and their payloads. An older check job's fixed id is every check's of every connection: it is related to none.
        var countOnly = JobModelGroupPolicy.IsGrouped(job.JobType) || FullStockReconcilePolicy.NamesARun(job.CorrelationId);
        var alone = FullStockReconcilePolicy.NamesNoRun(job.CorrelationId);
        var relatedJobs = countOnly || alone ? [] : await related.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync(cancellationToken);
        var relatedCount = alone ? 1 : countOnly ? await related.CountAsync(cancellationToken) : relatedJobs.Count;
        var relatedOrders = new List<JobOrderContextView>();
        foreach (var relatedJob in relatedJobs)
        {
            var relatedOrder = await OrderContext(relatedJob, cancellationToken);
            if (relatedOrder is not null && relatedOrders.All(order => order.OrderId != relatedOrder.OrderId)) relatedOrders.Add(relatedOrder);
        }
        var scan = await ScanAsync(job, cancellationToken);
        var failureReasons = await ProductImportFailureReasonsAsync(job, cancellationToken);
        var summary = Summary(job, failureTimes, relatedCount, attempts.FirstOrDefault()?.StartedAt, platformCode);
        if (job.JobType == InvoicingJobTypes.InvoiceSubmit && job.LastErrorCode == "EFATURAM_REQUEST_REJECTED")
        {
            var invoiceId = PayloadGuid(job.PayloadJson, "invoiceId");
            if (invoiceId is not null)
            {
                var providerReference = await db.InvoiceSubmissionAttempts.AsNoTracking()
                    .Where(attempt => attempt.TenantId == job.TenantId && attempt.InvoiceId == invoiceId.Value)
                    .OrderByDescending(attempt => attempt.AttemptNumber)
                    .Select(attempt => attempt.RemoteRequestId)
                    .FirstOrDefaultAsync(cancellationToken);
                var providerDetail = TrendyolEFaturamProblemDetails.ToOperatorSummary(providerReference);
                if (providerDetail is not null)
                {
                    var previousSummary = summary.LastErrorSummary;
                    summary = summary with
                    {
                        LastErrorSummary = string.IsNullOrWhiteSpace(previousSummary)
                            ? providerDetail
                            : $"{previousSummary} {providerDetail}"
                    };
                }
            }
        }
        summary = await WithHepsiburadaStageReadBackAsync(job, summary, cancellationToken);
        // The product the job is about (product publications, updates and approval checks carry it), for a link.
        var productId = PayloadGuid(job.PayloadJson, "productId");
        if (productId is { } payloadProductId && !await EffectiveCatalog.Products(db).AnyAsync(x => x.TenantId == job.TenantId && x.Id == payloadProductId, cancellationToken))
            productId = null;
        var read = await ReadSummaryAsync(job, summary.Marketplace, cancellationToken);
        var change = Change(job);
        // A read that recorded what it pulled says it in one plain sentence instead of the type's generic line.
        if (read is not null) change = new JobChangeView("Yapılan İşlem", change?.Value ?? JobReadSentence.Title(read.Kind), read.Sentence);
        return new JobDetailView(summary, attempts, currentOrder, change, relatedOrders, scan, failureReasons, invoice, productId, await VariantResultsAsync(job, cancellationToken), await WriteSummaryAsync(job, productId, cancellationToken), read);
    }

    // What a read job pulled, record by record, as it stored it (MarketplaceJobProcessor.ReadRecords); null for a job
    // that ran before reads recorded it or for a type that does not record.
    private async Task<JobReadSummaryView?> ReadSummaryAsync(IntegrationJob job, string marketplace, CancellationToken cancellationToken)
    {
        var row = await db.JobReadSummaries.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == job.TenantId && x.JobId == job.Id, cancellationToken);
        if (row is null) return null;
        var counts = new JobReadCounts(row.Received, row.Inserted, row.Updated, row.Unchanged, row.Skipped, row.Failed);
        // A product read keeps every record (GET /jobs/{id}/read-records lists them); the detail carries the first 100
        // (problems first) and counts the rest as before.
        var records = JobReadRecorder.Deserialize(row.RecordsJson);
        var shown = records.Count > JobReadRecorder.MaxRecords ? records.Take(JobReadRecorder.MaxRecords).ToList() : records;
        return new JobReadSummaryView(row.Kind, counts, row.Omitted + (records.Count - shown.Count), shown, JobReadSentence.Describe(row.Kind, marketplace, counts));
    }

    // What a product write job sent, from its stored payload: the product's title and model codes from the card, and the
    // marketplace's names for the attribute ids it carried (the connection's reference data; null when not known).
    private async Task<JobWriteSummaryView?> WriteSummaryAsync(IntegrationJob job, Guid? productId, CancellationToken cancellationToken)
    {
        var summary = await WriteSummaryCoreAsync(job, productId, cancellationToken);
        return summary is null ? null : summary with { BarcodeModels = await BarcodeModelsAsync(job.TenantId, summary, cancellationToken) };
    }

    // Above this many barcodes the drawer groups them by model; fewer are shown as they are.
    private const int BarcodeGroupingThreshold = 12;

    private async Task<IReadOnlyList<JobBarcodeModelView>?> BarcodeModelsAsync(Guid tenantId, JobWriteSummaryView summary, CancellationToken cancellationToken)
    {
        var barcodes = summary.Parts.SelectMany(x => x.Barcodes).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();
        if (barcodes.Length <= BarcodeGroupingThreshold) return null;
        var found = await (from variant in db.ProductVariants.AsNoTracking()
                           join card in EffectiveCatalog.Products(db) on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                           where variant.TenantId == tenantId && variant.Barcode != null && barcodes.Contains(variant.Barcode)
                           select new { Barcode = variant.Barcode!, variant.ModelCode, card.Title, variant.OptionSignature })
            .ToListAsync(cancellationToken);
        return found.GroupBy(x => x.Barcode, StringComparer.Ordinal)
            .Select(group => group.First())
            .Select(x => new JobBarcodeModelView(x.Barcode, string.IsNullOrWhiteSpace(x.ModelCode) ? null : x.ModelCode, x.Title, x.OptionSignature))
            .ToList();
    }

    private async Task<JobWriteSummaryView?> WriteSummaryCoreAsync(IntegrationJob job, Guid? productId, CancellationToken cancellationToken)
    {
        if (JobSentPayloadReader.Read(job.JobType, job.PayloadJson) is { } sent) return await WithSentItemsAsync(job, sent, cancellationToken);
        if (JobWritePayloadReader.Read(job.JobType, job.PayloadJson) is not { } write) return null;
        if (productId is { } cardId)
        {
            var title = await EffectiveCatalog.Products(db).Where(x => x.TenantId == job.TenantId && x.Id == cardId).Select(x => x.Title).FirstOrDefaultAsync(cancellationToken);
            var modelCodes = await db.ProductVariants.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.ProductId == cardId && x.ModelCode != null && x.ModelCode != "")
                .Select(x => x.ModelCode!).Distinct().OrderBy(x => x).Take(10).ToListAsync(cancellationToken);
            write = write with { ProductTitle = title, ModelCodes = modelCodes };
        }
        var attributeIds = write.Parts.SelectMany(x => x.Attributes).Select(x => x.Id).Distinct(StringComparer.Ordinal).ToArray();
        if (attributeIds.Length > 0 && job.ConnectionId is Guid connectionId)
        {
            var names = (await db.ReferenceEntriesOf(job.TenantId)
                    .Where(x => x.TenantId == job.TenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES" && attributeIds.Contains(x.ExternalId))
                    .Select(x => new { x.ExternalId, x.Name })
                    .ToListAsync(cancellationToken))
                .GroupBy(x => x.ExternalId, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.First().Name, StringComparer.Ordinal);
            write = write with
            {
                Parts = write.Parts.Select(part => part with { Attributes = part.Attributes.Select(attribute => attribute with { Name = names.GetValueOrDefault(attribute.Id) }).ToList() }).ToList()
            };
        }
        return write;
    }

    // The packages a delivery state names, of the job's tenant (ARC-011): a state's package is its tenant's, so the rows are the same.
    internal static IQueryable<ShipmentPackage> PackagesOf(AppDbContext db, Guid tenantId) => db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId);

    // Each item's answer for the other write jobs, only from the records the job itself wrote: the price/stock send log
    // (one row per line), the package action's or label's external-effect record, the return decision, the invoice's
    // submission attempts within the job's run and its delivery states. A missing record adds nothing; values that name
    // a customer (decision texts, addresses, tracking numbers, provider problem bodies) are never read.
    private async Task<JobWriteSummaryView> WithSentItemsAsync(IntegrationJob job, JobWriteSummaryView sent, CancellationToken cancellationToken)
    {
        var tenantId = job.TenantId;
        List<JobSentItemView> items = [.. sent.Items ?? []]; // a sale-status job keeps each product's answer in itself
        var requests = sent.Requests.ToList();
        void AddRequest(string key, string? id)
        {
            if (JobSentRequestId.Displayable(id) is { } shown && requests.All(x => x.Id != shown)) requests.Add(new(key, shown));
        }
        switch (job.JobType)
        {
            case MarketplaceJobTypes.PriceInventorySync:
                var lines = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == job.Id)
                    .OrderBy(x => x.Barcode).ThenBy(x => x.CreatedAt)
                    .Select(x => new { x.Barcode, x.NewQuantity, x.NewSalePrice, x.NewListPrice, x.Currency, x.Result, x.ErrorCode, x.ErrorMessage, x.CreatedAt, x.CompletedAt })
                    .ToListAsync(cancellationToken);
                items.AddRange(lines.Select(x => new JobSentItemView(x.Barcode, JobSentRequestId.PriceStockValues(x.NewQuantity, x.NewSalePrice, x.NewListPrice, x.Currency),
                    x.Result == PriceStockSendResults.Applied && x.ErrorCode == PriceStockSendResults.UnprovenNoChange ? PriceStockSendResults.Unconfirmed : x.Result,
                    x.ErrorMessage ?? x.ErrorCode, x.CompletedAt ?? x.CreatedAt)));
                break;
            case MarketplaceJobTypes.ShipmentAction or MarketplaceJobTypes.CommonLabel:
                var effect = await db.ExternalEffectRecords.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.EffectType == job.JobType && x.IdempotencyKey == job.EffectIdempotencyKey)
                    .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Outcome, x.CompletedAt, x.CreatedAt }).FirstOrDefaultAsync(cancellationToken);
                if (job.JobType == MarketplaceJobTypes.CommonLabel)
                {
                    var label = await db.ShipmentDocumentAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.IdempotencyKey == job.EffectIdempotencyKey)
                        .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Status, x.ErrorCode, x.ExternalOperationId, x.CreatedAt, x.CompletedAt }).FirstOrDefaultAsync(cancellationToken);
                    if (label is not null)
                    {
                        items.Add(new("Ortak Etiket", null, label.Status, label.ErrorCode, label.CompletedAt ?? label.CreatedAt));
                        AddRequest("COMMON_LABEL", label.ExternalOperationId);
                    }
                    else if (effect is not null) items.Add(new("Ortak Etiket", null, JobSentRequestId.EffectStatus(effect.Outcome, effect.CompletedAt), null, effect.CompletedAt ?? effect.CreatedAt));
                }
                else if (effect is not null) items.Add(new("Paket İşlemi", null, JobSentRequestId.EffectStatus(effect.Outcome, effect.CompletedAt), null, effect.CompletedAt ?? effect.CreatedAt));
                break;
            case MarketplaceJobTypes.ReturnAction:
                if (PayloadGuid(job.PayloadJson, "decisionId") is { } decisionId)
                {
                    var decision = await db.ReturnDecisions.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == decisionId)
                        .Select(x => new { x.Action, x.Status, x.ErrorCode, x.ExternalOperationId, x.CreatedAt, x.CompletedAt }).FirstOrDefaultAsync(cancellationToken);
                    if (decision is not null)
                    {
                        items.Add(new("İade Kararı", JobSentRequestId.DecisionLabel(decision.Action), decision.Status, decision.ErrorCode, decision.CompletedAt ?? decision.CreatedAt));
                        AddRequest("RETURN_DECISION", decision.ExternalOperationId);
                    }
                }
                break;
            case InvoicingJobTypes.InvoiceSubmit:
                if (PayloadGuid(job.PayloadJson, "invoiceId") is { } submitInvoiceId)
                {
                    var until = job.CompletedAt ?? DateTimeOffset.MaxValue;
                    var attempts = await db.InvoiceSubmissionAttempts.AsNoTracking()
                        .Where(x => x.TenantId == tenantId && x.InvoiceId == submitInvoiceId && x.StartedAt >= job.CreatedAt && x.StartedAt <= until)
                        .OrderBy(x => x.AttemptNumber).Select(x => new { x.AttemptNumber, x.Outcome, x.ErrorCode, x.RemoteRequestId, x.StartedAt, x.CompletedAt })
                        .ToListAsync(cancellationToken);
                    foreach (var attempt in attempts)
                    {
                        items.Add(new($"{attempt.AttemptNumber}. Deneme", null, attempt.Outcome, attempt.ErrorCode, attempt.CompletedAt ?? attempt.StartedAt));
                        AddRequest("INVOICE_SUBMIT", attempt.RemoteRequestId);
                    }
                }
                break;
            case InvoicingJobTypes.InvoiceCancellation:
                if (PayloadGuid(job.PayloadJson, "invoiceId") is { } cancelInvoiceId)
                {
                    var invoice = await db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == cancelInvoiceId)
                        .Select(x => new { x.Status, x.LastErrorCode }).FirstOrDefaultAsync(cancellationToken);
                    if (invoice is not null) items.Add(new("Fatura", "Faturanın güncel durumu", invoice.Status.ToString().ToUpperInvariant(), invoice.LastErrorCode));
                }
                break;
            case InvoicingJobTypes.MarketplaceDelivery:
                if (PayloadGuid(job.PayloadJson, "invoiceId") is { } deliveryInvoiceId)
                {
                    var packageId = PayloadGuid(job.PayloadJson, "packageId");
                    var states = await (from state in db.MarketplaceDeliveryStates.AsNoTracking()
                                        join package in PackagesOf(db, tenantId) on state.PackageId equals package.Id into packages
                                        from package in packages.DefaultIfEmpty()
                                        where state.TenantId == tenantId && state.InvoiceId == deliveryInvoiceId && (packageId == null || state.PackageId == packageId)
                                        orderby state.CreatedAt
                                        select new { Package = package == null ? null : package.ExternalPackageId, state.Status, state.ErrorCode, state.ExternalReference, state.CreatedAt, state.CompletedAt, state.UpdatedAt })
                        .ToListAsync(cancellationToken);
                    foreach (var state in states)
                    {
                        items.Add(new(state.Package is { } external ? $"Paket {external}" : "Paket", null, state.Status, state.ErrorCode, state.CompletedAt ?? state.UpdatedAt));
                        AddRequest("INVOICE_DELIVERY", state.ExternalReference);
                    }
                }
                break;
            case InvoicingJobTypes.ManualOrderInvoiceDelivery:
                if (PayloadGuid(job.PayloadJson, "manualOrderInvoiceDocumentId") is { } documentId)
                {
                    var packageId = PayloadGuid(job.PayloadJson, "packageId");
                    var states = await (from state in db.ManualOrderInvoiceDeliveryStates.AsNoTracking()
                                        join package in PackagesOf(db, tenantId) on state.PackageId equals package.Id into packages
                                        from package in packages.DefaultIfEmpty()
                                        where state.TenantId == tenantId && state.DocumentId == documentId && (packageId == null || state.PackageId == packageId)
                                        orderby state.CreatedAt
                                        select new { Package = package == null ? null : package.ExternalPackageId, state.Status, state.ErrorCode, state.ExternalReference, state.CompletedAt, state.UpdatedAt })
                        .ToListAsync(cancellationToken);
                    foreach (var state in states)
                    {
                        items.Add(new(state.Package is { } external ? $"Paket {external}" : "Paket", null, state.Status, state.ErrorCode, state.CompletedAt ?? state.UpdatedAt));
                        AddRequest("INVOICE_DELIVERY", state.ExternalReference);
                    }
                }
                break;
        }
        return sent with { Requests = requests, Items = items };
    }

    // A publication job's answer per variant: what it recorded, else (an older job) its card's state when the card still
    // holds this publication and no newer job of the same kind followed. Every variant of the product the job did not
    // carry is listed as not sent, with the reason only when it is known.
    private async Task<JobVariantResultsView?> VariantResultsAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        if (!JobVariantResultPolicy.AppliesTo(job.JobType) || job.ConnectionId is not Guid connectionId) return null;
        var productId = PayloadGuid(job.PayloadJson, "productId");
        if (productId is null) return null;
        var profileId = PayloadGuid(job.PayloadJson, "profileId");
        string? publicationHash = null;
        // The variants a Hepsiburada update left out because they are not on Hepsiburada yet (no HB code link).
        var notListed = new HashSet<Guid>();
        try
        {
            using var document = JsonDocument.Parse(job.PayloadJson);
            publicationHash = StringValue(document.RootElement, "payloadHash");
            if (Property(document.RootElement, "notSentVariantIds") is { ValueKind: JsonValueKind.Array } leftOut)
                foreach (var id in leftOut.EnumerateArray())
                    if (id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var variantId)) notListed.Add(variantId);
        }
        catch (JsonException) { }

        var variants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.ProductId == productId.Value)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Sku)
            .Select(x => new { x.Id, x.Sku, x.Barcode, x.SortOrder })
            .ToListAsync(cancellationToken);
        var variantIds = variants.Select(x => x.Id).ToArray();
        var optionRows = await (from assignment in db.VariantOptionValues.AsNoTracking()
                                join option in db.ProductOptions.AsNoTracking() on assignment.OptionId equals option.Id
                                join value in db.ProductOptionValues.AsNoTracking() on assignment.OptionValueId equals value.Id
                                where assignment.TenantId == job.TenantId && option.TenantId == job.TenantId && value.TenantId == job.TenantId && variantIds.Contains(assignment.VariantId)
                                select new { assignment.VariantId, option.SortOrder, option.Label, Value = value.Label })
            .ToListAsync(cancellationToken);
        var optionsByVariant = optionRows.GroupBy(x => x.VariantId)
            .ToDictionary(group => group.Key, group => JobVariantResultPolicy.OptionsText(group.Select(x => (x.SortOrder, x.Label, x.Value))));

        var listings = profileId is { } profile
            ? await db.ChannelListingVariants.AsNoTracking().Where(x => x.TenantId == job.TenantId && x.ProfileId == profile).ToListAsync(cancellationToken)
            : [];
        var listingVariantIds = listings.Select(x => x.VariantId).ToArray();
        var states = listingVariantIds.Length == 0
            ? new Dictionary<Guid, MarketplaceListingState>()
            : await db.MarketplaceListingStates.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.ConnectionId == connectionId && listingVariantIds.Contains(x.VariantId))
                .ToDictionaryAsync(x => x.VariantId, cancellationToken);

        var rows = await db.JobVariantResults.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.JobId == job.Id)
            .Select(x => new { x.VariantId, x.Barcode, x.StockCode, x.Status, x.Reason, At = (DateTimeOffset?)x.RecordedAt })
            .ToListAsync(cancellationToken);
        var source = rows.Count > 0 ? "RECORDED" : "NONE";
        if (rows.Count == 0 && profileId is { } cardId && !string.IsNullOrWhiteSpace(publicationHash))
        {
            var profileText = cardId.ToString("D");
            var newerJob = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == job.TenantId && x.ConnectionId == connectionId
                && x.JobType == job.JobType && x.CreatedAt > job.CreatedAt && x.PayloadJson.Contains(profileText), cancellationToken);
            var ofThisPublication = listings
                .Where(x => states.TryGetValue(x.VariantId, out var state) && string.Equals(state.PayloadHash, publicationHash, StringComparison.Ordinal))
                .ToList();
            if (!newerJob && ofThisPublication.Count > 0)
            {
                source = "CARD_STATE";
                rows = ofThisPublication.Select(x =>
                {
                    var status = JobVariantResultPolicy.StatusFromCardState(job.JobType, x.ActualStatus);
                    return new
                    {
                        VariantId = (Guid?)x.VariantId,
                        Barcode = x.ExternalBarcode ?? x.ExternalSku ?? "",
                        StockCode = x.ExternalSku,
                        Status = status,
                        Reason = status is JobVariantResultPolicy.Rejected or JobVariantResultPolicy.Pending ? x.RejectionCode : null,
                        At = (DateTimeOffset?)null
                    };
                }).ToList();
            }
        }
        if (source == "NONE") return new JobVariantResultsView(source, []);

        var sortOrder = variants.Select((x, index) => (x.Id, index)).ToDictionary(x => x.Id, x => x.index);
        var items = rows
            .Select(row => new
            {
                Order = row.VariantId is { } id && sortOrder.TryGetValue(id, out var order) ? order : int.MaxValue,
                View = new JobVariantResultView(row.Barcode, row.StockCode,
                    row.VariantId is { } variantId ? optionsByVariant.GetValueOrDefault(variantId) : null, row.Status, row.Reason, row.At)
            })
            .ToList();
        var carried = rows.Where(x => x.VariantId is not null).Select(x => x.VariantId!.Value).ToHashSet();
        var carriedBarcodes = rows.Select(x => x.Barcode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Known: a variant already on the marketplace (live from another publication, or matched there by an import) is left
        // out when only the card's unsent variants go, by the same test the publication used (PublicationUnsentVariants).
        var (present, awaiting, unanswered) = await PublicationUnsentVariants.PresenceAsync(db, job.TenantId, connectionId,
            [.. variants.Where(x => !carried.Contains(x.Id)).Select(x => x.Id)], cancellationToken);
        foreach (var variant in variants)
        {
            if (carried.Contains(variant.Id) || (variant.Barcode is { } code && carriedBarcodes.Contains(code))) continue;
            var reason = notListed.Contains(variant.Id) ? JobVariantResultPolicy.HepsiburadaNotListedReason
                : states.TryGetValue(variant.Id, out var state) && string.Equals(state.ActualStatus, "LIVE", StringComparison.Ordinal)
                && !string.Equals(state.PayloadHash, publicationHash, StringComparison.Ordinal)
                ? JobVariantResultPolicy.AlreadyLiveReason
                : awaiting.Contains(variant.Id) ? JobVariantResultPolicy.AwaitingApprovalReason
                : unanswered.Contains(variant.Id) ? JobVariantResultPolicy.ResultUnknownReason
                : present.Contains(variant.Id) ? JobVariantResultPolicy.AlreadyOnMarketplaceReason : null;
            items.Add(new { Order = sortOrder[variant.Id], View = new JobVariantResultView(variant.Barcode, variant.Sku, optionsByVariant.GetValueOrDefault(variant.Id), JobVariantResultPolicy.NotSent, reason) });
        }
        return new JobVariantResultsView(source, items.OrderBy(x => x.Order).Select(x => x.View).ToList());
    }

    // Hepsiburada SIT certification read-back (STAGE Hepsiburada connections only): the job detail's external id
    // shows the product import trackingId, the listing inventoryUploadId, or the created test order number, so
    // they can be copied from İşlem Takibi. Only these remote identifiers are read; no payload or secret is exposed.
    private async Task<JobSummaryView> WithHepsiburadaStageReadBackAsync(IntegrationJob job, JobSummaryView summary, CancellationToken cancellationToken)
    {
        if (summary.ExternalId is not null || job.ConnectionId is not Guid connectionId
            || job.JobType is not (MarketplaceJobTypes.ProductCreate or MarketplaceJobTypes.PriceInventorySync or MarketplaceJobTypes.StageTestOrder)) return summary;
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == job.TenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || !HepsiburadaStageCertificationPolicy.IsStageHepsiburada(connection)) return summary;
        var externalId = job.JobType == MarketplaceJobTypes.StageTestOrder
            ? await db.AuditLogs.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Action == "STAGE_TEST_ORDER_CREATED" && x.CorrelationId == job.CorrelationId)
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => x.TargetId)
                .FirstOrDefaultAsync(cancellationToken)
            : HepsiburadaStageCertificationPolicy.OperationIdForDisplay(job.PayloadJson);
        return string.IsNullOrWhiteSpace(externalId) ? summary : summary with { ExternalId = externalId };
    }

    private async Task<JobInvoiceContextView?> InvoiceContext(IntegrationJob job, CancellationToken cancellationToken)
    {
        var invoiceId = PayloadGuid(job.PayloadJson, "invoiceId");
        if (invoiceId is null) return null;
        var invoice = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.Id == invoiceId.Value)
            .Select(x => new { x.Id, x.OrderId, x.PackageId, x.Status, x.InvoiceType, x.Currency, x.PayableTotal, x.InvoiceNumber })
            .SingleOrDefaultAsync(cancellationToken);
        if (invoice is null) return null;
        var orderNumber = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.Id == invoice.OrderId)
            .Select(x => x.OrderNumber)
            .SingleOrDefaultAsync(cancellationToken);
        if (orderNumber is null) return null;
        var externalPackageId = invoice.PackageId is { } packageId
            ? await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id == packageId)
                .Select(x => x.ExternalPackageId)
                .SingleOrDefaultAsync(cancellationToken)
            : null;
        return new JobInvoiceContextView(invoice.Id, orderNumber, invoice.Status.ToString().ToUpperInvariant(), invoice.InvoiceType,
            invoice.Currency, invoice.PayableTotal, invoice.InvoiceNumber, externalPackageId);
    }

    private async Task<IReadOnlyList<JobFailureReasonView>> ProductImportFailureReasonsAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        var type = job.JobType.ToUpperInvariant();
        if (job.ConnectionId is not { } connectionId || !type.Contains("PRODUCT_SYNC", StringComparison.Ordinal)) return [];

        var prefix = $"product-sync-import:{connectionId}:";
        var attemptStartedAt = job.StartedAt ?? job.CreatedAt;
        var issues = await db.OperationalIssues.AsNoTracking()
            .Where(issue => issue.TenantId == job.TenantId
                && issue.Code == "PRODUCT_IMPORT_FAILED"
                && issue.DedupeKey.StartsWith(prefix)
                && issue.LastSeenAt >= attemptStartedAt)
            .OrderByDescending(issue => issue.LastSeenAt)
            .ToListAsync(cancellationToken);

        return ProductImportFailureReasonPolicy.Build(issues);
    }

    // How each marketplace's order history read splits its period: the window its reader walks (OrderReadService); Shopify
    // pages through one query.
    private static readonly Dictionary<string, string> OrderScanWindows = new(StringComparer.Ordinal)
    {
        [PlatformCodes.Trendyol] = DayWindows(OrderReadService.OrderStreamWindowSpan),
        [PlatformCodes.N11] = DayWindows(N11OrderHistoryPolicy.MaxWindow),
        [PlatformCodes.Pazarama] = DayWindows(PazaramaOrderHistoryPolicy.MaxWindow),
        [PlatformCodes.PttAvm] = DayWindows(PttAvmOrderHistoryPolicy.MaxWindow),
        [PlatformCodes.Hepsiburada] = "24 saatlik dönemler",
        [PlatformCodes.Shopify] = "Dönemlere bölünmeden"
    };

    private static string DayWindows(TimeSpan window) => $"En çok {window.Days} günlük dönemler";

    // An order read's type starts with its marketplace's code; one that names none of them says no window.
    private static string? OrderScanWindow(string jobType) => OrderScanWindows.GetValueOrDefault(jobType.Split('_')[0]);

    private async Task<JobScanView> ScanAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        var type = job.JobType.ToUpperInvariant();
        var mode = "OPERATION";
        var label = "Standart işlem";
        var detail = "Bu işlem belirli bir tarama kapsamı yerine tek bir operasyon yürütür.";
        string? window = null;
        string? externalOrderId = null;
        var full = false;
        int? lookbackDays = null;

        try
        {
            using var document = JsonDocument.Parse(job.PayloadJson);
            var root = document.RootElement;
            externalOrderId = StringValue(root, "externalOrderId");
            full = BoolValue(root, "full");
            lookbackDays = IntValue(root, "lookbackDays");
        }
        catch (JsonException) { }

        if (type.Contains("ORDER_SYNC", StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(externalOrderId))
            {
                mode = "SINGLE";
                label = "Tekil sipariş taraması";
                detail = $"Yalnızca {externalOrderId} numaralı sipariş yenilendi.";
            }
            else if (full)
            {
                mode = "FULL";
                label = "Tam sipariş taraması";
                detail = "Erişilebilen sipariş geçmişi baştan taranır ve yerel kayıtlarla uzlaştırılır.";
                window = OrderScanWindow(type);
            }
            else
            {
                mode = "QUICK";
                label = "Hızlı sipariş taraması";
                detail = "Son başarılı okumadan sonraki değişiklikler alınır; arada kayıt kaçmasın diye okuma biraz öncesinden başlar.";
                window = "Son okumadan bu yana";
            }
        }
        else if (type.Contains("ORDER_RECOVERY_SYNC", StringComparison.Ordinal))
        {
            mode = "FULL";
            label = "Sipariş geçmişi taraması";
            detail = "Sipariş geçmişi okunur; panelde eksik kalan siparişler tamamlanır.";
            window = OrderScanWindow(type);
        }
        else if (type.Contains("ORDER_INVOICE_RECONCILIATION", StringComparison.Ordinal))
        {
            mode = "INVOICE";
            label = "Fatura durumu takibi";
            detail = "Teslim edilmiş ve açık paketlerin pazaryeri fatura durumu ayrı kontrol edilir; sipariş gövdesinin eski olması bu kontrolü engellemez.";
            window = "Faturası kesinleşmemiş paketler";
        }
        else if (type.Contains("ORDER_RECONCILIATION", StringComparison.Ordinal))
        {
            mode = "COMPREHENSIVE";
            label = "Kapsamlı sipariş taraması";
            detail = "Yerel siparişler ile pazaryeri kayıtları karşılaştırılır; durum ve paket farklılıkları düzeltilir.";
            window = lookbackDays is > 0 ? $"Son {lookbackDays} gün" : "Kontrol kapsamı";
        }
        else if (type.Contains("ORDER_STATUS_SYNC", StringComparison.Ordinal))
        {
            mode = "STATUS";
            label = "Sipariş durum taraması";
            detail = "Açık siparişlerin paket ve taşıma durumları kontrol edilerek yerel durum güncellenir.";
            window = "Açık siparişler";
        }
        else if (type.Contains("RETURN_RECONCILIATION", StringComparison.Ordinal))
        {
            mode = "COMPREHENSIVE";
            label = "Kapsamlı iade taraması";
            detail = "Yerel iade kayıtları ile pazaryeri kayıtları karşılaştırılır ve farklar giderilir.";
            window = lookbackDays is > 0 ? $"Son {lookbackDays} gün" : "Kontrol kapsamı";
        }
        else if (type.Contains("RETURN_SYNC", StringComparison.Ordinal))
        {
            mode = "QUICK";
            label = "Hızlı iade taraması";
            detail = "Son değişen iade talepleri alınır; arada kayıt kaçmasın diye okuma biraz öncesinden başlar.";
            window = "Son okumadan bu yana";
        }
        else if (type.Contains("RETURN_STATUS_SYNC", StringComparison.Ordinal))
        {
            mode = "STATUS";
            label = "İade durum taraması";
            detail = "Açık iadelerin güncel durumları kontrol edilir.";
            window = "Açık iadeler";
        }
        // The key tells a round of Stok ve Fiyat Kontrolü from the 15-minute retry pass (JobFailureAlertPolicy.JobName).
        else if (type.Contains("STOCK_RECONCILIATION", StringComparison.Ordinal) && job.JobDedupKey.StartsWith(FullStockReconcilePolicy.DedupPrefix, StringComparison.Ordinal))
        {
            mode = "COMPREHENSIVE";
            label = "Stok ve fiyat kontrolü turu";
            detail = "Stok ve Fiyat Kontrolü bağlantının tekliflerini turlar hâlinde işler; bu iş turlardan biridir.";
            window = "Bağlantının teklifleri";
        }
        else if (type.Contains("STOCK_RECONCILIATION", StringComparison.Ordinal))
        {
            mode = "QUICK";
            label = "Bekleyen stok ve fiyat gönderimi";
            detail = "Pazaryerine henüz gitmemiş ya da sonucu belirsiz kalmış stok ve fiyatlar yeniden gönderilir; pazaryerinden okuma yapılmaz.";
            window = "Gönderilmeyi bekleyen teklifler";
        }
        else if (type.Contains("PRODUCT_SYNC", StringComparison.Ordinal))
        {
            mode = "FULL";
            label = "Tam ürün taraması";
            detail = "Pazaryerindeki erişilebilir katalog ürünleri ve varyantları baştan okunur.";
            window = "Erişilebilir tüm katalog";
        }
        else if (type.Contains("REFERENCE_SYNC", StringComparison.Ordinal))
        {
            mode = "FULL";
            label = "Tam referans taraması";
            detail = "Seçilen kategori, marka veya özellik referansları sayfa sayfa yenilenir.";
            window = "Erişilebilir tüm referans kayıtları";
        }

        var resourceType = ScheduledResourceType(job.JobDedupKey);
        var scheduledPrefix = ScheduledPrefix(job.JobDedupKey);
        var policy = resourceType is null || job.ConnectionId is null
            ? null
            : await db.ConnectionSyncPolicies.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.ConnectionId == job.ConnectionId.Value && x.ResourceType == resourceType)
                .Select(x => new { x.IntervalSeconds })
                .FirstOrDefaultAsync(cancellationToken);
        var previous = scheduledPrefix is null
            ? null
            : await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id != job.Id && x.CreatedAt < job.CreatedAt && x.JobDedupKey.StartsWith(scheduledPrefix))
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => (DateTimeOffset?)x.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

        var actualInterval = previous is { } previousAt
            ? job.CreatedAt - previousAt
            : (TimeSpan?)null;
        return new JobScanView(
            mode,
            label,
            detail,
            window,
            policy?.IntervalSeconds,
            policy is null ? null : DurationLabel(TimeSpan.FromSeconds(policy.IntervalSeconds)),
            previous?.ToString("O"),
            actualInterval is { } gap && gap > TimeSpan.Zero ? DurationLabel(gap) : null);
    }

    private async Task<JobOrderContextView?> OrderContext(IntegrationJob job, CancellationToken cancellationToken)
    {
        Guid? orderId = null;
        Guid? packageId = null;
        Guid? invoiceId = null;
        Guid? claimId = null;
        string? externalOrderId = null;
        string? externalPackageId = null;

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(job.PayloadJson);
            var root = document.RootElement;
            orderId = GuidValue(root, "orderId");
            packageId = GuidValue(root, "packageId");
            invoiceId = GuidValue(root, "invoiceId");
            claimId = GuidValue(root, "claimId");
            externalOrderId = StringValue(root, "externalOrderId");
            externalPackageId = StringValue(root, "externalPackageId");
        }
        catch (System.Text.Json.JsonException) { }

        if (invoiceId is { } invoiceGuid && (orderId is null || packageId is null))
        {
            var invoice = await db.Invoices.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id == invoiceGuid)
                .Select(x => new { x.OrderId, x.PackageId })
                .SingleOrDefaultAsync(cancellationToken);
            if (invoice is not null)
            {
                orderId ??= invoice.OrderId;
                packageId ??= invoice.PackageId;
            }
        }

        string? cargoProvider = null;
        string? cargoTrackingNumber = null;
        if (packageId is { } packageGuid)
        {
            var package = await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id == packageGuid)
                .Select(x => new { x.OrderId, x.ExternalPackageId, x.CargoProviderExternalId, x.CargoTrackingNumber })
                .SingleOrDefaultAsync(cancellationToken);
            if (package is not null)
            {
                orderId ??= package.OrderId;
                externalPackageId ??= package.ExternalPackageId;
                cargoProvider = package.CargoProviderExternalId;
                cargoTrackingNumber = package.CargoTrackingNumber;
            }
        }

        if (claimId is { } claimGuid)
        {
            var claimOrderId = await db.ReturnClaims.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id == claimGuid)
                .Select(x => x.OrderId)
                .SingleOrDefaultAsync(cancellationToken);
            if (claimOrderId != Guid.Empty) orderId ??= claimOrderId;
        }

        // Trendyol's "0" placeholder names no single package: several awaiting-payment orders hold it.
        if (orderId is null && !string.IsNullOrWhiteSpace(externalPackageId) && !ShipmentPackageSupersession.IsPlaceholder(externalPackageId))
        {
            var package = await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.ExternalPackageId == externalPackageId)
                .Select(x => new { x.OrderId, x.CargoProviderExternalId, x.CargoTrackingNumber })
                .SingleOrDefaultAsync(cancellationToken);
            if (package is not null)
            {
                orderId = package.OrderId;
                cargoProvider ??= package.CargoProviderExternalId;
                cargoTrackingNumber ??= package.CargoTrackingNumber;
            }
        }

        var order = orderId is { } localOrderId
            ? await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == job.TenantId && x.Id == localOrderId, cancellationToken)
            : !string.IsNullOrWhiteSpace(externalOrderId)
                ? await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == job.TenantId && (job.ConnectionId == null || x.ConnectionId == job.ConnectionId) && x.ExternalOrderId == externalOrderId, cancellationToken)
                : null;
        if (order is null) return null;

        var lineCount = await db.OrderLines.AsNoTracking().CountAsync(x => x.TenantId == job.TenantId && x.OrderId == order.Id, cancellationToken);
        return new JobOrderContextView(order.Id, order.OrderNumber, order.ExternalOrderId, order.DerivedStatus, order.Currency, order.NetAmount,
            order.OrderedAt, externalPackageId, cargoProvider, cargoTrackingNumber, CustomerName(order.CustomerSnapshotJson), lineCount);
    }

    // Jobs of the shared Trendyol job types also run for n11 connections, so the marketplace shown to
    // the operator comes from the connection when the job type does not name one.
    internal async Task<Dictionary<Guid, string>> ConnectionPlatformsAsync(Guid tenantId, IReadOnlyCollection<IntegrationJob> jobs, CancellationToken cancellationToken)
    {
        var connectionIds = jobs.Where(job => job.ConnectionId.HasValue).Select(job => job.ConnectionId!.Value).Distinct().ToArray();
        if (connectionIds.Length == 0) return [];
        return await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connectionIds.Contains(connection.Id))
            .Select(connection => new { connection.Id, connection.PlatformCode })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.PlatformCode, cancellationToken);
    }
}
