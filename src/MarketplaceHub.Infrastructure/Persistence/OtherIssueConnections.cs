using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// L52-2: the store of a "Diğer" issue. Its older writers fill no ConnectionId; most of them name the connection in the key
// ("trendyol-sale-status:{connection}:{barcode}", with or without dashes). An issue whose key names none keeps no store: it is
// listed without a marketplace filter only, never guessed.
internal static class OtherIssueConnections
{
    // The issues of these connections: by the column, or by the id in the key.
    public static IQueryable<OperationalIssue> Of(IQueryable<OperationalIssue> others, IReadOnlyCollection<Guid> connectionIds)
    {
        var ids = connectionIds.Select(id => (Guid?)id).ToArray();
        var texts = connectionIds.SelectMany(id => new[] { id.ToString("D"), id.ToString("N") }).ToArray();
        return others.Where(x => x.ConnectionId != null ? ids.Contains(x.ConnectionId) : texts.Any(text => x.DedupeKey.Contains(text)));
    }

    // Each listed issue's connection: its own column, else (a "Diğer" issue) the tenant's connection its key names.
    public static async Task<Dictionary<Guid, Guid>> ReadAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<OperationalIssue> issues, CancellationToken cancellationToken)
    {
        var found = issues.Where(x => x.ConnectionId is not null).ToDictionary(x => x.Id, x => x.ConnectionId!.Value);
        var keyed = issues.Where(x => x.Kind is null && x.ConnectionId is null).ToList();
        if (keyed.Count == 0) return found;
        var known = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Id).ToHashSetAsync(cancellationToken);
        foreach (var issue in keyed)
            foreach (var part in issue.DedupeKey.Split(':'))
                if (Guid.TryParse(part, out var id) && known.Contains(id)) { found[issue.Id] = id; break; }
        return found;
    }
}
