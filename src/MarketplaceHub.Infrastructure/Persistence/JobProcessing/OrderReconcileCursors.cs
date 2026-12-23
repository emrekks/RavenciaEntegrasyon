using System.Globalization;

namespace MarketplaceHub.Infrastructure.Persistence;

// The saved positions of the order checks that walk stored rows (moved from OrderReadService, 23 Dec 2026): the last order a
// reconcile run read, with the start of the window its rotation began with, and the last package of Hepsiburada's status pass.
internal static class OrderReconcileCursors
{
    // A tier's position also names the start of the window its rotation began with: "<ticks>|<order id>|<start ticks>".
    internal static string OrderReconcilePosition(DateTimeOffset orderedAt, Guid id, DateTimeOffset rotationStart) =>
        $"{OrderReconcilePosition(orderedAt, id)}|{rotationStart.UtcTicks.ToString(CultureInfo.InvariantCulture)}";

    internal static DateTimeOffset? OrderReconcileRotationStart(string? saved)
    {
        var parts = saved?.Split('|');
        return parts is { Length: 3 } && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;
    }

    // The last order a reconcile run of a window read: "<OrderedAt UTC ticks>|<order id>" (ticks keep PostgreSQL's microseconds).
    internal static string OrderReconcilePosition(DateTimeOffset orderedAt, Guid id) =>
        $"{orderedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{id:D}";

    internal static (DateTimeOffset OrderedAt, Guid Id)? OrderReconcilePosition(string? saved)
    {
        var parts = saved?.Split('|');
        return parts is { Length: 2 or 3 } && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks && Guid.TryParse(parts[1], out var id)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), id)
            : null;
    }

    private const string HepsiburadaPackageReconcileCursorPrefix = "after-package:";

    internal static string HepsiburadaPackageReconcileCursor(Guid lastPackageId) =>
        HepsiburadaPackageReconcileCursorPrefix + lastPackageId.ToString("D", CultureInfo.InvariantCulture);

    // The last package id a pass read; null (start from the first package) for none or an older numeric offset.
    internal static Guid? HepsiburadaPackageReconcileAfter(string? opaqueCursor) =>
        opaqueCursor is { } saved && saved.StartsWith(HepsiburadaPackageReconcileCursorPrefix, StringComparison.Ordinal)
            && Guid.TryParse(saved.AsSpan(HepsiburadaPackageReconcileCursorPrefix.Length), out var after)
            ? after
            : null;
}
