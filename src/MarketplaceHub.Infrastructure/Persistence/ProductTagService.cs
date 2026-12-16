using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürün etiketleri: the tenant's tags (list with counts, create, rename, delete) and their assignment to the models of the
// given cards. Every read and write carries the tenant; an assignment is set-based (one read of the models, one insert, one
// delete) in one transaction, however many cards it names. Nothing here reaches a marketplace or a model's fields.
public sealed class ProductTagService(AppDbContext db, TimeProvider timeProvider)
{
    public async Task<ProductTagListView> ListAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var rows = await db.Set<ProductTag>().AsNoTracking().Where(tag => tag.TenantId == tenantId)
            .Select(tag => new
            {
                tag.Id,
                tag.Name,
                tag.UpdatedAt,
                Models = db.Set<ProductModelTag>().Count(link => link.TenantId == tenantId && link.TagId == tag.Id)
            })
            .ToListAsync(cancellationToken);
        return new([.. rows.OrderBy(row => row.Name, ProductTagOrder.Names).ThenBy(row => row.Id).Select(row => new ProductTagView(row.Id, row.Name, row.Models, row.UpdatedAt))]);
    }

    public async Task<ServiceResult<ProductTagView>> CreateAsync(Guid tenantId, SaveProductTagCommand command, CancellationToken cancellationToken)
    {
        if (ProductTagNamePolicy.Problem(command.Name) is { } problem) return Invalid<ProductTagView>(problem);
        var name = ProductTagNamePolicy.Display(command.Name);
        var key = ProductTagNamePolicy.Key(name);
        if (await HolderAsync(tenantId, key, null, cancellationToken) is { } holder) return Exists<ProductTagView>(holder);
        for (var attempt = 0; ; attempt++)
        {
            var now = timeProvider.GetUtcNow().ToUniversalTime();
            var tag = new ProductTag { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = name, NameKey = key, CreatedAt = now, UpdatedAt = now };
            db.Set<ProductTag>().Add(tag);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return ServiceResult<ProductTagView>.Ok(new(tag.Id, tag.Name, 0, tag.UpdatedAt));
            }
            catch (DbUpdateException exception) when (IsNameTaken(exception))
            {
                db.Entry(tag).State = EntityState.Detached;
                // Another request opened the same name meanwhile, or a row of another name still holds this key (FreeStaleKeyAsync).
                if (attempt == 0 && await FreeStaleKeyAsync(tenantId, key, cancellationToken)) continue;
                return Exists<ProductTagView>(await KeyHolderAsync(tenantId, key, null, cancellationToken) ?? name);
            }
        }
    }

    // A rename to the name another tag holds is refused (never merged); a change of case of its own name is kept. A save also
    // writes the tag's exact key when the stored one is not it (a row the previous image keyed), without touching UpdatedAt when
    // the name itself did not change.
    public async Task<ServiceResult<ProductTagView>> RenameAsync(Guid tenantId, Guid id, SaveProductTagCommand command, CancellationToken cancellationToken)
    {
        if (ProductTagNamePolicy.Problem(command.Name) is { } problem) return Invalid<ProductTagView>(problem);
        var tag = await db.Set<ProductTag>().FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (tag is null) return NotFound<ProductTagView>();
        var name = ProductTagNamePolicy.Display(command.Name);
        var key = ProductTagNamePolicy.Key(name);
        if (await HolderAsync(tenantId, key, id, cancellationToken) is { } holder) return Exists<ProductTagView>(holder);
        var renamed = !string.Equals(tag.Name, name, StringComparison.Ordinal);
        if (renamed || !string.Equals(tag.NameKey, key, StringComparison.Ordinal))
        {
            tag.Name = name;
            tag.NameKey = key;
            if (renamed) tag.UpdatedAt = timeProvider.GetUtcNow().ToUniversalTime();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    break;
                }
                catch (DbUpdateException exception) when (IsNameTaken(exception))
                {
                    // The tag stays as changed in the context, so the second save sends the same update.
                    if (attempt == 0 && await FreeStaleKeyAsync(tenantId, key, cancellationToken)) continue;
                    db.Entry(tag).State = EntityState.Detached;
                    return Exists<ProductTagView>(await KeyHolderAsync(tenantId, key, id, cancellationToken) ?? name);
                }
            }
        }
        var models = await db.Set<ProductModelTag>().CountAsync(link => link.TenantId == tenantId && link.TagId == id, cancellationToken);
        return ServiceResult<ProductTagView>.Ok(new(tag.Id, tag.Name, models, tag.UpdatedAt));
    }

    // The tag and its links go (the key cascades); the products themselves are untouched.
    public async Task<ServiceResult<ProductTagDeletedView>> DeleteAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var models = await db.Set<ProductModelTag>().CountAsync(link => link.TenantId == tenantId && link.TagId == id, cancellationToken);
        var deleted = await db.Set<ProductTag>().Where(tag => tag.TenantId == tenantId && tag.Id == id).ExecuteDeleteAsync(cancellationToken);
        if (deleted == 0) return NotFound<ProductTagDeletedView>();
        await transaction.CommitAsync(cancellationToken);
        ProductTagReads.TagsChanged(tenantId);
        return ServiceResult<ProductTagDeletedView>.Ok(new(id, models));
    }

    public async Task<ServiceResult<ProductTagAssignmentResult>> AssignAsync(Guid tenantId, ProductTagAssignmentCommand command, CancellationToken cancellationToken)
    {
        var productIds = (command.ProductIds ?? []).Distinct().ToArray();
        var add = (command.AddTagIds ?? []).Distinct().ToArray();
        var remove = (command.RemoveTagIds ?? []).Distinct().ToArray();
        if (productIds.Length is 0 or > ProductTagNamePolicy.MaxProductsPerRequest)
            return ServiceResult<ProductTagAssignmentResult>.Fail("BULK_PRODUCT_LIMIT", LimitMessage, 422);
        if (add.Length + remove.Length == 0) return Invalid<ProductTagAssignmentResult>("Eklenecek ya da kaldırılacak en az bir etiket seçin.");
        if (add.Length + remove.Length > ProductTagNamePolicy.MaxTagsPerRequest) return Invalid<ProductTagAssignmentResult>($"Bir işlemde en fazla {ProductTagNamePolicy.MaxTagsPerRequest} etiket değişebilir.");
        if (add.Intersect(remove).Any()) return Invalid<ProductTagAssignmentResult>("Bir etiket aynı işlemde hem eklenip hem kaldırılamaz.");
        var tagIds = add.Concat(remove).ToArray();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The named tags are read inside the transaction and held (FOR KEY SHARE) until the commit: one that is not the tenant's, or
        // that another request deleted meanwhile, refuses the whole request, and none can go between this read and the insert.
        var known = await db.Database.SqlQueryRaw<Guid>("""
            SELECT t."Id" AS "Value" FROM catalog.product_tags t WHERE t."TenantId" = @tenant AND t."Id" = ANY(@tags) FOR KEY SHARE
            """, new NpgsqlParameter("tenant", tenantId), new NpgsqlParameter("tags", tagIds)).ToListAsync(cancellationToken);
        if (known.Count != tagIds.Length) return NotFound<ProductTagAssignmentResult>();
        // The models of the named cards; a card of another tenant or one that is gone names none.
        var modelIds = await db.Products.AsNoTracking().Where(card => card.TenantId == tenantId && productIds.Contains(card.Id) && card.FamilyId != null)
            .Select(card => card.FamilyId!.Value).Distinct().ToArrayAsync(cancellationToken);
        var added = 0;
        var removed = 0;
        // The insert reads the models through a join and holds them (FOR KEY SHARE) until the commit, so a model deleted meanwhile is
        // skipped (as a card that is gone names none), never a key violation; should one still slip through (23503), nothing is
        // written and the answer is the not-found one, never a 500.
        try
        {
            if (modelIds.Length > 0 && add.Length > 0)
                added = await db.Database.ExecuteSqlRawAsync("""
                    INSERT INTO catalog.product_model_tags ("TenantId", "ModelId", "TagId", "CreatedAt")
                    SELECT @tenant, m."Id", t."Id", @now
                    FROM catalog.product_models m JOIN catalog.product_tags t ON t."TenantId" = @tenant AND t."Id" = ANY(@tags)
                    WHERE m."TenantId" = @tenant AND m."Id" = ANY(@models)
                    FOR KEY SHARE OF m
                    ON CONFLICT DO NOTHING
                    """, [new NpgsqlParameter("tenant", tenantId), new NpgsqlParameter("models", modelIds), new NpgsqlParameter("tags", add),
                        new NpgsqlParameter("now", timeProvider.GetUtcNow().ToUniversalTime())], cancellationToken);
            if (modelIds.Length > 0 && remove.Length > 0)
                removed = await db.Set<ProductModelTag>().Where(link => link.TenantId == tenantId && modelIds.Contains(link.ModelId) && remove.Contains(link.TagId))
                    .ExecuteDeleteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return NotFound<ProductTagAssignmentResult>();
        }
        ProductTagReads.TagsChanged(tenantId);
        return ServiceResult<ProductTagAssignmentResult>.Ok(new(modelIds.Length, added, removed));
    }

    private static readonly string LimitMessage = $"Etiket işleminde 1-{ProductTagNamePolicy.MaxProductsPerRequest.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"))} ürün seçilebilir.";

    // The name of the tag (other than except) that is the same tag as the key's name; null when none is. The tenant's names are
    // read and keyed here (a tenant holds a handful of tags; the list reads them all too), so the answer never depends on how a
    // stored NameKey was written (by the migration ProductTagNameKeyExact in SQL, or by the release before it during a deploy).
    // The unique index on the stored key still decides between two requests that open the same name at once.
    private async Task<string?> HolderAsync(Guid tenantId, string key, Guid? except, CancellationToken cancellationToken)
    {
        var names = await db.Set<ProductTag>().AsNoTracking().Where(tag => tag.TenantId == tenantId && (except == null || tag.Id != except))
            .OrderBy(tag => tag.Id).Select(tag => tag.Name).ToListAsync(cancellationToken);
        return names.FirstOrDefault(name => string.Equals(ProductTagNamePolicy.Key(name), key, StringComparison.Ordinal));
    }

    // The name to show for a key the unique index refused: the tag that is this name (HolderAsync), else the row that holds the
    // stored key and could not be moved off it.
    private async Task<string?> KeyHolderAsync(Guid tenantId, string key, Guid? except, CancellationToken cancellationToken) =>
        await HolderAsync(tenantId, key, except, cancellationToken)
        ?? await db.Set<ProductTag>().AsNoTracking().Where(tag => tag.TenantId == tenantId && tag.NameKey == key && (except == null || tag.Id != except))
            .Select(tag => tag.Name).FirstOrDefaultAsync(cancellationToken);

    // The unique index refused a key no tag of that name holds: the row holding it is another name with a stale key (the image
    // before ProductTagNameKeyExact wrote "Şal" as SAL, during a deploy or after an image rollback). It is given its own key, one
    // guarded statement (still on the stale key, by id), and the caller saves once more. False when the holder really is this
    // name (two requests at once), or when its own key is taken too (two rows the old image let in side by side): then the
    // caller answers PRODUCT_TAG_EXISTS and nothing is changed. True also when the holder is gone meanwhile.
    private async Task<bool> FreeStaleKeyAsync(Guid tenantId, string key, CancellationToken cancellationToken)
    {
        var holder = await db.Set<ProductTag>().AsNoTracking().Where(tag => tag.TenantId == tenantId && tag.NameKey == key)
            .Select(tag => new { tag.Id, tag.Name }).FirstOrDefaultAsync(cancellationToken);
        if (holder is null) return true;
        var own = ProductTagNamePolicy.Key(holder.Name);
        if (string.Equals(own, key, StringComparison.Ordinal)) return false;
        try
        {
            await db.Set<ProductTag>().Where(tag => tag.TenantId == tenantId && tag.Id == holder.Id && tag.NameKey == key)
                .ExecuteUpdateAsync(setters => setters.SetProperty(tag => tag.NameKey, own), cancellationToken);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    private static bool IsNameTaken(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private static ServiceResult<T> Invalid<T>(string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422);
    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("PRODUCT_TAG_NOT_FOUND", "Etiket bulunamadı; liste yenilendikten sonra yeniden deneyin.", 404);
    private static ServiceResult<T> Exists<T>(string holder) => ServiceResult<T>.Fail("PRODUCT_TAG_EXISTS", $"“{holder}” adında bir etiket zaten var.", 409);
}
