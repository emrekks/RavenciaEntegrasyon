using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class CatalogService
{
    // The products list's rejection reason: the profile's last one, only while the card's status is a refusal.
    internal static string? PlatformRejectionReason(string? status, string? lastRejectionCode) =>
        status?.Trim().ToUpperInvariant() is "REJECTED" or "PARTIAL_REJECTED" && !string.IsNullOrWhiteSpace(lastRejectionCode)
            ? lastRejectionCode.Trim()
            : null;

    // A variant listing's rejection reason, only while the listing itself is refused.
    internal static string? VariantRejectionReason(string? listingStatus, string? rejectionCode) =>
        listingStatus?.Trim().ToUpperInvariant() == "REJECTED" && !string.IsNullOrWhiteSpace(rejectionCode) ? rejectionCode.Trim() : null;

    internal static bool IsPlatformUpdateInProgress(string? status) => ProductListingHealth.IsUpdateInFlight(status) || status?.Trim().ToUpperInvariant() is
        "QUEUED" or "UPDATE_QUEUED" or "BATCH_SUBMITTED" or "BATCH_IN_PROGRESS" or ProductBatchResultPolicy.ResultUnknownStatus or "CREATE_ACCEPTED" or "IMPORT_SUBMITTED" or "IMPORT_IN_PROGRESS" or "IMPORT_ACCEPTED" or "UPDATE_SUBMITTED" or "UPDATE_IN_PROGRESS" or
        "APPROVAL_PENDING" or "APPROVAL_PARTIAL_PENDING" or "ARCHIVE_QUEUED" or "ARCHIVE_BATCH_SUBMITTED" or "ARCHIVE_RECONCILING" or
        "UNARCHIVE_QUEUED";

    private bool WritesEnabled(string settingsJson) => configuration.GetValue<bool>("FeatureFlags:ExternalWrites") && ConnectionSettings.ExternalWritesEnabled(settingsJson);

    // A manual write goes with both switches on, or on a STAGE connection that skips them (Trendyol's; not Hepsiburada's since 10 Dec 2026).
    private bool ManualWriteSwitchesOpen(PlatformConnection connection) => IntegrationRuntimePolicy.StageSkipsWriteSwitches(connection) || WritesEnabled(connection.SettingsJson);

    private static string? ExternalOperationIdOf(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("ExternalOperationId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<bool> HasHepsiburadaPublicationEvidenceAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        // A STAGE (SIT) connection does not require PRODUCT_WRITE: that evidence is produced by the SIT
        // product import itself. PRICE_WRITE/INVENTORY_WRITE stay required; PRODUCTION requires all three.
        var required = HepsiburadaStageCertificationPolicy.PublicationEvidenceCapabilities(connection);
        var capabilities = await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && required.Contains(x.Code))
            .ToListAsync(cancellationToken);
        return required.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code));
    }

    private async Task<bool> HasShopifyPublicationEvidenceAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var required = new[]
        {
            MarketplaceCapabilities.ProductWrite,
            MarketplaceCapabilities.InventoryWrite,
            MarketplaceCapabilities.PublicationRead,
            MarketplaceCapabilities.PublicationWrite
        };
        var capabilities = await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && required.Contains(x.Code))
            .ToListAsync(cancellationToken);
        return required.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code));
    }

    private static string NormalizeKey(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim())));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // K6: a queued or running job with the same payload is reused. A finished one (blocked, cancelled, dead,
    // manual review, or a succeeded update/archive) gives up its dedup key ("...:retired:{id}") so the same
    // payload can be queued again; before, a Blocked or Cancelled create was returned forever and an update
    // or archive hit the unique (TenantId, JobType, JobDedupKey) index with a 500. A succeeded create is still
    // reused, so the same product payload is never submitted twice.
    private async Task<bool> ReuseOrRetirePublicationJobAsync(IntegrationJob job, string dedup, bool reuseSucceeded, CancellationToken cancellationToken)
    {
        if (job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled || reuseSucceeded && job.Status == JobStatus.Succeeded) return true;
        var retiredKey = $"{dedup}:retired:{job.Id:N}";
        await db.IntegrationJobs
            .Where(x => x.TenantId == job.TenantId && x.Id == job.Id && x.JobDedupKey == dedup)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.JobDedupKey, retiredKey), cancellationToken);
        return false;
    }

    internal const string PublicationWriteInProgressCode = "PUBLICATION_WRITE_IN_PROGRESS";

    internal const string PublicationWriteInProgressMessage = "Ürün için devam eden bir yayın, güncelleme ya da onay kontrolü var. İş bitince yeniden deneyin ya da İşlem Takibi'nden işi iptal edin.";

    // The card's approval check on this connection still runs (PTT AVM excepted: a send there retires it).
    private async Task<bool> ApprovalCheckHoldsCardAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode is null or "PTTAVM") return false;
        var profileId = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(cancellationToken);
        return profileId is { } id && await HasWaitingApprovalCheckAsync(tenantId, connectionId, id, cancellationToken);
    }

    // A product create, update or archive of the card on this connection still queued, running or waiting to retry.
    private Task<bool> HasRunningProductWriteAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken) =>
        db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
            && (x.JobDedupKey.StartsWith($"product-create:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-update:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-archive:{connectionId:N}:{productId:N}:")), cancellationToken);

    // The product writes (connection, product) and approval checks (connection, listing profile) still queued, running or
    // waiting on these connections, read once for a bulk publication (from their dedup keys, "<kind>:<connection>:<id>:...").
    private async Task<(HashSet<(Guid, Guid)> Writes, HashSet<(Guid, Guid)> Checks)> RunningPublicationWorkAsync(Guid tenantId, IReadOnlyCollection<Guid> connectionIds, CancellationToken cancellationToken)
    {
        var keys = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != null && connectionIds.Contains(x.ConnectionId.Value)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
                && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive || x.JobType == MarketplaceJobTypes.ProductApprovalReconcile))
            .Select(x => x.JobDedupKey)
            .ToListAsync(cancellationToken);
        var writes = new HashSet<(Guid, Guid)>();
        var checks = new HashSet<(Guid, Guid)>();
        foreach (var parts in keys.Select(key => key.Split(':')))
        {
            if (parts.Length < 3 || !Guid.TryParseExact(parts[1], "N", out var connection) || !Guid.TryParseExact(parts[2], "N", out var id)) continue;
            if (parts[0] is "product-create" or "product-update" or "product-archive") writes.Add((connection, id));
            else if (parts[0] == "product-approval") checks.Add((connection, id));
        }
        return (writes, checks);
    }

    // An approval check of the card's listing on this connection still queued, running or waiting for its next read.
    private Task<bool> HasWaitingApprovalCheckAsync(Guid tenantId, Guid connectionId, Guid profileId, CancellationToken cancellationToken) =>
        db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
            && x.JobDedupKey.StartsWith($"product-approval:{connectionId:N}:{profileId:N}:"), cancellationToken);

    // A card sent again stops its waiting approval checks: they follow the earlier send (a family whose variants PTT AVM
    // never added waits seven days for nothing) and would mark the card while the new send is out. Their dedup key is
    // freed so the new send's own check can be queued under it.
    private async Task RetireWaitingApprovalChecksAsync(Guid tenantId, Guid connectionId, Guid profileId, CancellationToken cancellationToken)
    {
        var prefix = $"product-approval:{connectionId:N}:{profileId:N}:";
        var waiting = await db.IntegrationJobs
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
                && x.JobDedupKey.StartsWith(prefix) && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var check in waiting)
        {
            Jobs.JobStateMachine.Cancel(db, check, now, "PRODUCT_APPROVAL_SUPERSEDED", "Ürün yeniden gönderildi; eski onay kontrolü kapatıldı.", Jobs.JobEvent.Publish);
            check.JobDedupKey = $"{check.JobDedupKey}:resent:{check.Id:N}";
        }
    }

    // A concurrent request that queued the same payload first wins; its job is returned instead of a 500.
    private async Task<ServiceResult<Guid>> SavePublicationJobAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, Guid tenantId, string jobType, string dedup, Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(jobId);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            var concurrent = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == jobType && x.JobDedupKey == dedup, cancellationToken);
            if (concurrent is not null) return ServiceResult<Guid>.Ok(concurrent.Id);
            throw;
        }
    }

    private static string JobWire(JobStatus value) => value switch { JobStatus.RetryScheduled => "RETRY_SCHEDULED", JobStatus.ManualReview => "MANUAL_REVIEW", _ => value.ToString().ToUpperInvariant() };

    private Task<List<Guid>> ProductFamilyProductIdsAsync(Guid tenantId, Product product, CancellationToken cancellationToken) =>
        ProductFamilyProductIdsAsync(tenantId, product.Id, product.BrandId, product.FamilyId, cancellationToken);

    private Task<List<Guid>> ProductFamilyProductIdsAsync(Guid tenantId, CatalogCard product, CancellationToken cancellationToken) =>
        ProductFamilyProductIdsAsync(tenantId, product.Id, product.BrandId, product.FamilyId, cancellationToken);

    private async Task<List<Guid>> ProductFamilyProductIdsAsync(Guid tenantId, Guid productId, Guid? brandId, Guid? familyId, CancellationToken cancellationToken)
    {
        var modelCode = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ModelCode != null)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => x.ModelCode)
            .FirstOrDefaultAsync(cancellationToken);
        var ids = await VisibleFamilyProductIdsAsync(tenantId, brandId, modelCode, cancellationToken, familyId);
        if (!ids.Contains(productId)) ids.Add(productId);
        return ids;
    }

    // D9: the visible products of the same brand whose model code has the same key. With the opened card's model
    // (Model Kaydı Faz 1, familyId): the model's linked cards, plus the rule's unlinked ones, less a card of another model.
    private async Task<List<Guid>> VisibleFamilyProductIdsAsync(Guid tenantId, Guid? brandId, string? modelCode, CancellationToken cancellationToken, Guid? familyId = null)
    {
        var ruleIds = await ProductFamilyScope.ProductIdsAsync(db, tenantId, brandId, modelCode,
            from siblingVariant in db.ProductVariants.AsNoTracking()
            join siblingProduct in VisibleProducts(tenantId) on siblingVariant.ProductId equals siblingProduct.Id
            select siblingVariant,
            cancellationToken);
        return await ProductModelLinks.FamilyAwareAsync(db, tenantId, familyId, ruleIds, VisibleProducts(tenantId), cancellationToken);
    }
}
