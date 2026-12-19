using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Çalışanlar's marketplace sends (RunningSendPolicy): the tenant's open jobs a person started, one row per store and send.
// SQL: one read of the open jobs on IX_jobs_Status_Priority_AvailableAt_CreatedAt (Status leads it and few jobs are open;
// live EXPLAIN 19 Dec 2026: an index scan, 0.2 ms), taking from each payload only what names its products and its kind
// (never the request bodies; the payload column is text, read as jsonb only where it parses); then the variants, cards and
// connections those name, by primary key.
internal sealed partial class BackgroundRunService
{
    // A Shopify update-only publication carries this mark in its productSet (ShopifyHttpClient.MarkUpdateOnly writes it
    // without spaces).
    private const string UpdateOnlyMark = "\"" + ShopifyHttpClient.UpdateOnlyKey + "\":true";

    private sealed record RunningSendRow(Guid Id, Guid? ConnectionId, string JobType, string Status, string? LastErrorCode, DateTimeOffset CreatedAt, string CorrelationId,
        string? ProductId, string? VariantId, string? CardIds, string? LineVariantIds, string? Fields, bool Close, bool HoldPrice, bool HoldStock, bool UpdateOnly);

    public async Task<IReadOnlyList<RunningSendView>> RunningSendsAsync(Guid tenantId, IReadOnlyList<Guid> startedJobIds, CancellationToken cancellationToken)
    {
        var types = RunningSendPolicy.JobTypes.ToArray();
        var statuses = RunningSendPolicy.OpenStatuses.Select(JobStateMachine.StatusText).ToArray();
        var started = startedJobIds.Take(RunningSendPolicy.MaximumStartedJobIds).ToArray();
        // A price/stock send names its card (ProductId) or its variant (VariantId); one that names neither ("Stok ve Fiyatı
        // Yeniden Gönder") its lines' variants. A sale status job names its cards in its units.
        var rows = await db.Database.SqlQuery<RunningSendRow>($"""
            SELECT j."Id", j."ConnectionId", j."JobType", j."Status", j."LastErrorCode", j."CreatedAt", j."CorrelationId",
                   p.value ->> 'ProductId' AS "ProductId",
                   p.value ->> 'VariantId' AS "VariantId",
                   CASE WHEN jsonb_typeof(p.value -> 'Units') = 'array' THEN
                       (SELECT string_agg(card.value, ',') FROM jsonb_array_elements(p.value -> 'Units') AS unit(value)
                        CROSS JOIN LATERAL jsonb_array_elements_text(CASE WHEN jsonb_typeof(unit.value -> 'ProductIds') = 'array' THEN unit.value -> 'ProductIds' ELSE '[]'::jsonb END) AS card(value))
                   END AS "CardIds",
                   CASE WHEN jsonb_typeof(p.value -> 'Lines') = 'array' AND p.value ->> 'ProductId' IS NULL AND p.value ->> 'VariantId' IS NULL THEN
                       (SELECT string_agg(DISTINCT line.value ->> 'VariantId', ',') FROM jsonb_array_elements(p.value -> 'Lines') AS line(value))
                   END AS "LineVariantIds",
                   CASE WHEN jsonb_typeof(p.value -> 'Fields') = 'array' THEN
                       (SELECT coalesce(string_agg(field.value, ','), '') FROM jsonb_array_elements_text(p.value -> 'Fields') AS field(value))
                   END AS "Fields",
                   coalesce(p.value ->> 'Close', '') = 'true' AS "Close",
                   coalesce(p.value ->> 'HoldPrice', '') = 'true' AS "HoldPrice",
                   coalesce(p.value ->> 'HoldStock', '') = 'true' AS "HoldStock",
                   (j."JobType" = {MarketplaceJobTypes.ProductCreate} AND position({UpdateOnlyMark} IN coalesce(p.value ->> 'PayloadJson', '')) > 0) AS "UpdateOnly"
            FROM integration.jobs j
            CROSS JOIN LATERAL (SELECT CASE WHEN pg_input_is_valid(j."PayloadJson", 'jsonb') THEN j."PayloadJson"::jsonb END AS value) AS p
            WHERE j."TenantId" = {tenantId} AND (j."TriggerType" = {RunningSendPolicy.UserTrigger} OR j."Id" = ANY({started})) AND j."JobType" = ANY({types}) AND j."Status" = ANY({statuses})
            ORDER BY j."CreatedAt" DESC, j."Id" DESC
            LIMIT {RunningSendPolicy.MaximumJobs}
            """).ToListAsync(cancellationToken);
        rows = [.. rows.Where(row => row.ConnectionId is not null)];
        if (rows.Count == 0) return [];

        var variantIds = rows.SelectMany(row => Ids(row.VariantId).Concat(Ids(row.LineVariantIds))).Distinct().ToArray();
        var cardOfVariant = variantIds.Length == 0 ? new Dictionary<Guid, Guid>() : await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id))
            .Select(x => new { x.Id, x.ProductId }).ToDictionaryAsync(x => x.Id, x => x.ProductId, cancellationToken);
        var cardsOfJob = rows.ToDictionary(row => row.Id, row => (IReadOnlyList<Guid>)[.. Ids(row.ProductId).Concat(Ids(row.CardIds))
            .Concat(Ids(row.VariantId).Concat(Ids(row.LineVariantIds)).Where(cardOfVariant.ContainsKey).Select(id => cardOfVariant[id])).Distinct()]);
        var cardIds = cardsOfJob.Values.SelectMany(ids => ids).Distinct().ToArray();
        var cards = cardIds.Length == 0 ? new Dictionary<Guid, RunningSendCard>() : await (
            from card in db.Products.AsNoTracking()
            join model in db.ProductModels.AsNoTracking() on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id } into models
            from model in models.DefaultIfEmpty()
            where card.TenantId == tenantId && cardIds.Contains(card.Id)
            select new RunningSendCard(card.Id, card.Title, card.FamilyId, model == null ? null : model.ModelCode)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var connectionIds = rows.Select(row => row.ConnectionId!.Value).Distinct().ToArray();
        var platforms = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id))
            .Select(x => new { x.Id, x.PlatformCode }).ToDictionaryAsync(x => x.Id, x => x.PlatformCode, cancellationToken);

        return [.. rows.Where(row => platforms.ContainsKey(row.ConnectionId!.Value))
            .Select(row => (Row: row, Operation: RunningSendPolicy.Operation(row.JobType, row.UpdateOnly, row.Fields?.Split(',', StringSplitOptions.RemoveEmptyEntries), row.Close, row.HoldPrice, row.HoldStock)))
            .GroupBy(x => (x.Row.ConnectionId!.Value, x.Operation, x.Row.CorrelationId))
            .Select(group =>
            {
                var jobs = group.Select(x => x.Row).OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToList();
                var known = jobs.SelectMany(row => cardsOfJob[row.Id]).Distinct().Where(cards.ContainsKey).Select(id => cards[id]).ToList();
                var models = known.GroupBy(card => card.FamilyId ?? card.Id).ToList();
                var one = models.Count == 1 ? known[0] : null;
                return new RunningSendView($"{jobs[0].Id:N}", platforms[group.Key.Item1], group.Key.Operation,
                    RunningSendPolicy.RowState(jobs.Select(row => RunningSendPolicy.State(Status(row.Status), row.LastErrorCode))),
                    one is null ? null : Subject(one), models.Count, one?.Id, jobs[0].CreatedAt);
            })
            .OrderByDescending(view => view.StartedAt).ThenByDescending(view => view.Key, StringComparer.Ordinal)
            .Take(RunningSendPolicy.MaximumListed)];
    }

    private sealed record RunningSendCard(Guid Id, string Title, Guid? FamilyId, string? ModelCode);

    // The model's code; a card without one is its own model ("#<card id>"), named by its title.
    private static string Subject(RunningSendCard card) =>
        card.ModelCode?.Trim() is { Length: > 0 } code && !code.StartsWith('#') ? code : card.Title.Trim();

    private static IEnumerable<Guid> Ids(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty);

    private static JobStatus Status(string status) => status switch
    {
        "LEASED" => JobStatus.Leased,
        "RETRY_SCHEDULED" => JobStatus.RetryScheduled,
        _ => JobStatus.Pending
    };
}
