using System.Runtime.CompilerServices;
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
// connections those name, by primary key (RunningSendRows, which the sends' end notices read too).
internal sealed partial class BackgroundRunService
{
    public async Task<IReadOnlyList<RunningSendView>> RunningSendsAsync(Guid tenantId, IReadOnlyList<Guid> startedJobIds, CancellationToken cancellationToken)
    {
        var started = startedJobIds.Take(RunningSendPolicy.MaximumStartedJobIds).ToArray();
        var rows = await RunningSendRows.Open(db, tenantId, started).ToListAsync(cancellationToken);
        var sends = await RunningSendRows.GroupAsync(db, tenantId, rows, cancellationToken);
        return [.. sends
            .Select(send => new RunningSendView($"{send.Jobs[0].Row.Id:N}", send.PlatformCode, send.Operation,
                RunningSendPolicy.RowState(send.Jobs.Select(job => RunningSendPolicy.State(OpenStatus(job.Row.Status), job.Row.LastErrorCode))),
                send.Subject, send.Products, send.ProductId, send.Jobs[0].Row.CreatedAt))
            .OrderByDescending(view => view.StartedAt).ThenByDescending(view => view.Key, StringComparer.Ordinal)
            .Take(RunningSendPolicy.MaximumListed)];
    }

    private static JobStatus OpenStatus(string status) => status switch
    {
        "LEASED" => JobStatus.Leased,
        "RETRY_SCHEDULED" => JobStatus.RetryScheduled,
        _ => JobStatus.Pending
    };
}

// The send jobs as Çalışanlar and the sends' end notices (RunningSendNotices) name them: what each payload says about its
// products and its kind, grouped into sends (one store's jobs of one correlation id doing one thing) with the model they are
// about.
internal static class RunningSendRows
{
    // A Shopify update-only publication carries this mark in its productSet (ShopifyHttpClient.MarkUpdateOnly writes it
    // without spaces).
    private const string UpdateOnlyMark = "\"" + ShopifyHttpClient.UpdateOnlyKey + "\":true";

    internal sealed record Row(Guid Id, Guid TenantId, Guid? ConnectionId, string JobType, string Status, string? LastErrorCode, string? LastErrorSummary, DateTimeOffset CreatedAt,
        DateTimeOffset? CompletedAt, string CorrelationId, string? ProductId, string? VariantId, string? CardIds, string? LineVariantIds, string? Fields, bool Close, bool HoldPrice,
        bool HoldStock, bool UpdateOnly);

    internal sealed record Card(Guid Id, string Title, Guid? FamilyId, string? ModelCode);

    // One store's jobs of one send doing one thing, oldest first, each with the cards it names. Subject is the model's code (its
    // name when it has none) when the send is about one model (Products = 1), and ProductId a card of it to open.
    internal sealed record Send(Guid ConnectionId, string PlatformCode, string StoreName, string Operation, string CorrelationId, IReadOnlyList<SendJob> Jobs,
        string? Subject, int Products, Guid? ProductId);

    internal sealed record SendJob(Row Row, IReadOnlyList<Card> Cards);

    // A price/stock send names its card (ProductId) or its variant (VariantId); one that names neither ("Stok ve Fiyatı Yeniden
    // Gönder") its lines' variants. A sale status job names its cards in its units. {0} and {1} are this SELECT's own values;
    // the WHERE (and ORDER, LIMIT) given goes on from {2}.
    private const string Select = """
        SELECT j."Id", j."TenantId", j."ConnectionId", j."JobType", j."Status", j."LastErrorCode", j."LastErrorSummary", j."CreatedAt", j."CompletedAt", j."CorrelationId",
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
               (j."JobType" = {0} AND position({1} IN coalesce(p.value ->> 'PayloadJson', '')) > 0) AS "UpdateOnly"
        FROM integration.jobs j
        CROSS JOIN LATERAL (SELECT CASE WHEN pg_input_is_valid(j."PayloadJson", 'jsonb') THEN j."PayloadJson"::jsonb END AS value) AS p
        """;

    private const string OpenWhere = """

        WHERE j."TenantId" = {2} AND (j."TriggerType" = {3} OR j."Id" = ANY({4})) AND j."JobType" = ANY({5}) AND j."Status" = ANY({6})
        ORDER BY j."CreatedAt" DESC, j."Id" DESC
        LIMIT {7}
        """;

    private const string JobsWhere = """

        WHERE j."TenantId" = {2} AND j."Id" = ANY({3})
        """;

    // The tenant's open send jobs a person started (RunningSendPolicy), and the open send jobs among started (the jobs a browser
    // was answered with) whoever queued them, newest first.
    internal static IQueryable<Row> Open(AppDbContext db, Guid tenantId, Guid[] started) =>
        db.Database.SqlQuery<Row>(FormattableStringFactory.Create(Select + OpenWhere, MarketplaceJobTypes.ProductCreate, UpdateOnlyMark, tenantId, RunningSendPolicy.UserTrigger, started,
            RunningSendPolicy.JobTypes.ToArray(), RunningSendPolicy.OpenStatuses.Select(JobStateMachine.StatusText).ToArray(), RunningSendPolicy.MaximumJobs));

    // The tenant's jobs by id, whatever their state.
    internal static IQueryable<Row> Jobs(AppDbContext db, Guid tenantId, Guid[] jobIds) =>
        db.Database.SqlQuery<Row>(FormattableStringFactory.Create(Select + JobsWhere, MarketplaceJobTypes.ProductCreate, UpdateOnlyMark, tenantId, jobIds));

    // The rows (one tenant's) as sends, with the variants, cards and connections they name read by primary key. A job of a
    // connection that is gone is left out.
    internal static async Task<IReadOnlyList<Send>> GroupAsync(AppDbContext db, Guid tenantId, IReadOnlyList<Row> rows, CancellationToken cancellationToken)
    {
        rows = [.. rows.Where(row => row.TenantId == tenantId && row.ConnectionId is not null)];
        if (rows.Count == 0) return [];

        var variantIds = rows.SelectMany(row => Ids(row.VariantId).Concat(Ids(row.LineVariantIds))).Distinct().ToArray();
        var cardOfVariant = variantIds.Length == 0 ? new Dictionary<Guid, Guid>() : await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id))
            .Select(x => new { x.Id, x.ProductId }).ToDictionaryAsync(x => x.Id, x => x.ProductId, cancellationToken);
        var cardsOfJob = rows.ToDictionary(row => row.Id, row => (IReadOnlyList<Guid>)[.. Ids(row.ProductId).Concat(Ids(row.CardIds))
            .Concat(Ids(row.VariantId).Concat(Ids(row.LineVariantIds)).Where(cardOfVariant.ContainsKey).Select(id => cardOfVariant[id])).Distinct()]);
        var cardIds = cardsOfJob.Values.SelectMany(ids => ids).Distinct().ToArray();
        var cards = cardIds.Length == 0 ? new Dictionary<Guid, Card>() : await (
            from card in db.Products.AsNoTracking()
            join model in db.ProductModels.AsNoTracking() on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id } into models
            from model in models.DefaultIfEmpty()
            where card.TenantId == tenantId && cardIds.Contains(card.Id)
            select new Card(card.Id, card.Title, card.FamilyId, model == null ? null : model.ModelCode)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var connectionIds = rows.Select(row => row.ConnectionId!.Value).Distinct().ToArray();
        var connections = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id))
            .Select(x => new { x.Id, x.PlatformCode, x.DisplayName }).ToDictionaryAsync(x => x.Id, cancellationToken);

        return [.. rows.Where(row => connections.ContainsKey(row.ConnectionId!.Value))
            .Select(row => (Row: row, Operation: RunningSendPolicy.Operation(row.JobType, row.UpdateOnly, row.Fields?.Split(',', StringSplitOptions.RemoveEmptyEntries), row.Close, row.HoldPrice, row.HoldStock)))
            .GroupBy(x => (x.Row.ConnectionId!.Value, x.Operation, x.Row.CorrelationId))
            .Select(group =>
            {
                var jobs = group.Select(x => x.Row).OrderBy(row => row.CreatedAt).ThenBy(row => row.Id)
                    .Select(row => new SendJob(row, [.. cardsOfJob[row.Id].Where(cards.ContainsKey).Select(id => cards[id])])).ToList();
                var known = jobs.SelectMany(job => job.Cards).DistinctBy(card => card.Id).ToList();
                var models = known.GroupBy(ModelOf).ToList();
                var one = models.Count == 1 ? known[0] : null;
                var connection = connections[group.Key.Item1];
                return new Send(group.Key.Item1, connection.PlatformCode, connection.DisplayName, group.Key.Operation, group.Key.CorrelationId, jobs,
                    one is null ? null : Subject(one), models.Count, one?.Id);
            })];
    }

    // The model a card belongs to: its family, else itself.
    internal static Guid ModelOf(Card card) => card.FamilyId ?? card.Id;

    // The model's code; a card without one is its own model ("#<card id>"), named by its title.
    internal static string Subject(Card card) =>
        card.ModelCode?.Trim() is { Length: > 0 } code && !code.StartsWith('#') ? code : card.Title.Trim();

    private static IEnumerable<Guid> Ids(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty);
}
