using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using static MarketplaceHub.Infrastructure.Persistence.MarketplaceConnectionService;

namespace MarketplaceHub.Infrastructure.Persistence;

// The connection list and a connection as the panel shows it (split out of MarketplaceConnectionService, 19 Dec 2026): the
// list page with its credentials and last error times, and the stored settings read per platform, with external writes on
// only while the ExternalWrites flag is on.
internal sealed class ConnectionViews(AppDbContext db, CursorCodec cursors, TimeProvider timeProvider, IConfiguration configuration)
{
    public async Task<PageResult<ConnectionView>> ListAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        var afterId = Decode(after);
        var connectionCodes = PlatformProfile.ConnectionCodes;
        var query = db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != "DELETED" && connectionCodes.Contains(x.PlatformCode));
        if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var credentialIds = await ActiveCredentialConnectionIds(tenantId, rows.Select(x => x.Id), cancellationToken);
        var errorTimes = await LastErrorTimesAsync(tenantId, rows, cancellationToken);
        return Page(rows, limit, x => Map(x, credentialIds.Contains(x.Id)) with { LastErrorAt = errorTimes.GetValueOrDefault(x.Id) });
    }

    // When the connection's current error code was last seen: the newest failed job attempt of that connection with
    // the same code in the last 30 days. Only connections that carry an error code are looked up.
    internal async Task<Dictionary<Guid, DateTimeOffset?>> LastErrorTimesAsync(Guid tenantId, IReadOnlyCollection<PlatformConnection> connections, CancellationToken cancellationToken)
    {
        var failing = connections.Where(x => !string.IsNullOrWhiteSpace(x.LastErrorCode)).ToDictionary(x => x.Id, x => x.LastErrorCode!);
        if (failing.Count == 0) return [];
        var ids = failing.Keys.ToArray();
        var codes = failing.Values.Distinct(StringComparer.Ordinal).ToArray();
        var since = timeProvider.GetUtcNow().AddDays(-30);
        var rows = await (from attempt in db.JobAttempts.AsNoTracking()
                          join job in db.IntegrationJobs.AsNoTracking() on new { attempt.TenantId, attempt.JobId } equals new { job.TenantId, JobId = job.Id }
                          where attempt.TenantId == tenantId && job.ConnectionId != null && ids.Contains(job.ConnectionId!.Value)
                              && attempt.StartedAt >= since && !attempt.Succeeded && attempt.ErrorCode != null && codes.Contains(attempt.ErrorCode)
                          group attempt by new { ConnectionId = job.ConnectionId!.Value, attempt.ErrorCode } into grouped
                          select new { grouped.Key.ConnectionId, grouped.Key.ErrorCode, At = grouped.Max(x => x.CompletedAt ?? x.StartedAt) })
            .ToListAsync(cancellationToken);
        return rows.Where(row => failing.TryGetValue(row.ConnectionId, out var code) && string.Equals(code, row.ErrorCode, StringComparison.Ordinal))
            .ToDictionary(row => row.ConnectionId, row => (DateTimeOffset?)row.At);
    }

    private async Task<HashSet<Guid>> ActiveCredentialConnectionIds(Guid tenantId, IEnumerable<Guid> connectionIds,
        CancellationToken cancellationToken) =>
        (await db.PlatformCredentials.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && x.RevokedAt == null).Select(x => x.ConnectionId)
            .ToListAsync(cancellationToken))
            .ToHashSet();

    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));

    private PageResult<TView> Page<TEntity, TView>(List<TEntity> rows, int limit, Func<TEntity, TView> map) where TEntity
        : class
    {
        var hasMore = rows.Count > limit; var items = rows.Take(limit).Select(map).ToList(); var next = hasMore
            ? cursors.Encode((Guid)typeof(TEntity).GetProperty("Id")!.GetValue(rows[limit - 1])!) : null; return new(items, next, hasMore);
    }

    internal ConnectionView Map(PlatformConnection x, bool hasCredential)
    {
        var externalWritesEnabled = configuration.GetValue<bool>("FeatureFlags:ExternalWrites") && (x.PlatformCode == PlatformCodes.Trendyol
            ? ReadSettings(x).ExternalWritesEnabled
            : x.PlatformCode == PlatformCodes.Hepsiburada
                ? ReadHepsiburadaSettings(x).ExternalWritesEnabled
                : x.PlatformCode == PlatformCodes.Shopify
                    ? ReadShopifySettings(x).ExternalWritesEnabled
                    : x.PlatformCode == PlatformCodes.N11
                        ? ReadN11Settings(x).ExternalWritesEnabled
                    : x.PlatformCode == PlatformCodes.Pazarama
                        ? ReadPazaramaSettings(x).ExternalWritesEnabled
                    : x.PlatformCode == PlatformCodes.PttAvm
                        ? ReadPttAvmSettings(x).ExternalWritesEnabled
                        : x.PlatformCode == "TRENDYOL_EFATURAM" && ReadEfaturamSettings(x).ExternalWritesEnabled);
        var invoiceCreationEnabled = MarketplaceInvoiceCreationPolicy.IsEnabled(x.PlatformCode, x.SettingsJson);
        var n11Settings = x.PlatformCode == PlatformCodes.N11 ? ReadN11Settings(x) : null;
        return new(x.Id, x.PublicId, x.PlatformCode, x.Environment, x.DisplayName, x.ExternalStoreId, x.Status, x.ApiVersion, x.LastTestedAt,
            x.LastSuccessAt, x.LastErrorCode, hasCredential, externalWritesEnabled, x.Version, invoiceCreationEnabled,
            n11Settings?.N11ShipmentTemplate, n11Settings?.N11PreparingDay, x.DisabledAt,
            InvoiceTrackingEnabled: MarketplaceInvoiceTrackingPolicy.IsTracked(x.PlatformCode, x.SettingsJson),
            OpensItself: x.OpeningState is not null && x.Status is (ConnectionStatus.Draft or ConnectionStatus.Verified),
            StoreIdEditable: x.OpeningState == ConnectionOpeningStates.New && x.Status == ConnectionStatus.Draft,
            FirstSendState: x.FirstSendState == FirstSendStates.Off || FirstSendStates.Waits(x.FirstSendState) && x.Status == ConnectionStatus.Active ? x.FirstSendState : null,
            FirstSendAt: x.FirstSendState == FirstSendStates.Scheduled && x.Status == ConnectionStatus.Active ? x.FirstSendAt : null,
            Check: x is { OpeningState: not null, Status: ConnectionStatus.Draft, LastErrorCode: { } code }
                ? new(false, code, null, ConnectionCheckFields.For(x.PlatformCode, code, x.LastErrorClass), ConnectionRetestPolicy.RetriesItself(code, x.LastErrorClass)) : null);
    }
}
