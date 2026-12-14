using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürün etiketleri: a card the model links move to another model (its model code or brand changed, a code-less card took a
// code) takes the tags of the model it left to the model it joined, before the left model is deleted when it has no card any
// more (ProductModelLinks.SettleReconciledLinksAsync). Without it a code correction would drop the row's tags silently. The
// tags themselves are never written; a model that already holds a tag keeps its own link.
internal static class ProductTagCarry
{
    public static Task<int> CarryAsync(AppDbContext db, Guid tenantId, IReadOnlyList<(Guid Card, Guid From)> moved, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (moved.Count == 0) return Task.FromResult(0);
        return db.Database.ExecuteSqlRawAsync("""
            INSERT INTO catalog.product_model_tags ("TenantId", "ModelId", "TagId", "CreatedAt")
            SELECT DISTINCT @tenant, p."FamilyId", l."TagId", @now
            FROM unnest(@cards, @froms) AS moved(card, source)
            JOIN catalog.products p ON p."TenantId" = @tenant AND p."Id" = moved.card
            JOIN catalog.product_model_tags l ON l."TenantId" = @tenant AND l."ModelId" = moved.source
            WHERE p."FamilyId" IS DISTINCT FROM moved.source
            ON CONFLICT DO NOTHING
            """, [new NpgsqlParameter("tenant", tenantId), new NpgsqlParameter("cards", moved.Select(x => x.Card).ToArray()),
                new NpgsqlParameter("froms", moved.Select(x => x.From).ToArray()), new NpgsqlParameter("now", now.ToUniversalTime())], cancellationToken);
    }
}
