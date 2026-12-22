using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// How many listings a request of the unfiltered listing walk (HepsiburadaListingWalk) asks a connection for. Hepsiburada
// documents a default of 10 and no maximum, so 10 is what is asked until the owner's read-only probe
// (HepsiburadaListingPageProbe) proved a larger page on this connection; a page size Hepsiburada refuses during a walk is
// put back to 10 here and stays there until the next probe. One row of integration.sync_cursors a connection; a missing or
// unreadable row is 10 (so is a connection after a full reset, which removes its cursors).
public sealed class HepsiburadaListingPageSizes(AppDbContext db, TimeProvider timeProvider)
{
    public const string Resource = "HEPSIBURADA_LISTING_PAGE_SIZE";
    public const int Safe = 10;
    public const int Largest = 100;

    public const string ProbeSource = "PROBE";
    public const string RefusedSource = "REFUSED";
    public const string ResetSource = "RESET";

    internal sealed record State(int Size, string Source, DateTimeOffset At, string? Note);

    internal Task<bool> AppliesToAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "HEPSIBURADA", cancellationToken);

    internal async Task<State?> FindAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        Parse(await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == Resource)
            .Select(x => x.OpaqueCursor)
            .SingleOrDefaultAsync(cancellationToken));

    internal async Task<int> SizeAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        (await FindAsync(tenantId, connectionId, cancellationToken))?.Size ?? Safe;

    internal static State? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<State>(json) is { Size: >= Safe and <= Largest } state ? state : null; }
        catch (JsonException) { return null; }
    }

    // Saved on a context of its own: a walk calls this between two saves of the job that reads, and nothing of that job may
    // go out with it. Two writers at once: the later one writes over the earlier.
    internal async Task SaveAsync(Guid tenantId, Guid connectionId, int size, string source, string? note, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new State(size, source, timeProvider.GetUtcNow(), note is { Length: > 1000 } ? note[..1000] : note));
        for (var attempt = 0; ; attempt++)
        {
            await using var own = new AppDbContext((DbContextOptions<AppDbContext>)db.GetService<IDbContextOptions>(), timeProvider);
            var row = await new SyncCursorStore(own).GetAsync(tenantId, connectionId, Resource, cancellationToken);
            if (own.Entry(row).State != EntityState.Added) row.BumpVersion();
            SyncCursorWrites.SetCursor(row, json);
            try
            {
                await own.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException) when (attempt == 0) { }
        }
    }
}
