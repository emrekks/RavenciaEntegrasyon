using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The marketplace listings the panel has no product for (PRODUCT_MAPPING_UNMATCHED, one record per listing). Information, not a
// problem (owner, 1 Jan 2027): counted by no counter and not among "Diğer"; a list of their own, and one bell row per store when a
// product pull ends (UnmatchedListingNoticePolicy). A record closes when its listing gets a link or is gone from the marketplace
// (OrphanedOperationalIssues, UnmatchedListingIssues).
internal static class UnmatchedListings
{
    private const int CloseBatch = 1_000;
    private const int CloseBatches = 20;

    // The tenant's records, open and closed (a deleted store's close with it).
    public static IQueryable<OperationalIssue> Records(AppDbContext db, Guid tenantId) =>
        db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId && x.Kind == null && x.Code == OrphanedOperationalIssues.MappingUnmatchedCode);

    // The records of the listings that have a link by now.
    public static Task CloseTiedAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        OrphanedOperationalIssues.ResolveAsync(db, tenantId, now, CloseBatch, CloseBatches, OrphanedOperationalIssues.ImportActor, cancellationToken,
            onlyCode: OrphanedOperationalIssues.MappingUnmatchedCode);

    // The end of a store's product pull. What got its link in this run (or by hand since) closes first, so the number told is the
    // list's own. None left: the row an earlier run wrote is read. The pull is done and saved by then: a notice the database could not
    // take (these are plain statements, no tracked save) does not fail it, the list holds the records.
    public static async Task TellAsync(AppDbContext db, Guid tenantId, PlatformConnection connection, DateTimeOffset now, ILogger? logger, CancellationToken cancellationToken)
    {
        try { await WriteNoticeAsync(db, tenantId, connection, now, cancellationToken); }
        catch (SystemException fault) when (DatabaseFaults.IsStoreFault(fault))
        {
            logger?.LogWarning(fault, "The unmatched listings of store {ConnectionId} were not told.", connection.Id);
        }
    }

    private static async Task WriteNoticeAsync(AppDbContext db, Guid tenantId, PlatformConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await CloseTiedAsync(db, tenantId, now, cancellationToken);
        var count = await OtherIssueConnections.Of(Records(db, tenantId).Where(x => x.Status != IssueStatus.Resolved), [connection.Id]).CountAsync(cancellationToken);
        var key = UnmatchedListingNoticePolicy.Key(connection.Id);
        if (count == 0)
        {
            await ServerNotices.ReadAsync(db, tenantId, [key], now, cancellationToken);
            return;
        }
        await ServerNotices.WriteAsync(db, new ServerNotices.Notice(tenantId, key, PanelNotificationSeverities.Info, UnmatchedListingNoticePolicy.Category,
            UnmatchedListingNoticePolicy.Title(MarketplaceDisplayNames.Of(connection.PlatformCode, connection.DisplayName), count), UnmatchedListingNoticePolicy.Message(count),
            UnmatchedListingNoticePolicy.Href(connection.PlatformCode), UnmatchedListingNoticePolicy.ActionLabel, connection.PlatformCode, connection.DisplayName, count,
            JsonSerializer.Serialize(new { operation = "Ürün Eşleme", connectionId = connection.Id }), now),
            ServerNotices.Repeat.Renew, cancellationToken);
    }

    // What a record's sentence says of its listing: its title and the code to look for in the panel (the model code, else the stock
    // code), and the sentence without the title. Null: a sentence of another form, shown as it is.
    public sealed record Listing(string Title, string? Code, string Sentence);

    // "Pazar yeri varyantı eşleşmedi: stok kodu X, barkod Y, model kodu Z, Renk: … (Title). Why.", the import's own "Hepsiburada ürünü
    // panelde eşleşmedi: …" alike; before 18 Dec 2026 "… · Title. Why.".
    public static Listing? Read(string summary)
    {
        const string said = " eşleşmedi: ";
        var start = summary.IndexOf(said, StringComparison.Ordinal);
        if (start < 0) return null;
        var text = summary[(start + said.Length)..].TrimEnd();
        var dot = text.IndexOf(" · ", StringComparison.Ordinal);
        var open = text.IndexOf(" (", StringComparison.Ordinal);
        var old = dot >= 0 && (open < 0 || dot < open);
        var at = old ? dot : open;
        if (at <= 0) return null;
        var end = old ? text.LastIndexOf(". ", StringComparison.Ordinal) : text.LastIndexOf(").", StringComparison.Ordinal);
        var from = at + (old ? 3 : 2);
        if (end <= from) return null;
        var codes = text[..at].TrimEnd(' ', ',');
        var why = text[(end + (old ? 1 : 2))..].Trim();
        return new(text[from..end].Trim(), Code(codes, "model kodu ") ?? Code(codes, "stok kodu "), $"{NoticeTurkish.Capitalize(codes)}.{(why.Length == 0 ? "" : " " + why)}");
    }

    private static string? Code(string codes, string name)
    {
        var start = codes.IndexOf(name, StringComparison.Ordinal);
        if (start < 0) return null;
        var code = codes[(start + name.Length)..].Split(',')[0].Trim();
        return code.Length == 0 || code == "yok" ? null : code;
    }
}
