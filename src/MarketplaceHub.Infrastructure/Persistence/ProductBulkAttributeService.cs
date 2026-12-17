using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// One category attribute on every colour card of the given models (owner, 17 Dec 2026: a publish gap is filled where it is
// shown). It writes what the product editor's save writes for that attribute and nothing else: the card-level rows of every
// colour card (a category attribute is the model's, ProductFamilySharedFields.Attributes; the model record's set follows in
// the save, ProductModelLinkCapture), each changed card's version and update time, its marketplace links' "local change"
// mark and an audit row. A card already holding the value is not touched, so a repeated request writes nothing. It fills, it
// never replaces: the caller saw the field empty, so a model with a colour card that holds another value by now (another save,
// or a colour the caller was not shown) is named with that value and left. Renk, Beden and the category's other options are the
// variants' own and are refused. Each model is saved on its own: one changed meanwhile by another save (the version check), or
// one whose category has no such attribute, is named and left; the rest go through. Nothing is queued for a marketplace.
public sealed class ProductBulkAttributeService(AppDbContext db, TimeProvider timeProvider)
{
    public const string AuditAction = "PRODUCT_BULK_ATTRIBUTE_SET";
    public const int MaxProducts = 500;
    public const string CategoryMismatch = "CATEGORY_MISMATCH";
    public const string ValuesDiffer = "VALUES_DIFFER";
    public const string ChangedMeanwhile = "CHANGED_MEANWHILE";
    public const string AlreadyFilled = "ALREADY_FILLED";

    private const string ChangedMeanwhileMessage = "İşlem sırasında başka bir kayıtla değişti; yazılmadı. Yenileyip tekrar deneyin.";
    private const string ValuesDifferMessage = "Bu modelin iki rengine ayrı değer gönderildi; kategori özelliği modelin tamamında aynıdır, yazılmadı.";
    // numeric(19,4)
    private const decimal NumberLimit = 1_000_000_000_000_000m;

    // A value set of the request, as the editor's save takes it, with the key two sets are compared by.
    private sealed record Values(IReadOnlyList<ProductAttributeCommand> Rows, string Key, string Display);

    public async Task<ServiceResult<BulkProductAttributeResult>> SetAsync(Guid tenantId, BulkProductAttributeCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null)
    {
        var items = command.Items ?? [];
        if (items.Any(item => item is null || item.ProductIds is not { Count: > 0 } || item.Values is not { Count: > 0 } || item.Values.Any(value => value is null)))
            return Invalid("items", "Her satırda en az bir ürün ve bir değer olmalıdır.");
        var ids = items.SelectMany(item => item.ProductIds!.Distinct()).ToArray();
        if (ids.Length is 0 or > MaxProducts) return Fail("BULK_PRODUCT_LIMIT", "Toplu işlemde 1-500 ürün seçilebilir.", 422);
        if (ids.Distinct().Count() != ids.Length) return Invalid("items", "Aynı ürün iki satırda verilemez.");

        var commands = items.Select(item => item.Values!.Select(value => new ProductAttributeCommand(command.AttributeId, value.ValueId, value.TextValue, value.NumberValue, value.BooleanValue, 0)).ToList()).ToList();
        var lookup = await ProductAttributeValueRules.LookupAsync(db, tenantId, commands.SelectMany(rows => rows), cancellationToken);
        foreach (var rows in commands)
            if (await ProductAttributeValueRules.ValidateAsync(db, tenantId, rows, cancellationToken, lookup) is { } refused) return Fail(refused.Code, refused.Message, refused.Status, refused.FieldErrors);
        if (commands.SelectMany(rows => rows).Any(row => row.NumberValue is { } number && Math.Abs(number) >= NumberLimit)) return Invalid("items", "Sayı çok büyük.");
        var attribute = lookup.Definitions[command.AttributeId];
        if (IsVariantOption(attribute)) return Fail("ATTRIBUTE_OPTION_NOT_SUPPORTED", $"{attribute.Name} varyant seçeneğidir; ürünün varyantlarından değişir.", 422);

        var cards = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).Select(x => new BulkModelFamilies.Card(x.Id, x.BrandId, x.Title)).ToListAsync(cancellationToken);
        if (cards.Count != ids.Length) return Fail("BULK_PRODUCT_NOT_FOUND", "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.", 404);
        // The models are written in the order of the request, not in the order the database happens to return the rows.
        cards = [.. cards.OrderBy(card => Array.IndexOf(ids, card.Id))];
        var families = await BulkModelFamilies.ResolveAsync(db, tenantId, cards, cancellationToken);
        var values = await ValuesOfProductsAsync(tenantId, items, commands, cancellationToken);

        // The categories whose form shows the attribute (CatalogTaxonomyService.GetRequirementsAsync), as an attribute and not as an option.
        var categoryIds = (await db.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == tenantId && x.AttributeId == command.AttributeId && x.IsPanelScoped && x.Role != "OPTION")
            .Select(x => x.CategoryId).ToListAsync(cancellationToken)).ToHashSet();

        var correlation = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        int updated = 0, unchanged = 0, models = 0;
        var failures = new List<BulkProductAttributeFailure>();
        foreach (var family in families)
        {
            var asked = family.ProductIds.Where(values.ContainsKey).ToList();
            void Leave(string code, string message) => failures.Add(new(family.Model, code, message, asked));
            var value = values[asked[0]];
            if (asked.Any(id => values[id].Key != value.Key)) { Leave(ValuesDiffer, ValuesDifferMessage); continue; }
            try
            {
                var (changed, left) = await ApplyAsync(tenantId, family.ProductIds, attribute, categoryIds, value, actorUserId, correlation, cancellationToken);
                if (left is { } reason) { Leave(reason.Code, reason.Message); continue; }
                updated += changed;
                unchanged += family.ProductIds.Count - changed;
                models++;
            }
            catch (Exception exception) when (exception is DbUpdateConcurrencyException || ProductEditorRules.SaveConflict<BulkProductAttributeResult>(exception) is not null)
            {
                // Another save of the model met this one (its version, a lock, or the same attribute row written at the same
                // moment): nothing of it was written.
                Leave(ChangedMeanwhile, ChangedMeanwhileMessage);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        return ServiceResult<BulkProductAttributeResult>.Ok(new(updated, unchanged, models, failures));
    }

    // Writes the attribute's rows on the cards that do not hold them yet; returns how many, or why the model is left. The model is
    // judged by what it holds now, not at the request's start (a long request reaches its last model seconds later): the cards are
    // read first, so a save after that read stops this one by its version check.
    private async Task<(int Changed, (string Code, string Message)? Left)> ApplyAsync(
        Guid tenantId, IReadOnlyList<Guid> productIds, AttributeDefinition attribute, HashSet<Guid> categoryIds, Values value, Guid? actorUserId, string correlation, CancellationToken cancellationToken)
    {
        var (ids, attributeId) = (productIds.ToArray(), attribute.Id);
        var products = await db.Products.Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToListAsync(cancellationToken);
        if (products.Count != ids.Length) return (0, (ChangedMeanwhile, ChangedMeanwhileMessage));
        if ((await EffectiveCatalog.CardsAsync(db, tenantId, [ids[0]], cancellationToken)).GetValueOrDefault(ids[0])?.CategoryId is not { } categoryId || !categoryIds.Contains(categoryId))
            return (0, (CategoryMismatch, $"Modelin kategorisinde {attribute.Name} özelliği yok; yazılmadı."));
        var current = (await db.ProductAttributeAssignments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId) && x.VariantId == null && x.AttributeId == attributeId).ToListAsync(cancellationToken)).ToLookup(x => x.ProductId);
        if (current.FirstOrDefault(rows => KeyOf(rows) != value.Key) is { } held)
            return (0, (AlreadyFilled, $"Modelde {attribute.Name} zaten dolu ({CatalogText.Truncate(await HeldAsync(tenantId, held, cancellationToken), 120)}); yazılmadı. Aynı değeri seçin ya da ürünün formundan değiştirin."));
        // The attribute goes after the card's others.
        var lastPlace = await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId) && x.VariantId == null)
            .GroupBy(x => x.ProductId).Select(x => new { x.Key, Place = x.Max(row => row.SortOrder) }).ToDictionaryAsync(x => x.Key, x => x.Place, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var changed = new List<Guid>();
        foreach (var product in products)
        {
            if (current.Contains(product.Id)) continue;
            var place = lastPlace.TryGetValue(product.Id, out var last) ? last + 1 : 0;
            db.ProductAttributeAssignments.AddRange(value.Rows.Select((row, index) => ProductEditorRules.Assignment(tenantId, product.Id, null, row with { SortOrder = place + index })));
            product.UpdatedAt = now;
            product.BumpVersion();
            changed.Add(product.Id);
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = AuditAction,
                TargetType = "Product",
                TargetId = product.Id.ToString("D"),
                Reason = CatalogText.Truncate($"Kategori Özelliği: {attribute.Name} = {value.Display}", 512),
                CorrelationId = correlation,
                CreatedAt = now
            });
        }
        if (changed.Count == 0) return (0, null);
        await CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, changed, CatalogLocalEdits.ProductField, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return (changed.Count, null);
    }

    private async Task<string> HeldAsync(Guid tenantId, IEnumerable<ProductAttributeAssignment> rows, CancellationToken cancellationToken)
    {
        var held = rows.Select(CommandOf).ToList();
        var names = await NamesAsync(tenantId, held, cancellationToken);
        return string.Join(", ", held.Select(row => Display(row, names)));
    }

    private async Task<Dictionary<Guid, Values>> ValuesOfProductsAsync(Guid tenantId, IReadOnlyList<BulkProductAttributeItem> items, IReadOnlyList<List<ProductAttributeCommand>> commands, CancellationToken cancellationToken)
    {
        var names = await NamesAsync(tenantId, commands.SelectMany(rows => rows), cancellationToken);
        var result = new Dictionary<Guid, Values>();
        for (var index = 0; index < items.Count; index++)
        {
            var values = new Values(commands[index], KeyOf(commands[index]), string.Join(", ", commands[index].Select(row => Display(row, names))));
            foreach (var id in items[index].ProductIds!.Distinct()) result[id] = values;
        }
        return result;
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(Guid tenantId, IEnumerable<ProductAttributeCommand> rows, CancellationToken cancellationToken)
    {
        var valueIds = rows.Select(row => row.ValueId).OfType<Guid>().Distinct().ToArray();
        return valueIds.Length == 0 ? [] : await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && valueIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Value, cancellationToken);
    }

    // A value as the activity log and a refusal name it.
    private static string Display(ProductAttributeCommand row, Dictionary<Guid, string> names) => row.ValueId is { } id
        ? names.GetValueOrDefault(id) ?? ""
        : row.TextValue?.Trim() ?? row.NumberValue?.ToString("0.####", CultureInfo.GetCultureInfo("tr-TR")) ?? (row.BooleanValue == true ? "Evet" : "Hayır");

    private static ProductAttributeCommand CommandOf(ProductAttributeAssignment row) => new(row.AttributeId, row.ValueId, row.TextValue, row.NumberValue, row.BooleanValue, 0);

    private static string KeyOf(IEnumerable<ProductAttributeAssignment> rows) => KeyOf(rows.Select(CommandOf));

    // The key the editor's save compares attribute sets by (ProductModelSavedValues.AttributeKey).
    private static string KeyOf(IEnumerable<ProductAttributeCommand> rows) =>
        string.Join(";", rows.Select(x => ProductModelSavedValues.AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal));

    // An attribute that is a variant option whatever the category says (the editor's isOptionAttribute).
    private static bool IsVariantOption(AttributeDefinition attribute) =>
        attribute.Code.Trim().StartsWith("option-", StringComparison.OrdinalIgnoreCase)
        || VariantOptionSignature.IsColorName(attribute.Name) || VariantOptionSignature.IsWebColorName(attribute.Name) || VariantOptionSignature.IsSizeName(attribute.Name);

    private static ServiceResult<BulkProductAttributeResult> Fail(string code, string message, int status, IReadOnlyDictionary<string, string[]>? fieldErrors = null) =>
        ServiceResult<BulkProductAttributeResult>.Fail(code, message, status, fieldErrors);

    private static ServiceResult<BulkProductAttributeResult> Invalid(string field, string message) =>
        Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });
}
