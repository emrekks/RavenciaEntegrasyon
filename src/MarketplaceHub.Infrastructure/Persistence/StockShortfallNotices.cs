using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The STOCK_ORDER_CONSUMPTION_BLOCKED notice says an order line found too little stock and asks the owner to check the
// count. The missing units are never taken later (owner decision, 30 Oct 2026), so nothing else closes it but a
// cancellation: a stock set by hand is that check, and it closes the open notices of the whole model, every colour and size
// (owner, 25 Dec 2026: "check this model's stock"). Sorunlar and the bell show one record per model (STOCK_SHORTFALL,
// OperationalIssueSync); the notice of a line whose model is not known stays as it was, under Diğer.
internal static class StockShortfallNotices
{
    public const string IssueCode = "STOCK_ORDER_CONSUMPTION_BLOCKED";

    private const string KeyPrefix = "stock-order-consumption:";

    public static string DedupeKey(Guid orderLineId) => $"{KeyPrefix}{orderLineId:N}";

    public const string ModelSentence = "Stok olmadığı için stoktan düşülemedi. Bu modelin stoklarını kontrol et.";

    public static string ModelSummary(string modelCode) => $"{modelCode}: stok olmadığı için stoktan düşülemedi. Bu modelin stoklarını kontrol et.";

    public sealed record ModelNotices(Guid ModelId, string ModelCode, int Notices, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt);

    // The models with an open notice. Each notice is named after what stands for it: the model's record (STOCK_SHORTFALL_LINE), or
    // none while its line has no panel variant or the model no code (it is then listed under Diğer as before).
    public static async Task<IReadOnlyList<ModelNotices>> OpenByModelAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var open = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && x.Code == IssueCode && x.DedupeKey.StartsWith(KeyPrefix) && x.Status != IssueStatus.Resolved)
            .ToListAsync(cancellationToken);
        var lineIds = open.Select(issue => LineId(issue.DedupeKey)).OfType<Guid>().ToArray();
        var models = lineIds.Length == 0 ? [] : await (
                from line in db.OrderLines.AsNoTracking()
                join variant in db.ProductVariants.AsNoTracking() on new { line.TenantId, Id = line.VariantId } equals new { variant.TenantId, Id = (Guid?)variant.Id }
                join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                join model in db.ProductModels.AsNoTracking() on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id }
                where line.TenantId == tenantId && lineIds.Contains(line.Id) && model.ModelCode.Trim() != ""
                select new { LineId = line.Id, ModelId = model.Id, model.ModelCode })
            .ToDictionaryAsync(x => x.LineId, cancellationToken);
        var known = open.Select(issue => (Issue: issue, Model: LineId(issue.DedupeKey) is { } id ? models.GetValueOrDefault(id) : null)).ToList();
        foreach (var (issue, model) in known) issue.Kind = model is null ? null : OperationalIssueKinds.StockShortfallLine;
        return [.. known.Where(x => x.Model is not null).GroupBy(x => (x.Model!.ModelId, ModelCode: x.Model.ModelCode.Trim()))
            .Select(group => new ModelNotices(group.Key.ModelId, group.Key.ModelCode, group.Count(), group.Min(x => x.Issue.FirstSeenAt), group.Max(x => x.Issue.LastSeenAt)))];
    }

    private static Guid? LineId(string dedupeKey) => Guid.TryParseExact(dedupeKey[KeyPrefix.Length..], "N", out var id) ? id : null;

    // Marks the open notices of these stock items' models resolved, and the models' own records; the caller saves them with its
    // own stock change.
    public static async Task ResolveForInventoryItemsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> inventoryItemIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (inventoryItemIds.Count == 0) return;
        var modelIds = await (
                from item in db.InventoryItems.AsNoTracking()
                join variant in db.ProductVariants.AsNoTracking() on new { item.TenantId, Id = item.VariantId } equals new { variant.TenantId, variant.Id }
                join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                where item.TenantId == tenantId && inventoryItemIds.Contains(item.Id) && card.FamilyId != null
                select card.FamilyId!.Value)
            .Distinct().ToListAsync(cancellationToken);
        var modelItemIds = await (
                from item in db.InventoryItems.AsNoTracking()
                join variant in db.ProductVariants.AsNoTracking() on new { item.TenantId, Id = item.VariantId } equals new { variant.TenantId, variant.Id }
                join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                where item.TenantId == tenantId && card.FamilyId != null && modelIds.Contains(card.FamilyId.Value)
                select item.Id)
            .ToListAsync(cancellationToken);
        var itemIds = inventoryItemIds.Union(modelItemIds).ToArray();
        var lineIds = await db.StockLedgerEntries.AsNoTracking()
            .Where(x => x.TenantId == tenantId && itemIds.Contains(x.InventoryItemId) && x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType)
            .Select(x => x.SourceId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var keys = lineIds.Select(id => Guid.TryParse(id, out var lineId) ? DedupeKey(lineId) : null).OfType<string>().ToList();
        if (keys.Count == 0) return;
        keys.AddRange(modelIds.Select(OperationalIssueKeys.StockShortfall));
        var open = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && (x.Code == IssueCode || x.Code == OperationalIssueKinds.StockShortfall) && keys.Contains(x.DedupeKey) && x.Status != IssueStatus.Resolved)
            .ToListAsync(cancellationToken);
        foreach (var issue in open) IssueRecorder.Close(issue, now);
    }
}
