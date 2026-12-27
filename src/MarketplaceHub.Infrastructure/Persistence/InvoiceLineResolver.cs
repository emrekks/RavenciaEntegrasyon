using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed class InvoiceLineResolver(AppDbContext db, TimeProvider timeProvider, IInvoiceProviderPort invoiceProvider,
    [FromKeyedServices(InvoicingBillingService.TaxIdentityProtectorPurpose)] IDataProtector taxProtector)
{
    internal static bool TryResolvePackageInvoiceLines(
        IReadOnlyList<OrderLine> sourceLines,
        IReadOnlyList<PackageLineAllocation> allocationEvents,
        Guid selectedPackageId,
        int activePackageCount,
        out List<OrderLine> invoiceLines,
        out Dictionary<Guid, decimal>? quantities,
        out string? error)
    {
        quantities = null;
        error = null;
        var remainingByLine = sourceLines.ToDictionary(line => line.Id, line => line.OrderedQuantity - line.CancelledQuantity);
        if (remainingByLine.Values.Any(remaining => remaining < 0))
        {
            invoiceLines = [];
            error = "Sipariş satırındaki iptal miktarı satın alınan adetten büyük. Paket dağılımı düzeltilmeden fatura kesilmedi.";
            return false;
        }

        var latest = allocationEvents
            .GroupBy(item => new { item.PackageId, item.OrderLineId })
            .Select(group => group.OrderByDescending(item => InvoiceBillingRules.EventSequence(item.SourceEventId))
                .ThenByDescending(item => item.SourceEventId, StringComparer.Ordinal).First())
            .ToArray();
        if (latest.Any(item => !remainingByLine.ContainsKey(item.OrderLineId)))
        {
            invoiceLines = [];
            error = "Paket dağılımında siparişe ait olmayan ürün satırı var. Yeniden eşitlemeden fatura kesilmedi.";
            return false;
        }
        if (latest.Any(item => item.AllocatedQuantity < 0 || item.AllocatedQuantity > remainingByLine[item.OrderLineId]))
        {
            invoiceLines = [];
            error = "Paket ürün adedi kalan sipariş adediyle uyuşmuyor. Dağılım düzeltilmeden fatura kesilmedi.";
            return false;
        }
        if (latest.GroupBy(item => item.OrderLineId).Any(group => group.Sum(item => item.AllocatedQuantity) > remainingByLine[group.Key]))
        {
            invoiceLines = [];
            error = "Paketler arasındaki ürün adetleri sipariş miktarını aşıyor. Dağılım düzeltilmeden fatura kesilmedi.";
            return false;
        }

        var selectedQuantities = latest.Where(item => item.PackageId == selectedPackageId)
            .ToDictionary(item => item.OrderLineId, item => item.AllocatedQuantity);
        var selectedLines = sourceLines.Where(line => remainingByLine[line.Id] > 0 && selectedQuantities.GetValueOrDefault(line.Id) > 0).ToList();
        if (selectedLines.Count > 0)
        {
            quantities = selectedQuantities;
            invoiceLines = selectedLines;
            return true;
        }
        if (activePackageCount > 1)
        {
            invoiceLines = [];
            error = "Sipariş birden fazla pakete ayrılmış ancak seçili paketin ürün dağılımı kayıtlı değil. Tekrar eşitlemeden fatura kesilmedi.";
            return false;
        }

        invoiceLines = sourceLines.Where(line => remainingByLine[line.Id] > 0).ToList();
        if (invoiceLines.Count == 0)
        {
            error = "Seçilen pakette faturalanabilir ürün satırı bulunamadı.";
            return false;
        }
        return true;
    }

    // The latest allocation event of each package line (the one with the highest event sequence).
    internal static PackageLineAllocation[] LatestAllocations(IEnumerable<PackageLineAllocation> allocationEvents) => allocationEvents
        .GroupBy(item => new { item.PackageId, item.OrderLineId })
        .Select(group => group.OrderByDescending(item => InvoiceBillingRules.EventSequence(item.SourceEventId))
            .ThenByDescending(item => item.SourceEventId, StringComparer.Ordinal).First()).ToArray();

    internal static bool TryResolveWholeOrderInvoiceLines(
        IReadOnlyList<OrderLine> sourceLines,
        IReadOnlyList<PackageLineAllocation> allocationEvents,
        IReadOnlyCollection<Guid> activePackageIds,
        out List<OrderLine> invoiceLines,
        out string? error)
    {
        error = null;
        var remainingByLine = sourceLines.ToDictionary(line => line.Id, line => line.OrderedQuantity - line.CancelledQuantity);
        if (remainingByLine.Values.Any(remaining => remaining < 0))
        {
            invoiceLines = [];
            error = "Sipariş satırındaki iptal miktarı satın alınan adetten büyük. Paket dağılımı düzeltilmeden fatura kesilmedi.";
            return false;
        }

        var activeIds = activePackageIds.ToHashSet();
        var latest = LatestAllocations(allocationEvents.Where(item => activeIds.Contains(item.PackageId)));
        if (latest.Any(item => !remainingByLine.ContainsKey(item.OrderLineId)
            || item.AllocatedQuantity < 0 || item.AllocatedQuantity > remainingByLine.GetValueOrDefault(item.OrderLineId)))
        {
            invoiceLines = [];
            error = "Paket ürün adetleri sipariş satırlarıyla uyuşmuyor. Dağılım düzeltilmeden fatura kesilmedi.";
            return false;
        }
        if (activeIds.Count > 1 && sourceLines.Any(line =>
            latest.Where(item => item.OrderLineId == line.Id).Sum(item => item.AllocatedQuantity) != remainingByLine[line.Id]))
        {
            invoiceLines = [];
            error = "Çok paketli siparişte paketlere dağıtılan miktarlar sipariş satırlarını tam karşılamıyor. Yeniden eşitlemeden fatura kesilmedi.";
            return false;
        }

        invoiceLines = sourceLines.Where(line => remainingByLine[line.Id] > 0).ToList();
        if (invoiceLines.Count > 0) return true;
        error = "Siparişte faturalanabilir pozitif miktarlı kalem bulunamadı.";
        return false;
    }

    internal async Task<LegalEntityProfile> ProviderManagedProfile(Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken)
    {
        var existing = await db.LegalEntityProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Title == $"EFATURAM_PROVIDER:{providerConnectionId:N}", cancellationToken);
        if (existing is not null) return existing;
        var now = timeProvider.GetUtcNow(); var profile = new LegalEntityProfile
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Title = $"EFATURAM_PROVIDER:{providerConnectionId:N}",
            ProtectedTaxId = taxProtector.Protect("PROVIDER_MANAGED"),
            MaskedTaxId = "E-Faturam",
            AddressSnapshotJson = "{}",
            ContactSnapshotJson = "{}",
            Status = "ACTIVE",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        db.LegalEntityProfiles.Add(profile); await db.SaveChangesAsync(cancellationToken); return profile;
    }

    internal async Task<InvoicePolicy> ManualPackagePolicy(Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken)
    {
        var existing = await db.InvoicePolicies.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProviderConnectionId == providerConnectionId, cancellationToken);
        if (existing is not null) return existing;
        var now = timeProvider.GetUtcNow(); var policy = new InvoicePolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ProviderConnectionId = providerConnectionId,
            TriggerState = "MANUAL_CONFIRMED",
            PackageScope = "SHIPMENT_PACKAGE",
            DueRule = "IMMEDIATE",
            RoundingRule = "LINE_HALF_AWAY_FROM_ZERO",
            AdjustmentRule = "REJECT_OVER_ONE_KURUS",
            AutoSubmit = false,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        db.InvoicePolicies.Add(policy); await db.SaveChangesAsync(cancellationToken); return policy;
    }

    // The sale gates read from the order as it is now, so a draft created before a gate existed is stopped too.
    internal async Task<InvoiceIssueRefusal?> SaleIssueRefusalAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId)
            .Select(x => new { x.CustomerSnapshotJson, x.InvoiceAddressSnapshotJson, x.ConnectionId, x.StoreFrontCode }).SingleOrDefaultAsync(cancellationToken);
        if (order is null) return InvoiceIssuePolicy.Refusal(invoice.InvoiceType, invoice.Currency, MicroExportRule.Classify(null, null, null));
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == order.ConnectionId)
            .Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (await InvoicePreIssueCheck.HasUnreadableLinesAsync(db, tenantId, invoice.OrderId, cancellationToken))
            return InvoiceIssuePolicy.OrderLineUnreadableFor(platformCode);
        // An order whose every package was cancelled is never approved or sent again, whatever is recorded on it (owner, 23 Dec 2026).
        if (invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId is null
            && await InvoiceNoInvoiceDueReader.EveryPackageCancelledAsync(db, tenantId, invoice.OrderId, cancellationToken))
            return InvoiceIssuePolicy.OrderCancelledForGood;
        // A fully returned order is approved only with the owner's "Yine de Kes" recorded on the invoice (1 Dec 2026).
        if (invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId is null && invoice.NoInvoiceDueAcknowledgedAt is null
            && await InvoicePreIssueCheck.IsFullyReturnedAsync(db, tenantId, invoice.OrderId, cancellationToken))
            return InvoiceIssuePolicy.OrderFullyReturned;
        // Returned or cancelled units the owner included count only while they are the units he was asked about (27 Dec 2026).
        if (!await InvoiceSaleChoice.KeptChoicesStandAsync(db, invoice, cancellationToken)) return InvoicePreIssueCheck.Changed(InvoiceRemovedUnitChoicePolicy.ChangedDetail);
        var recipient = await EInvoiceRecipientResolver.ResolveAsync(invoiceProvider,
            new AdapterContext(tenantId, invoice.ProviderConnectionId, "invoice-submit-gate", $"invoice-submit-gate:{invoice.Id:N}", timeProvider.GetUtcNow().AddMinutes(1)),
            platformCode, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, fresh: false, cancellationToken);
        return InvoiceIssuePolicy.Refusal(invoice.InvoiceType, invoice.Currency, MicroExportRule.Classify(platformCode, order.StoreFrontCode, order.CustomerSnapshotJson), recipient);
    }
}
