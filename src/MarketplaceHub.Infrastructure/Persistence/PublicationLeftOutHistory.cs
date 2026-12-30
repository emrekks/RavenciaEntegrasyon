using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A value of an optional Trendyol field a send leaves out for want of a current value mapping (ProductPublicationComposer):
// the field's Trendyol id, the panel attribute and value, whether its mapping is on an older value list, and the panel value's id.
internal sealed record PublicationLeftOutValue(string FieldId, string Attribute, string Value, bool Stale, Guid? LocalValueId = null);

// A create or update job of a card that left the panel, or may have.
internal sealed record PublicationSend(string JobType, JobStatus Status, string PayloadJson, DateTimeOffset? CompletedAt);

// Whether Trendyol may hold a value a send would now leave out (review of 19 Dec 2026, live MZ048: put up on Trendyol without
// "Ürün Detayı: Yıkamalı", its picture update then refused for that value). A send that writes the attribute list (an update of
// it, or variants added to the live content) replaces Trendyol's list, so a value Trendyol holds would be deleted. Trendyol may hold
// one when the card came from Trendyol (an imported profile), when any send of the panel carried the field, or when no send of the
// panel that carried the attribute list is known (the jobs of product creates and updates are kept: JobRetentionService
// EffectGuardJobTypes). Unknown stays unknown: only a card whose every send of the panel left the field out goes without it.
//
// Owner decision 19 Dec 2026 (most Trendyol cards came from an import, so the history above stopped nearly every one): first the
// card's last read of Trendyol's approved list (CardAttributeReads), when it is at most seven days old. Trendyol holds the fields that
// read showed, and those a send of the panel carried since: a send Trendyol may not have applied yet at the read (its batch, an
// approval) counts unless it finished a day before the read. An older read says the reads stopped: the send history decides again,
// and without one the value stays red.
internal static class PublicationLeftOutHistory
{
    // A send that finished this long before the read is in what the read showed.
    internal static readonly TimeSpan SendSettle = TimeSpan.FromDays(1);

    // The blocks JobRetentionService.PreSendBlockCodes also names, without those of a newer send: they can stop a job half sent.
    private static readonly string[] NeverSentCodes = ["CONNECTION_REQUIRED", "CONNECTION_OUT_OF_SCOPE", "CONNECTION_INACTIVE", "CONNECTION_NOT_FOUND", "EXTERNAL_WRITES_DISABLED"];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // The left-out values Trendyol may hold; empty when the send deletes nothing.
    internal static async Task<IReadOnlyList<PublicationLeftOutValue>> MayHoldAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId,
        IReadOnlyList<PublicationLeftOutValue> leftOut, DateTimeOffset now, CancellationToken cancellationToken) =>
        leftOut.Count == 0 ? [] : MayHold(await ReadAsync(db, tenantId, connectionId, productId, now, cancellationToken), leftOut);

    // What the history says of the values a send would leave out: every one unknown, or only those a send of the panel carried.
    internal static IReadOnlyList<PublicationLeftOutValue> MayHold(PublicationAttributeHistoryView history, IReadOnlyList<PublicationLeftOutValue> leftOut) =>
        history.Known ? [.. leftOut.Where(value => history.HeldFieldIds.Contains(value.FieldId))] : leftOut;

    // What the store may hold of the card: its fresh read (Basis READ) or, without one, the panel's sends (Basis SENDS: Known once a
    // send that carried the attribute list succeeded and the card did not come from the marketplace). The publish card and the bulk
    // window read the same (PublicationStatusView.AttributeHistory), so the screen and the send decide alike.
    internal static async Task<PublicationAttributeHistoryView> ReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var profile = await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId)
            .Select(x => new { x.Source, x.RemoteAttributesJson, x.RemoteAttributesReadAt })
            .FirstOrDefaultAsync(cancellationToken);
        var imported = profile?.Source == ChannelListingProfileSource.MarketplaceImport;
        var jobs = await SendsAsync(db, tenantId, connectionId, productId, cancellationToken);
        if (CardAttributeReads.IsFresh(profile?.RemoteAttributesReadAt, now) && CardAttributeReads.Parse(profile!.RemoteAttributesJson) is { } read)
        {
            var readAt = profile.RemoteAttributesReadAt!.Value;
            var held = read.Select(field => field.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var job in jobs.Where(job => MayBeNewer(job, readAt)))
                if (AttributeLists(job.JobType, job.PayloadJson, productId) is { } lists) held.UnionWith(lists.SelectMany(FieldIds));
            return new(true, [.. held.Order(StringComparer.Ordinal)], PublicationAttributeHistoryBasis.Read, readAt);
        }
        var sent = new HashSet<string>(StringComparer.Ordinal);
        var listDelivered = false;
        foreach (var job in jobs)
        {
            // Every send that left the panel counts for what it carried, whatever became of it; only a succeeded one proves
            // that Trendyol took a list from the panel.
            if (AttributeLists(job.JobType, job.PayloadJson, productId) is not { } lists) continue;
            foreach (var id in lists.SelectMany(FieldIds)) sent.Add(id);
            if (job.Status == JobStatus.Succeeded && lists.Count > 0 && SaysWhatItSent(job.JobType, job.PayloadJson)) listDelivered = true;
        }
        return new(listDelivered && !imported, [.. sent.Order(StringComparer.Ordinal)]);
    }

    // The creates and updates of the card that left the panel, or may have.
    internal static async Task<List<PublicationSend>> SendsAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, CancellationToken cancellationToken)
    {
        var (createPrefix, updatePrefix) = ($"product-create:{connectionId:N}:{productId:N}:", $"product-update:{connectionId:N}:{productId:N}:");
        return await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && ((x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith(createPrefix))
                    || (x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey.StartsWith(updatePrefix))))
            // A send that never left the panel carried nothing there: cancelled before its first run, or stopped on that one run
            // because the connection or its write switch was off. After a second run nothing proves the first did not go out.
            .Where(x => !(x.Status == JobStatus.Cancelled && x.AttemptCount == 0)
                && !(x.Status == JobStatus.Blocked && x.AttemptCount <= 1 && x.LastErrorCode != null && NeverSentCodes.Contains(x.LastErrorCode)))
            .Select(x => new PublicationSend(x.JobType, x.Status, x.PayloadJson, x.CompletedAt))
            .ToListAsync(cancellationToken);
    }

    // Whether a send may not be in what the marketplace's list showed at that read.
    internal static bool MayBeNewer(PublicationSend send, DateTimeOffset readAt) => send.CompletedAt is not { } completed || completed > readAt - SendSettle;

    // The item lists of a create or update job of this card that carry attributes; null when the payload is not one of this card.
    // An update counts only for the request it sends: an approved product's job keeps the whole card beside its content request
    // (ProductUpdateComposer.Split), which never goes, so a picture update carried no attribute (21-6). A job that does not say
    // which it sent may have carried either.
    internal static IReadOnlyList<string>? AttributeLists(string jobType, string payloadJson, Guid productId)
    {
        try
        {
            if (jobType == MarketplaceJobTypes.ProductCreate)
                return JsonSerializer.Deserialize<ProductPublicationJobPayload>(payloadJson, JsonOptions) is { } create && create.ProductId == productId
                    ? CarryingAttributes([create.PayloadJson]) : null;
            return JsonSerializer.Deserialize<ProductUpdateJobPayload>(payloadJson, JsonOptions) is { } update && update.ProductId == productId
                ? CarryingAttributes([update.Mode == ApprovedMode ? null : update.UnapprovedPayloadJson, update.Mode == UnapprovedMode ? null : update.ApprovedContentPayloadJson]) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private const string ApprovedMode = "APPROVED";
    private const string UnapprovedMode = "UNAPPROVED";

    // Whether a readable job of the card says which of its lists went out: a create has one, an update by its mode.
    private static bool SaysWhatItSent(string jobType, string payloadJson) => jobType == MarketplaceJobTypes.ProductCreate
        || JsonSerializer.Deserialize<ProductUpdateJobPayload>(payloadJson, JsonOptions)?.Mode is ApprovedMode or UnapprovedMode;

    private static List<string> CarryingAttributes(IEnumerable<string?> payloads) =>
        [.. payloads.OfType<string>().Where(payload => Items(payload).Any(item => Attributes(item) is not null))];

    private static JsonElement? Attributes(JsonElement item) =>
        item.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Array ? attributes : null;

    // The Trendyol attribute ids the items of a payload carry.
    internal static IEnumerable<string> FieldIds(string payloadJson) =>
        AttributesOfItems(payloadJson).SelectMany(attributes => attributes.EnumerateArray())
            .Where(attribute => attribute.ValueKind == JsonValueKind.Object && attribute.TryGetProperty("attributeId", out _))
            .Select(attribute => attribute.GetProperty("attributeId"))
            .Select(id => id.ValueKind == JsonValueKind.Number ? id.GetRawText() : id.GetString() ?? "")
            .ToList();

    // The attribute list of each item of a payload that carries one.
    internal static IEnumerable<JsonElement> AttributesOfItems(string payloadJson) => Items(payloadJson).Select(Attributes).OfType<JsonElement>();

    private static List<JsonElement> Items(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                ? [.. items.EnumerateArray().Select(item => item.Clone())]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
