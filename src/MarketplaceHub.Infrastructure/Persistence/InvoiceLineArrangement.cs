using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Owner, 15 Dec 2026 ("Fatura satırları pazaryerindeki sıraya geçsin mi?" "evet"): a NEW invoice lists its lines in the
// one line order of every screen (OrderLineOrdering). Only the positions move: the amounts are still worked out with the
// order lines in id order (InvoiceAmounts.TryCalculatePackage gives the discount remainder and the rounding kuruş to a line
// by its place in that list), and the computed lines are arranged afterwards, so every line's amounts and every total are
// what they were. The draft (LineSequence), its preview and the document sent to the provider (read by LineSequence) show
// this order. A stored draft or an issued invoice keeps the LineSequence it was saved with: nothing is rewritten.
internal static class InvoiceLineArrangement
{
    // Lines in the rule's order by their order line; a line without one, or whose order line is not in the map, goes last.
    // Lines of the same order line keep the order they came in.
    public static List<T> Arrange<T>(IEnumerable<T> lines, Func<T, Guid?> orderLineId, IReadOnlyDictionary<Guid, string> externalLineIds) =>
        [.. lines.InLineOrder(line => orderLineId(line) is { } id && externalLineIds.TryGetValue(id, out var external) ? external : null, orderLineId)];

    // The computed invoice lines (worked out in id order) in the order the draft stores and the preview shows them.
    public static List<InvoicePackageLineCalculation> Computed(IEnumerable<InvoicePackageLineCalculation> lines, IEnumerable<OrderLine> orderLines) =>
        Arrange(lines, line => line.OrderLineId, ExternalLineIds(orderLines));

    // The preview's returned lines, in the same order.
    public static List<InvoiceReturnedLine> Returned(IEnumerable<InvoiceReturnedLine> lines, IEnumerable<OrderLine> orderLines) =>
        Arrange(lines, line => line.OrderLineId, ExternalLineIds(orderLines));

    // A stored draft's lines in the preview's order, for a line-by-line comparison with the preview (UnsentDraftDriftAsync):
    // a draft stored before 15 Dec 2026 lists its lines in id order, and a mere change of position is no difference to
    // redraft or block on. The draft itself is not changed.
    public static async Task<List<InvoiceLine>> StoredInPreviewOrderAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken)
    {
        var stored = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == invoice.TenantId && x.InvoiceId == invoice.Id)
            .OrderBy(x => x.LineSequence).ToListAsync(cancellationToken);
        var externalLineIds = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == invoice.TenantId && x.OrderId == invoice.OrderId)
            .ToDictionaryAsync(x => x.Id, x => x.ExternalLineId, cancellationToken);
        return Arrange(stored, line => line.OrderLineId, externalLineIds);
    }

    public static Dictionary<Guid, string> ExternalLineIds(IEnumerable<OrderLine> orderLines)
    {
        var map = new Dictionary<Guid, string>();
        foreach (var line in orderLines) map[line.Id] = line.ExternalLineId;
        return map;
    }
}
