using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Who holds a marketplace field of a category. Two panel attributes on one field would send two values for it, which
// every publication refuses (AttributeFieldConflict; owner, 17 Dec 2026), so neither a mapping save nor a catalog import
// puts a second attribute on a field. One panel attribute on several fields is allowed (Web Color beside Renk; Kalıp on
// Hepsiburada's "Kalıp" and "Kesim Kalıbı"): nothing here looks at an attribute's other fields.
internal static class AttributeFieldHolders
{
    public const string ImportFieldTakenCode = "ATTRIBUTE_FIELD_TAKEN";

    // A mapping save (ReferenceDataService.UpsertMappingAsync): refused when another attribute holds the field, naming the
    // field and that attribute. The attribute the person takes the field from (ReplacesLocalId, at the version they saw) is
    // removed in the same save, its removal remembered as DeleteMappingAsync does; the caller drops it from the template
    // after the save.
    public static async Task<(ServiceResult<CatalogMappingView>? Refusal, AttributeMapping? Replaced)> TakeForSaveAsync(AppDbContext db, DateTimeOffset now, Guid tenantId,
        UpsertCatalogMappingCommand command, Guid localId, string scope, string externalId, string fieldName, CancellationToken cancellationToken)
    {
        var holders = await db.AttributeMappings
            .Where(x => x.TenantId == tenantId && x.ConnectionId == command.ConnectionId && x.ScopeExternalId == scope && x.ExternalId == externalId
                && x.LocalId != localId && x.Status == "VERIFIED")
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var replaced = command.ReplacesLocalId is Guid replacesId ? holders.FirstOrDefault(x => x.LocalId == replacesId) : null;
        if (replaced is not null && replaced.Version != command.ReplacesVersion)
            return (ServiceResult<CatalogMappingView>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412), null);
        if (holders.FirstOrDefault(x => x != replaced) is { } holder)
        {
            var holderName = (await AttributeFieldConflict.AttributeNamesAsync(db, tenantId, [holder.LocalId], cancellationToken))[0];
            var categoryName = await AttributeFieldConflict.CategoryNameAsync(db, tenantId, command.ConnectionId, scope, cancellationToken);
            var message = AttributeFieldConflict.TakenMessage(await PlatformNameAsync(db, tenantId, command.ConnectionId, cancellationToken), categoryName, fieldName, holderName);
            return (ServiceResult<CatalogMappingView>.Fail(AttributeFieldConflict.Code, message, 409, AttributeFieldConflict.Fields(externalId, scope, [holder.LocalId, localId])), null);
        }
        if (replaced is not null)
        {
            db.AttributeMappings.Remove(replaced);
            await MappingTemplateFiller.DismissAsync(db, tenantId, command.ConnectionId, MappingTemplateFiller.AttributeKind, scope, replaced.LocalId, now, cancellationToken);
        }
        return (null, replaced);
    }

    // A catalog import about to map a field (CatalogAttributeService.EnsureAttributeMappingAsync): when another attribute,
    // saved or added in this run, holds the field, the import leaves it with that attribute (nothing is picked for the
    // person) and records a warning naming the marketplace, the category, the field and both attributes. True: do not map.
    public static async Task<bool> ImportLeavesFieldAsync(AppDbContext db, DateTimeOffset now, Guid tenantId, Guid connectionId, ReferenceItem remoteCategory,
        ReferenceItem remoteAttribute, AttributeDefinition attribute, CancellationToken cancellationToken)
    {
        var holderId = db.AttributeMappings.Local
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == remoteCategory.ExternalId && x.ExternalId == remoteAttribute.ExternalId
                && x.LocalId != attribute.Id && db.Entry(x).State != EntityState.Deleted)
            .Select(x => (Guid?)x.LocalId)
            .FirstOrDefault()
            ?? await db.AttributeMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == remoteCategory.ExternalId && x.ExternalId == remoteAttribute.ExternalId
                    && x.LocalId != attribute.Id)
                .OrderBy(x => x.Id)
                .Select(x => (Guid?)x.LocalId)
                .FirstOrDefaultAsync(cancellationToken);
        if (holderId is not Guid holder) return false;
        var holderName = db.AttributeDefinitions.Local.FirstOrDefault(x => x.Id == holder)?.Name
            ?? (await AttributeFieldConflict.AttributeNamesAsync(db, tenantId, [holder], cancellationToken))[0];
        var summary = $"{await PlatformNameAsync(db, tenantId, connectionId, cancellationToken)}, {remoteCategory.Name.Trim()} kategorisi: '{remoteAttribute.Name.Trim()}' alanı zaten "
            + $"'{holderName.Trim()}' panel özelliğine eşli; içe aktarma '{attribute.Name.Trim()}' özelliğini bu alana eşlemedi. Hangisinin kalacağını kategori alanları penceresinde seçin.";
        await new IssueRecorder(db).RecordAsync(tenantId, $"attribute-field-taken:{connectionId}:{remoteCategory.ExternalId}:{remoteAttribute.ExternalId}", ImportFieldTakenCode, summary, now, cancellationToken);
        return true;
    }

    private static async Task<string> PlatformNameAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        ListingVerificationPolicy.PlatformName(await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).FirstOrDefaultAsync(cancellationToken));
}
