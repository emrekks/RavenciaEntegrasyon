using System.Runtime.CompilerServices;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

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
    public const string FieldIndex = "UX_attribute_mappings_field";
    public const string LocalFieldIndex = "UX_attribute_mappings_local_remote_scope";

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

    // A catalog import at a field (CatalogAttributeService.EnsureAttributeMappingAsync), with the imported attribute's own
    // mapping of it when there is one. True: do not map it. The import never removes a mapping, so a field another attribute
    // has (saved, or added in this run) stays with it and nothing is picked for the person.
    // The warning (ATTRIBUTE_FIELD_TAKEN, one per field and imported attribute) follows the field's holder:
    //   - the holder is a person's choice (MANUAL, TEMPLATE), a row that holds nothing, or nobody yet: no attribute is kept
    //     out by an import, so every warning of the field closes;
    //   - the holder is an import's own mapping: only the warning of the attribute holding the field closes (it is no longer
    //     kept out), and the attribute kept out gets or keeps its own. The others are left alone, so two attributes of one
    //     field never close each other's warning and the end state does not depend on the order they come in.
    // A warning the owner closed (USER) stays closed; one closed by itself or by retention (AUTO, STALE) opens again.
    public static async Task<bool> ImportLeavesFieldAsync(AppDbContext db, DateTimeOffset now, Guid tenantId, Guid connectionId, ReferenceItem remoteCategory,
        ReferenceItem remoteAttribute, AttributeDefinition attribute, AttributeMapping? ownMapping, CancellationToken cancellationToken)
    {
        var (scope, field) = (remoteCategory.ExternalId, remoteAttribute.ExternalId);
        var prefix = $"attribute-field-taken:{connectionId}:{scope}:{field}:";
        var key = prefix + attribute.Id.ToString("N");
        await LoadWarningsAsync(db, tenantId, cancellationToken);
        var other = ownMapping is not null ? null : db.AttributeMappings.Local
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.ExternalId == field && x.LocalId != attribute.Id
                    && db.Entry(x).State != EntityState.Deleted)
                .FirstOrDefault()
            ?? await db.AttributeMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.ExternalId == field && x.LocalId != attribute.Id)
                .OrderBy(x => x.Id)
                .FirstOrDefaultAsync(cancellationToken);
        // The field's holder: the imported attribute's own mapping (this import verifies it again on the current list), another
        // row, or, when the field is free, the mapping this import is about to open (an import's).
        var holder = ownMapping ?? other;
        var importHolds = holder is null || holder.Source == MappingSources.Import
            && (holder == ownMapping || db.Entry(holder).State == EntityState.Added || await Holding(db, tenantId, connectionId, scope).AnyAsync(x => x.Id == holder.Id, cancellationToken));
        foreach (var warning in db.OperationalIssues.Local.Where(x => x.TenantId == tenantId && x.Code == ImportFieldTakenCode && x.Status != IssueStatus.Resolved
            && x.DedupeKey.StartsWith(prefix, StringComparison.Ordinal) && (!importHolds || other is null && x.DedupeKey == key)))
            IssueRecorder.Close(warning, now);
        if (other is null) return false;
        if (!importHolds) return true;
        var own = db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key);
        if (own is { Status: IssueStatus.Resolved, ResolutionKind: OperationalIssueKinds.ResolvedUser }) return true;
        var holderName = db.AttributeDefinitions.Local.FirstOrDefault(x => x.Id == other.LocalId)?.Name
            ?? (await AttributeFieldConflict.AttributeNamesAsync(db, tenantId, [other.LocalId], cancellationToken))[0];
        var summary = $"{await PlatformNameAsync(db, tenantId, connectionId, cancellationToken)}, {remoteCategory.Name.Trim()} kategorisi: '{remoteAttribute.Name.Trim()}' alanı zaten "
            + $"'{holderName.Trim()}' panel özelliğine eşli; içe aktarma '{attribute.Name.Trim()}' özelliğini bu alana eşlemedi. Hangisinin kalacağını kategori alanları penceresinde seçin.";
        await new IssueRecorder(db).RecordAsync(tenantId, key, ImportFieldTakenCode, summary, now, cancellationToken);
        return true;
    }

    // The mapping save's write. A writer that came between the save's checks and its write (another tab, an import) makes the
    // database refuse it on one of the attribute mapping indexes: the person is told as the checks would have told them (the
    // field and the attribute holding it, or that the record changed meanwhile), never a 500. Null: saved.
    public static async Task<ServiceResult<CatalogMappingView>?> SaveMappingAsync(AppDbContext db, bool attributeMapping, Guid tenantId, Guid connectionId, Guid localId,
        string scope, string externalId, string fieldName, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException exception) when (attributeMapping && exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } unique
            && unique.ConstraintName is FieldIndex or LocalFieldIndex)
        {
            db.ChangeTracker.Clear();
            var holder = await db.AttributeMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.ExternalId == externalId)
                .OrderBy(x => x.LocalId == localId).ThenBy(x => x.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (holder is null || holder.LocalId == localId)
                return ServiceResult<CatalogMappingView>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 409);
            var holderName = (await AttributeFieldConflict.AttributeNamesAsync(db, tenantId, [holder.LocalId], cancellationToken))[0];
            var categoryName = await AttributeFieldConflict.CategoryNameAsync(db, tenantId, connectionId, scope, cancellationToken);
            var message = AttributeFieldConflict.TakenMessage(await PlatformNameAsync(db, tenantId, connectionId, cancellationToken), categoryName, fieldName, holderName);
            return ServiceResult<CatalogMappingView>.Fail(AttributeFieldConflict.Code, message, 409, AttributeFieldConflict.Fields(externalId, scope, [holder.LocalId, localId]));
        }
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
