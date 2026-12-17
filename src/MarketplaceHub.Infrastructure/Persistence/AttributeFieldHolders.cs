using System.Runtime.CompilerServices;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Who holds a marketplace field of a category. Two panel attributes on one field would send two values for it, which
// every publication refuses (AttributeFieldConflict; owner, 17 Dec 2026); the database keeps one attribute per field
// (UX_attribute_mappings_field). One panel attribute on several fields is allowed (Web Color beside Renk; Kalıp on
// Hepsiburada's "Kalıp" and "Kesim Kalıbı"): nothing here looks at an attribute's other fields.
//
// A field is HELD by a mapping that counts: verified, on the category's current field list, of an active panel attribute
// (Holding). A row that does not count (an older list, not verified, an archived attribute) holds nothing: a person's save
// takes its place, it never blocks one.
internal static class AttributeFieldHolders
{
    public const string ImportFieldTakenCode = "ATTRIBUTE_FIELD_TAKEN";

    // The tenants whose import warnings this unit of work has read (once, then kept tracked).
    private static readonly ConditionalWeakTable<AppDbContext, HashSet<Guid>> LoadedWarnings = [];

    // The mappings of a category that hold their field.
    public static IQueryable<AttributeMapping> Holding(AppDbContext db, Guid tenantId, Guid connectionId, string categoryExternalId) =>
        from mapping in db.AttributeMappings.AsNoTracking()
        join snapshot in db.ReferenceSnapshots.AsNoTracking() on mapping.SnapshotId equals snapshot.Id
        join attribute in db.AttributeDefinitions.AsNoTracking() on mapping.LocalId equals attribute.Id
        where mapping.TenantId == tenantId && mapping.ConnectionId == connectionId && mapping.ScopeExternalId == categoryExternalId && mapping.Status == "VERIFIED"
            && snapshot.TenantId == tenantId && snapshot.ConnectionId == connectionId && snapshot.ResourceType == "CATEGORY_ATTRIBUTES"
            && snapshot.ScopeExternalId == categoryExternalId && snapshot.IsCurrent
            && attribute.TenantId == tenantId && attribute.IsActive
        select mapping;

    // A mapping save (ReferenceDataService.UpsertMappingAsync): refused when another attribute holds the field, naming the
    // field and that attribute, unless it is the attribute the person takes the field from (ReplacesLocalId, at the version
    // they saw). That row and any other row of the field that holds nothing go in the same save, each removal remembered as
    // DeleteMappingAsync does; the caller drops them from the template after the save.
    public static async Task<(ServiceResult<CatalogMappingView>? Refusal, IReadOnlyList<AttributeMapping> Removed)> TakeForSaveAsync(AppDbContext db, DateTimeOffset now,
        Guid tenantId, UpsertCatalogMappingCommand command, Guid localId, string scope, string externalId, string fieldName, CancellationToken cancellationToken)
    {
        var onField = await db.AttributeMappings
            .Where(x => x.TenantId == tenantId && x.ConnectionId == command.ConnectionId && x.ScopeExternalId == scope && x.ExternalId == externalId && x.LocalId != localId)
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);
        if (onField.Count == 0) return (null, []);
        var holding = await Holding(db, tenantId, command.ConnectionId, scope).Where(x => x.ExternalId == externalId && x.LocalId != localId).Select(x => x.Id).ToListAsync(cancellationToken);
        var replaced = command.ReplacesLocalId is Guid replacesId ? onField.FirstOrDefault(x => x.LocalId == replacesId) : null;
        if (replaced is not null && replaced.Version != command.ReplacesVersion)
            return (ServiceResult<CatalogMappingView>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412), []);
        if (onField.FirstOrDefault(x => x != replaced && holding.Contains(x.Id)) is { } holder)
        {
            var holderName = (await AttributeFieldConflict.AttributeNamesAsync(db, tenantId, [holder.LocalId], cancellationToken))[0];
            var categoryName = await AttributeFieldConflict.CategoryNameAsync(db, tenantId, command.ConnectionId, scope, cancellationToken);
            var message = AttributeFieldConflict.TakenMessage(await PlatformNameAsync(db, tenantId, command.ConnectionId, cancellationToken), categoryName, fieldName, holderName);
            return (ServiceResult<CatalogMappingView>.Fail(AttributeFieldConflict.Code, message, 409, AttributeFieldConflict.Fields(externalId, scope, [holder.LocalId, localId])), []);
        }
        foreach (var row in onField)
        {
            db.AttributeMappings.Remove(row);
            await MappingTemplateFiller.DismissAsync(db, tenantId, command.ConnectionId, MappingTemplateFiller.AttributeKind, scope, row.LocalId, now, cancellationToken);
        }
        return (null, onField);
    }

    // A catalog import at a field (CatalogAttributeService.EnsureAttributeMappingAsync). True: do not map it. The import never
    // removes a mapping, so a field another attribute has (saved, or added in this run) stays with it and nothing is picked
    // for the person. It is worth a warning (ATTRIBUTE_FIELD_TAKEN, one per field and imported attribute) only while the
    // field's holder is an import's own mapping: a person's choice (MANUAL, TEMPLATE) is the owner's decision, not a problem,
    // and a row that holds nothing shows in the category fields window. The warning closes by itself when the imported
    // attribute holds the field or the field's holder is no longer an import's, and one the owner closed is not opened again.
    public static async Task<bool> ImportLeavesFieldAsync(AppDbContext db, DateTimeOffset now, Guid tenantId, Guid connectionId, ReferenceItem remoteCategory,
        ReferenceItem remoteAttribute, AttributeDefinition attribute, bool holdsField, CancellationToken cancellationToken)
    {
        var (scope, field) = (remoteCategory.ExternalId, remoteAttribute.ExternalId);
        var prefix = $"attribute-field-taken:{connectionId}:{scope}:{field}:";
        await LoadWarningsAsync(db, tenantId, cancellationToken);
        var other = holdsField ? null : db.AttributeMappings.Local
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.ExternalId == field && x.LocalId != attribute.Id
                    && db.Entry(x).State != EntityState.Deleted)
                .FirstOrDefault()
            ?? await db.AttributeMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.ExternalId == field && x.LocalId != attribute.Id)
                .OrderBy(x => x.Id)
                .FirstOrDefaultAsync(cancellationToken);
        var importHolds = other is not null && other.Source == MappingSources.Import
            && (db.Entry(other).State == EntityState.Added || await Holding(db, tenantId, connectionId, scope).AnyAsync(x => x.Id == other.Id, cancellationToken));
        var key = prefix + attribute.Id.ToString("N");
        foreach (var stale in db.OperationalIssues.Local.Where(x => x.TenantId == tenantId && x.Code == ImportFieldTakenCode && x.Status != IssueStatus.Resolved
            && x.DedupeKey.StartsWith(prefix, StringComparison.Ordinal) && !(importHolds && x.DedupeKey == key)))
            IssueRecorder.Close(stale, now);
        if (!importHolds) return other is not null;
        var warning = db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key);
        if (warning is { Status: IssueStatus.Resolved } && warning.ResolutionKind != OperationalIssueKinds.ResolvedAuto) return true;
        var holderName = db.AttributeDefinitions.Local.FirstOrDefault(x => x.Id == other!.LocalId)?.Name
            ?? (await AttributeFieldConflict.AttributeNamesAsync(db, tenantId, [other!.LocalId], cancellationToken))[0];
        var summary = $"{await PlatformNameAsync(db, tenantId, connectionId, cancellationToken)}, {remoteCategory.Name.Trim()} kategorisi: '{remoteAttribute.Name.Trim()}' alanı zaten "
            + $"'{holderName.Trim()}' panel özelliğine eşli; içe aktarma '{attribute.Name.Trim()}' özelliğini bu alana eşlemedi. Hangisinin kalacağını kategori alanları penceresinde seçin.";
        await new IssueRecorder(db).RecordAsync(tenantId, key, ImportFieldTakenCode, summary, now, cancellationToken);
        return true;
    }

    // The tenant's import warnings, read once per unit of work and kept tracked, so each field after the first asks nothing.
    private static async Task LoadWarningsAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var loaded = LoadedWarnings.GetOrCreateValue(db);
        if (loaded.Contains(tenantId)) return;
        await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Code == ImportFieldTakenCode).LoadAsync(cancellationToken);
        loaded.Add(tenantId);
    }

    private static async Task<string> PlatformNameAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        ListingVerificationPolicy.PlatformName(await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).FirstOrDefaultAsync(cancellationToken));
}
