using System.Text;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MarketplaceHub.Infrastructure.Persistence;

// İşlem Takibi › Loglar › Ürün Hareketleri: one list of what changed on the products, read from the records that keep
// it, never copied into a table of its own:
//   - the stock ledger's stock-changing moves (orders, manual edits, file and marketplace imports, return restock) and
//     an order's stock shortfall (shown as information: stock did not change),
//   - return dispositions kept out of stock (Karantina, Hasarlı, Gelmedi; a restocked line is its ledger row),
//   - marketplace offer prices a user set, and a price read from a marketplace only when it differs from the one before,
//   - product status and panel price changes (catalog.product_change_entries, from 4 Nov 2026 on) and the cards'
//     information fields (maliyet, desi, ürün adı, barkod, KDV..., the same table, from 12 Nov 2026 on).
// Each source is read newest first over its own (tenant, time, id) index, at most a page plus one row, and the page is
// cut from their union, so a page costs a few short index scans whatever the history holds. Read-only.
public sealed class ProductActivityService(AppDbContext db) : IProductActivityService
{
    private const string LikeEscape = "\\";
    // SqlQueryRaw reads the SQL as a format string when it is given parameters, so a regex quantifier like {8} would
    // be taken for a placeholder (FormatException): the patterns spell their character runs out instead.
    private static string Run(string characterClass, int count) => string.Concat(Enumerable.Repeat(characterClass, count));
    private static readonly string UuidPattern = $"'^{Run("[0-9a-fA-F]", 8)}-{Run("[0-9a-fA-F]", 4)}-{Run("[0-9a-fA-F]", 4)}-{Run("[0-9a-fA-F]", 4)}-{Run("[0-9a-fA-F]", 12)}$'";
    private static readonly string OrderCorrelationPattern = $"'^order:{Run("[0-9a-f]", 32)}$'";

    public async Task<ServiceResult<PageResult<ProductActivityView>>> PageAsync(Guid tenantId, ProductActivityQuery request, CancellationToken cancellationToken)
    {
        var empty = ServiceResult<PageResult<ProductActivityView>>.Ok(new([], null, false));
        DateTimeOffset? afterAt = null;
        Guid? afterId = null;
        if (!string.IsNullOrWhiteSpace(request.After))
        {
            if (!JobListCursor.TryDecode(request.After, out var cursorAt, out var cursorId))
                return ServiceResult<PageResult<ProductActivityView>>.Fail("PRODUCT_ACTIVITY_CURSOR_INVALID", "Listenin devamı okunamadı. Listeyi yenileyip tekrar deneyin.", 400);
            afterAt = cursorAt.ToUniversalTime();
            afterId = cursorId;
        }
        var kinds = Codes(request.Kinds, ProductActivityKinds.All);
        if (kinds is { Length: 0 }) return empty;
        var movements = Codes(request.Movements, ProductActivityMovements.All);
        if (movements is { Length: 0 }) return empty;
        var filter = await FilterAsync(tenantId, request, cancellationToken);
        if (filter is null) return empty;
        filter = filter with { Movements = movements, IncludeInitialPrices = request.IncludeInitialPrices };
        var limit = request.EffectiveLimit;
        var parameters = filter.Parameters(tenantId);
        parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = limit + 1 });
        if (afterAt is not null)
        {
            parameters.Add(new NpgsqlParameter("after_at", NpgsqlDbType.TimestampTz) { Value = afterAt.Value });
            parameters.Add(new NpgsqlParameter("after_id", NpgsqlDbType.Uuid) { Value = afterId!.Value });
        }
        var branches = Branches(kinds ?? ProductActivityKinds.All, filter, afterAt is not null)
            .Select(branch => $"({branch.Select} {branch.From} WHERE {branch.Where} ORDER BY {branch.Time} DESC, {branch.Id} DESC LIMIT @limit)")
            .ToList();
        if (branches.Count == 0) return empty;
        var sql = $"{filter.With}SELECT * FROM ({string.Join("\nUNION ALL\n", branches)}) activity ORDER BY \"OccurredAt\" DESC, \"Id\" DESC LIMIT @limit";
        var rows = await db.Database.SqlQueryRaw<ProductActivityRow>(Escaped(sql), parameters.ToArray()).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows = rows.Take(limit).ToList();
        var nextCursor = hasMore ? JobListCursor.Encode(rows[^1].OccurredAt, rows[^1].Id) : null;
        var balances = await StockAfterAsync(tenantId, rows, cancellationToken);
        return ServiceResult<PageResult<ProductActivityView>>.Ok(new(await ViewsAsync(tenantId, rows, balances, cancellationToken), nextCursor, hasMore));
    }

    // A numbered page (İşlem Takibi › İş detayı): the cursor list's order (newest first, ties by id, so a row shows on
    // one page only), each source read newest first up to the page's end, and the rows the filters keep counted per source.
    public async Task<ServiceResult<CountedPage<ProductActivityView>>> OffsetPageAsync(Guid tenantId, ProductActivityQuery request, int skip, int take, CancellationToken cancellationToken)
    {
        var empty = ServiceResult<CountedPage<ProductActivityView>>.Ok(new([], 0));
        var kinds = Codes(request.Kinds, ProductActivityKinds.All);
        if (kinds is { Length: 0 }) return empty;
        var movements = Codes(request.Movements, ProductActivityMovements.All);
        if (movements is { Length: 0 }) return empty;
        var filter = await FilterAsync(tenantId, request, cancellationToken);
        if (filter is null) return empty;
        filter = filter with { Movements = movements, IncludeInitialPrices = request.IncludeInitialPrices };
        skip = Math.Max(0, skip);
        take = Math.Clamp(take, 1, 200);
        var branches = Branches(kinds ?? ProductActivityKinds.All, filter, withCursor: false).ToList();
        if (branches.Count == 0) return empty;
        var countSql = filter.With + string.Join("\nUNION ALL\n", branches.Select(branch => $"SELECT 'ROWS' AS \"Kind\", count(*)::int AS \"Count\" {branch.From} WHERE {branch.Where}"));
        var total = (await db.Database.SqlQueryRaw<ProductActivityCountRow>(Escaped(countSql), filter.Parameters(tenantId).ToArray()).ToListAsync(cancellationToken)).Sum(x => x.Count);
        if (total <= skip) return ServiceResult<CountedPage<ProductActivityView>>.Ok(new([], total));
        var parameters = filter.Parameters(tenantId);
        parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = skip + take });
        parameters.Add(new NpgsqlParameter("skip", NpgsqlDbType.Integer) { Value = skip });
        parameters.Add(new NpgsqlParameter("take", NpgsqlDbType.Integer) { Value = take });
        var union = branches.Select(branch => $"({branch.Select} {branch.From} WHERE {branch.Where} ORDER BY {branch.Time} DESC, {branch.Id} DESC LIMIT @limit)");
        var sql = $"{filter.With}SELECT * FROM ({string.Join("\nUNION ALL\n", union)}) activity ORDER BY \"OccurredAt\" DESC, \"Id\" DESC OFFSET @skip LIMIT @take";
        var rows = await db.Database.SqlQueryRaw<ProductActivityRow>(Escaped(sql), parameters.ToArray()).ToListAsync(cancellationToken);
        var balances = await StockAfterAsync(tenantId, rows, cancellationToken);
        return ServiceResult<CountedPage<ProductActivityView>>.Ok(new(await ViewsAsync(tenantId, rows, balances, cancellationToken), total));
    }

    // The on-hand stock right after each stock-changing row of the page. The ledger keeps no balance, but every on-hand
    // change writes a row, so it is the item's on-hand now less the deltas of the item's on-hand rows after it (in the
    // list's order, OccurredAt then Id). Only the page's rows are looked at, each summing its later rows over the
    // (tenant, item, time, id) index, so the cost follows the page, not the history.
    private async Task<Dictionary<Guid, decimal>> StockAfterAsync(Guid tenantId, List<ProductActivityRow> rows, CancellationToken cancellationToken)
    {
        var ids = rows.Where(x => x.QuantityDelta is not null && ProductActivityTypes.OnHandLedger.Contains(x.Type, StringComparer.Ordinal)).Select(x => x.Id).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var types = Literals(ProductActivityTypes.OnHandLedger);
        var sql = $"""
            SELECT e."Id" AS "Id", i."OnHand" - COALESCE(later."Total", 0) AS "After"
            FROM inventory.stock_ledger_entries e
            JOIN inventory.inventory_items i ON i."TenantId" = e."TenantId" AND i."Id" = e."InventoryItemId"
            LEFT JOIN LATERAL (
                SELECT sum(l."QuantityDelta") AS "Total" FROM inventory.stock_ledger_entries l
                WHERE l."TenantId" = e."TenantId" AND l."InventoryItemId" = e."InventoryItemId" AND (l."OccurredAt", l."Id") > (e."OccurredAt", e."Id")
                    AND l."MovementType" IN ({types})) later ON true
            WHERE e."TenantId" = @tenant AND e."Id" = ANY(@ids) AND e."MovementType" IN ({types})
            """;
        var balances = await db.Database.SqlQueryRaw<ProductActivityStockRow>(Escaped(sql),
                new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = tenantId },
                new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids })
            .ToListAsync(cancellationToken);
        return balances.ToDictionary(x => x.Id, x => x.After);
    }

    // The summary above the list: rows per kind under the list's filters, the kind filter left out.
    public async Task<ServiceResult<IReadOnlyList<ProductActivityCount>>> CountsAsync(Guid tenantId, ProductActivityQuery request, CancellationToken cancellationToken)
    {
        var movements = Codes(request.Movements, ProductActivityMovements.All);
        if (movements is { Length: 0 }) return ServiceResult<IReadOnlyList<ProductActivityCount>>.Ok([]);
        var filter = await FilterAsync(tenantId, request, cancellationToken);
        if (filter is null) return ServiceResult<IReadOnlyList<ProductActivityCount>>.Ok([]);
        filter = filter with { Movements = movements, IncludeInitialPrices = request.IncludeInitialPrices };
        var parameters = filter.Parameters(tenantId);
        var branches = Branches(ProductActivityKinds.All, filter, withCursor: false)
            .Select(branch => $"SELECT {branch.KindSql} AS \"Kind\", count(*)::int AS \"Count\" {branch.From} WHERE {branch.Where} GROUP BY 1");
        var sql = filter.With + string.Join("\nUNION ALL\n", branches);
        var counts = await db.Database.SqlQueryRaw<ProductActivityCountRow>(Escaped(sql), parameters.ToArray()).ToListAsync(cancellationToken);
        return ServiceResult<IReadOnlyList<ProductActivityCount>>.Ok(counts
            .GroupBy(x => x.Kind, StringComparer.Ordinal)
            .Select(group => new ProductActivityCount(group.Key, group.Sum(x => x.Count)))
            .OrderBy(x => x.Kind, StringComparer.Ordinal)
            .ToList());
    }

    private sealed record Branch(string Select, string From, string Where, string Time, string Id, string KindSql);

    // The filters every branch shares: the time bounds, the connections a platform filter names, and a search's LIKE
    // pattern. The variants a search names are never read into a list here (a broad search used to be cut at 1 000
    // variants, silently leaving rows out): the statement finds them itself, once, in the search_variants CTE, and each
    // branch keeps the rows whose variant (or, for a card-wide change, product) is in it.
    private sealed record Filter(DateTimeOffset? From, DateTimeOffset? To, Guid[]? ConnectionIds, string? SearchPattern, string? FoldedSearchPattern)
    {
        // Every variant whose stock code, barcode or model code holds the term, and every variant of a card whose title
        // holds it; materialised once per statement.
        public string With => SearchPattern is null ? "" : $"""
            WITH search_variants AS MATERIALIZED (
                SELECT sv."Id", sv."ProductId" FROM catalog.product_variants sv
                JOIN catalog.products sp ON sp."TenantId" = sv."TenantId" AND sp."Id" = sv."ProductId"
                WHERE sv."TenantId" = @tenant
                    AND (sv."Sku" ILIKE @search ESCAPE '{LikeEscape}' OR sv."Barcode" ILIKE @search ESCAPE '{LikeEscape}'
                        OR sv."ModelCode" ILIKE @search ESCAPE '{LikeEscape}' OR {FoldedTitle} ILIKE @search_folded ESCAPE '{LikeEscape}'))

            """;

        // The card title folded the Turkish way (TurkishSearchText), matched with the folded term.
        private static readonly string FoldedTitle = TurkishSearchText.FoldedSql("sp.\"Title\"");

        // Set after the lookups: the movement types the list is narrowed to (null: all) and whether first prices show.
        public string[]? Movements { get; init; }
        public bool IncludeInitialPrices { get; init; }
        public bool Wants(string movement) => Movements is null || Movements.Contains(movement, StringComparer.Ordinal);

        public List<NpgsqlParameter> Parameters(Guid tenantId)
        {
            var list = new List<NpgsqlParameter> { new("tenant", NpgsqlDbType.Uuid) { Value = tenantId } };
            if (From is { } from) list.Add(new("from_at", NpgsqlDbType.TimestampTz) { Value = from });
            if (To is { } to) list.Add(new("to_at", NpgsqlDbType.TimestampTz) { Value = to });
            if (ConnectionIds is not null) list.Add(new("connections", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ConnectionIds });
            if (SearchPattern is not null) list.Add(new("search", NpgsqlDbType.Text) { Value = SearchPattern });
            if (FoldedSearchPattern is not null) list.Add(new("search_folded", NpgsqlDbType.Text) { Value = FoldedSearchPattern });
            return list;
        }
    }

    // Null when nothing can match (a platform with no connection, a search that names no product).
    private async Task<Filter?> FilterAsync(Guid tenantId, ProductActivityQuery request, CancellationToken cancellationToken)
    {
        Guid[]? connectionIds = null;
        var platforms = Codes(request.Platforms, null);
        if (platforms is not null)
        {
            connectionIds = await db.PlatformConnections.AsNoTracking()
                .Where(x => x.TenantId == tenantId && platforms.Contains(x.PlatformCode))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            if (connectionIds.Length == 0) return null;
        }
        // One connection (an iş detayı's own store): within the platform filter when both are given.
        if (request.ConnectionId is { } connectionId)
        {
            if (connectionIds is not null && !connectionIds.Contains(connectionId)) return null;
            connectionIds = [connectionId];
        }
        string? pattern = null;
        string? folded = null;
        var term = request.Search?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            if (term.Length > ProductActivityQuery.MaximumSearchLength) term = term[..ProductActivityQuery.MaximumSearchLength];
            pattern = $"%{CatalogService.EscapeLike(term)}%";
            folded = TurkishSearchText.LikePattern(term);
            // A search that names no variant lists nothing: one row is enough to know, the list itself finds them all.
            var matches = await (from variant in db.ProductVariants.AsNoTracking()
                                 join product in EffectiveCatalog.Products(db) on new { variant.TenantId, variant.ProductId } equals new { product.TenantId, ProductId = product.Id }
                                 where variant.TenantId == tenantId
                                     && (EF.Functions.ILike(variant.Sku, pattern, LikeEscape)
                                         || (variant.Barcode != null && EF.Functions.ILike(variant.Barcode, pattern, LikeEscape))
                                         || (variant.ModelCode != null && EF.Functions.ILike(variant.ModelCode, pattern, LikeEscape))
                                         || EF.Functions.ILike(TurkishSearchText.Folded(product.Title)!, folded, LikeEscape))
                                 select variant.Id)
                .AnyAsync(cancellationToken);
            if (!matches) return null;
        }
        return new(request.From?.ToUniversalTime(), request.To?.ToUniversalTime(), connectionIds, pattern, folded);
    }

    private static IEnumerable<Branch> Branches(IReadOnlyCollection<string> kinds, Filter filter, bool withCursor)
    {
        // Stock ledger: the stock kind's moves and the return kind's restock, one scan.
        var ledgerTypes = new List<string>();
        if (kinds.Contains(ProductActivityKinds.Stock)) ledgerTypes.AddRange(ProductActivityTypes.StockLedger);
        if (kinds.Contains(ProductActivityKinds.Return)) ledgerTypes.AddRange(ProductActivityTypes.ReturnLedger);
        var ledgerMovement = LedgerMovementCondition(filter);
        if (ledgerTypes.Count > 0 && ledgerMovement is not null)
        {
            var connection = $"""COALESCE(o."ConnectionId", c."ConnectionId", CASE WHEN e."SourceType" = 'MARKETPLACE_CATALOG' AND e."SourceId" ~ {UuidPattern} THEN e."SourceId"::uuid END)""";
            yield return new(
                $"""
                SELECT e."Id" AS "Id", e."OccurredAt" AS "OccurredAt", e."MovementType"::text AS "Type", i."VariantId" AS "VariantId", v."ProductId" AS "ProductId",
                    e."QuantityDelta" AS "QuantityDelta", NULL::numeric AS "PreviousSalePrice", NULL::numeric AS "NewSalePrice", NULL::numeric AS "PreviousListPrice", NULL::numeric AS "NewListPrice",
                    NULL::text AS "Currency", NULL::text AS "PreviousStatus", NULL::text AS "NewStatus", NULL::text AS "Field", NULL::text AS "PreviousValue", NULL::text AS "NewValue", e."SourceType"::text AS "SourceType", e."SourceId"::text AS "Detail",
                    {connection} AS "ConnectionId", COALESCE(o."Id", c."OrderId") AS "OrderId", d."ClaimId" AS "ReturnId", e."ActorUserId" AS "ActorUserId"
                """,
                $"""
                FROM inventory.stock_ledger_entries e
                JOIN inventory.inventory_items i ON i."TenantId" = e."TenantId" AND i."Id" = e."InventoryItemId"
                LEFT JOIN catalog.product_variants v ON v."TenantId" = i."TenantId" AND v."Id" = i."VariantId"
                LEFT JOIN sales.orders o ON o."TenantId" = e."TenantId" AND o."Id" = (CASE WHEN e."CorrelationId" ~ {OrderCorrelationPattern} THEN substr(e."CorrelationId", 7)::uuid END)
                LEFT JOIN sales.return_stock_dispositions d ON e."MovementType" = 'RETURN_PASS' AND d."TenantId" = e."TenantId" AND d."IdempotencyKey" = e."IdempotencyKey"
                LEFT JOIN sales.return_claims c ON c."TenantId" = d."TenantId" AND c."Id" = d."ClaimId"
                """,
                Where($"""e."TenantId" = @tenant AND e."MovementType" IN ({Literals(ledgerTypes)}){ledgerMovement}""", filter, withCursor, "e.\"OccurredAt\"", "e.\"Id\"", connection, "i.\"VariantId\"", null),
                "e.\"OccurredAt\"", "e.\"Id\"",
                $"""CASE WHEN e."MovementType" = '{ProductActivityTypes.ReturnPass}' THEN '{ProductActivityKinds.Return}' ELSE '{ProductActivityKinds.Stock}' END""");
        }
        // Returns kept out of stock: information, the stock did not change.
        if (kinds.Contains(ProductActivityKinds.Return) && filter.Wants(ProductActivityMovements.ReturnKeptOut))
        {
            yield return new(
                """
                SELECT d."Id" AS "Id", d."CreatedAt" AS "OccurredAt", 'RETURN_' || upper(d."Disposition") AS "Type", i."VariantId" AS "VariantId", v."ProductId" AS "ProductId",
                    d."Quantity" AS "QuantityDelta", NULL::numeric AS "PreviousSalePrice", NULL::numeric AS "NewSalePrice", NULL::numeric AS "PreviousListPrice", NULL::numeric AS "NewListPrice",
                    NULL::text AS "Currency", NULL::text AS "PreviousStatus", NULL::text AS "NewStatus", NULL::text AS "Field", NULL::text AS "PreviousValue", NULL::text AS "NewValue", 'RETURN_DISPOSITION'::text AS "SourceType", d."Reason"::text AS "Detail",
                    c."ConnectionId" AS "ConnectionId", c."OrderId" AS "OrderId", d."ClaimId" AS "ReturnId", d."ActorUserId" AS "ActorUserId"
                """,
                """
                FROM sales.return_stock_dispositions d
                JOIN inventory.inventory_items i ON i."TenantId" = d."TenantId" AND i."Id" = d."InventoryItemId"
                LEFT JOIN catalog.product_variants v ON v."TenantId" = i."TenantId" AND v."Id" = i."VariantId"
                JOIN sales.return_claims c ON c."TenantId" = d."TenantId" AND c."Id" = d."ClaimId"
                """,
                Where("""d."TenantId" = @tenant AND d."Disposition" <> 'Pass'""", filter, withCursor, "d.\"CreatedAt\"", "d.\"Id\"", "c.\"ConnectionId\"", "i.\"VariantId\"", null),
                "d.\"CreatedAt\"", "d.\"Id\"", $"'{ProductActivityKinds.Return}'");
        }
        if (kinds.Contains(ProductActivityKinds.Price) && filter.Wants(ProductActivityMovements.OfferPrice))
        {
            // A user's price always counts (the first one too: it was set then); a marketplace import's only when it
            // differs from the version before, a repeat of the same price is no change.
            yield return new(
                """
                SELECT h."Id" AS "Id", h."EffectiveAt" AS "OccurredAt", 'OFFER_PRICE'::text AS "Type", o."VariantId" AS "VariantId", v."ProductId" AS "ProductId",
                    NULL::numeric AS "QuantityDelta", p."SalePrice" AS "PreviousSalePrice", h."SalePrice" AS "NewSalePrice", p."ListPrice" AS "PreviousListPrice", h."ListPrice" AS "NewListPrice",
                    h."Currency"::text AS "Currency", NULL::text AS "PreviousStatus", NULL::text AS "NewStatus", NULL::text AS "Field", NULL::text AS "PreviousValue", NULL::text AS "NewValue", h."ActorSource"::text AS "SourceType", h."Reason"::text AS "Detail",
                    o."ConnectionId" AS "ConnectionId", NULL::uuid AS "OrderId", NULL::uuid AS "ReturnId", NULL::uuid AS "ActorUserId"
                """,
                """
                FROM inventory.channel_price_history h
                JOIN inventory.channel_offers o ON o."TenantId" = h."TenantId" AND o."Id" = h."OfferId"
                LEFT JOIN catalog.product_variants v ON v."TenantId" = o."TenantId" AND v."Id" = o."VariantId"
                LEFT JOIN inventory.channel_price_history p ON p."TenantId" = h."TenantId" AND p."OfferId" = h."OfferId" AND p."PriceVersion" = h."PriceVersion" - 1
                """,
                Where("""
                    h."TenantId" = @tenant
                    AND (h."ActorSource" LIKE 'USER:%' OR (p."Id" IS NOT NULL AND (p."SalePrice" <> h."SalePrice" OR p."ListPrice" <> h."ListPrice")))
                    AND (p."Id" IS NULL OR p."SalePrice" <> h."SalePrice" OR p."ListPrice" <> h."ListPrice")
                    """ + (filter.IncludeInitialPrices ? "" : " AND p.\"Id\" IS NOT NULL"), filter, withCursor, "h.\"EffectiveAt\"", "h.\"Id\"", "o.\"ConnectionId\"", "o.\"VariantId\"", null),
                "h.\"EffectiveAt\"", "h.\"Id\"", $"'{ProductActivityKinds.Price}'");
        }
        var changeKinds = new List<string>();
        if (kinds.Contains(ProductActivityKinds.Status) && filter.Wants(ProductActivityMovements.Status)) changeKinds.Add(ProductChangeKinds.Status);
        if (kinds.Contains(ProductActivityKinds.Price) && filter.Wants(ProductActivityMovements.PanelPrice)) changeKinds.Add(ProductChangeKinds.DefaultPrice);
        // Ürün Bilgisi: the information fields whose movement the filter names (all of them when it names none).
        var fields = kinds.Contains(ProductActivityKinds.Info)
            ? ProductChangeFields.All.Where(field => filter.Wants(ProductChangeFields.Movement(field))).ToList()
            : [];
        var changeCondition = (changeKinds.Count > 0, fields.Count > 0) switch
        {
            (true, true) => $"""(x."Kind" IN ({Literals(changeKinds)}) OR (x."Kind" = '{ProductChangeKinds.Field}' AND x."Field" IN ({Literals(fields)})))""",
            (true, false) => $"""x."Kind" IN ({Literals(changeKinds)})""",
            (false, true) => $"""x."Kind" = '{ProductChangeKinds.Field}' AND x."Field" IN ({Literals(fields)})""",
            _ => null
        };
        if (changeCondition is not null)
        {
            yield return new(
                """
                SELECT x."Id" AS "Id", x."OccurredAt" AS "OccurredAt", x."Kind"::text AS "Type", x."VariantId" AS "VariantId", x."ProductId" AS "ProductId",
                    NULL::numeric AS "QuantityDelta", x."PreviousSalePrice" AS "PreviousSalePrice", x."NewSalePrice" AS "NewSalePrice", x."PreviousListPrice" AS "PreviousListPrice", x."NewListPrice" AS "NewListPrice",
                    NULL::text AS "Currency", x."PreviousStatus"::text AS "PreviousStatus", x."NewStatus"::text AS "NewStatus", x."Field"::text AS "Field", x."PreviousValue"::text AS "PreviousValue", x."NewValue"::text AS "NewValue", x."Source"::text AS "SourceType", x."Note"::text AS "Detail",
                    x."ConnectionId" AS "ConnectionId", NULL::uuid AS "OrderId", NULL::uuid AS "ReturnId", x."ActorUserId" AS "ActorUserId"
                """,
                "FROM catalog.product_change_entries x",
                Where($"""x."TenantId" = @tenant AND {changeCondition}{InitialPriceCondition(filter)}""", filter, withCursor, "x.\"OccurredAt\"", "x.\"Id\"", "x.\"ConnectionId\"", "x.\"VariantId\"", "x.\"ProductId\""),
                "x.\"OccurredAt\"", "x.\"Id\"",
                $"""CASE x."Kind" WHEN '{ProductChangeKinds.Status}' THEN '{ProductActivityKinds.Status}' WHEN '{ProductChangeKinds.Field}' THEN '{ProductActivityKinds.Info}' ELSE '{ProductActivityKinds.Price}' END""");
        }
    }

    // " AND (...)" for the ledger movements the filter names; "" when it names none of them (all), null when it names
    // movements but none of the ledger's (the branch is left out).
    private static string? LedgerMovementCondition(Filter filter)
    {
        if (filter.Movements is null) return "";
        var opening = $"""COALESCE(btrim(e."SourceId"::text), '') = '{ProductActivityPolicy.NewProductStockReason}'""";
        var conditions = new List<string>();
        foreach (var movement in filter.Movements)
        {
            var condition = movement switch
            {
                ProductActivityMovements.Sale => $"""(e."MovementType" = '{ProductActivityTypes.OrderReceived}' AND e."QuantityDelta" <= 0)""",
                ProductActivityMovements.OrderCancel => $"""(e."MovementType" = '{ProductActivityTypes.OrderReceived}' AND e."QuantityDelta" > 0)""",
                ProductActivityMovements.Shortfall => $"""e."MovementType" = '{ProductActivityTypes.OrderStockShortfall}'""",
                ProductActivityMovements.ManualStock => $"""(e."MovementType" = '{ProductActivityTypes.ManualAdjustment}' AND NOT ({opening}))""",
                ProductActivityMovements.OpeningStock => $"""(e."MovementType" = '{ProductActivityTypes.ImportOpening}' OR (e."MovementType" = '{ProductActivityTypes.ManualAdjustment}' AND {opening}))""",
                ProductActivityMovements.MarketplaceStock => $"""e."MovementType" = '{ProductActivityTypes.MarketplaceStockImport}'""",
                ProductActivityMovements.ReturnRestocked => $"""e."MovementType" = '{ProductActivityTypes.ReturnPass}'""",
                _ => null
            };
            if (condition is not null) conditions.Add(condition);
        }
        return conditions.Count == 0 ? null : $" AND ({string.Join(" OR ", conditions)})";
    }

    // A panel price change's first price (no sale price before it, or a list price alone) is left out unless asked for.
    private static string InitialPriceCondition(Filter filter) => filter.IncludeInitialPrices ? "" :
        """ AND (x."Kind" <> 'DEFAULT_PRICE' OR NOT ((x."NewSalePrice" IS NOT NULL AND x."PreviousSalePrice" IS NULL) OR (x."NewSalePrice" IS NULL AND x."PreviousListPrice" IS NULL AND x."NewListPrice" IS NOT NULL)))""";

    // A branch's conditions: its own, then the shared filters on its time, connection and variant (a card-wide change,
    // without a variant, matches by its product).
    private static string Where(string own, Filter filter, bool withCursor, string time, string id, string connection, string variant, string? product)
    {
        var where = new StringBuilder(own);
        if (withCursor) where.Append($" AND ({time}, {id}) < (@after_at, @after_id)");
        if (filter.From is not null) where.Append($" AND {time} >= @from_at");
        if (filter.To is not null) where.Append($" AND {time} <= @to_at");
        if (filter.ConnectionIds is not null) where.Append($" AND {connection} = ANY(@connections)");
        if (filter.SearchPattern is not null)
            where.Append(product is null
                ? $""" AND {variant} IN (SELECT s."Id" FROM search_variants s)"""
                : $""" AND ({variant} IN (SELECT s."Id" FROM search_variants s) OR ({variant} IS NULL AND {product} IN (SELECT s."ProductId" FROM search_variants s)))""");
        return where.ToString();
    }

    // Constant codes of this class only, never user input.
    private static string Literals(IEnumerable<string> values) => string.Join(", ", values.Select(value => $"'{value}'"));

    // SqlQueryRaw runs the text through string.Format (for {0}-style arguments), so the braces of the regex quantifiers
    // ({8}, {32}) read as missing arguments; this text names its parameters (@limit…), so every brace is literal.
    private static string Escaped(string sql) => sql.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);

    private static string[]? Codes(IReadOnlyList<string>? values, IReadOnlyList<string>? known)
    {
        var codes = (values ?? []).Select(code => code.Trim().ToUpperInvariant()).Where(code => code.Length > 0).Distinct(StringComparer.Ordinal).Take(40).ToArray();
        if (codes.Length == 0) return null;
        return known is null ? codes : codes.Where(code => known.Contains(code, StringComparer.Ordinal)).ToArray();
    }

    private async Task<IReadOnlyList<ProductActivityView>> ViewsAsync(Guid tenantId, List<ProductActivityRow> rows, IReadOnlyDictionary<Guid, decimal> stockAfter, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return [];
        var variantIds = rows.Where(x => x.VariantId is not null).Select(x => x.VariantId!.Value).Distinct().ToArray();
        var variants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id))
            .Select(x => new { x.Id, x.ProductId, x.Sku, x.Barcode, x.ModelCode, x.OptionSignature })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var productIds = rows.Select(x => x.ProductId).Concat(variants.Values.Select(x => (Guid?)x.ProductId)).Where(x => x is not null).Select(x => x!.Value).Distinct().ToArray();
        var products = await EffectiveCatalog.Products(db)
            .Where(x => x.TenantId == tenantId && productIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Title })
            .ToDictionaryAsync(x => x.Id, x => x.Title, cancellationToken);
        var media = await (from item in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on new { item.TenantId, item.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                           where item.TenantId == tenantId && productIds.Contains(item.ProductId) && item.Status == "ACTIVE" && asset.Status == "ACTIVE"
                               && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                           orderby item.SortOrder, item.Id
                           select new { item.ProductId, item.VariantId, asset.Id, asset.Classification, Url = asset.RelativePath }).ToListAsync(cancellationToken);
        var connectionIds = rows.Where(x => x.ConnectionId is not null).Select(x => x.ConnectionId!.Value).Distinct().ToArray();
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id))
            .Select(x => new { x.Id, x.PlatformCode, x.DisplayName })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var orderIds = rows.Where(x => x.OrderId is not null).Select(x => x.OrderId!.Value).Distinct().ToArray();
        var orders = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == tenantId && orderIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.OrderNumber, cancellationToken);
        var returnIds = rows.Where(x => x.ReturnId is not null).Select(x => x.ReturnId!.Value).Distinct().ToArray();
        var returns = await db.ReturnClaims.AsNoTracking()
            .Where(x => x.TenantId == tenantId && returnIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.ExternalClaimId, cancellationToken);
        var actors = rows.Select(Actor).Where(x => x is not null).Select(x => x!.Value).Distinct().ToArray();
        var users = await db.Users.AsNoTracking()
            .Where(x => actors.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.DisplayName, cancellationToken);
        string? Image(Guid? variantId, Guid productId)
        {
            var picked = (variantId is null ? null : media.FirstOrDefault(x => x.VariantId == variantId))
                ?? media.FirstOrDefault(x => x.ProductId == productId && x.VariantId == null)
                ?? media.FirstOrDefault(x => x.ProductId == productId);
            return picked is null ? null : CatalogMediaDisplay.Url(picked.Id, picked.Classification, picked.Url);
        }
        return rows.Select(row =>
        {
            var variant = row.VariantId is { } id ? variants.GetValueOrDefault(id) : null;
            Guid? productId = variant?.ProductId ?? row.ProductId;
            var title = productId is { } pid ? products.GetValueOrDefault(pid) : null;
            var connection = row.ConnectionId is { } cid ? connections.GetValueOrDefault(cid) : null;
            var actor = Actor(row);
            var type = row.Type.ToUpperInvariant();
            var options = variant?.OptionSignature?.Trim();
            (decimal? Before, decimal? After) stock = row.QuantityDelta is { } delta && stockAfter.TryGetValue(row.Id, out var after)
                ? ProductActivityPolicy.StockBalance(after, delta)
                : (null, null);
            return new ProductActivityView(row.Id, row.OccurredAt, ProductActivityPolicy.KindOfType(type), type,
                title is null ? null : productId, title, productId is { } imageProduct && title is not null ? Image(row.VariantId, imageProduct) : null,
                row.VariantId, variant?.Sku, variant?.Barcode, variant?.ModelCode, string.IsNullOrEmpty(options) || options == "-" ? null : options,
                row.QuantityDelta, stock.Before, stock.After, row.PreviousSalePrice, row.NewSalePrice, row.PreviousListPrice, row.NewListPrice, row.Currency?.Trim(),
                row.PreviousStatus, row.NewStatus, Source(row), Note(row),
                connection is null ? row.ConnectionId : connection.Id, connection?.PlatformCode, connection?.DisplayName,
                row.OrderId, row.OrderId is { } oid ? orders.GetValueOrDefault(oid) : null,
                row.ReturnId, row.ReturnId is { } rid ? returns.GetValueOrDefault(rid) : null,
                actor, actor is { } uid ? users.GetValueOrDefault(uid) : null,
                row.Field, row.PreviousValue, row.NewValue);
        }).ToList();
    }

    private static Guid? Actor(ProductActivityRow row) =>
        row.Type == ProductActivityTypes.OfferPrice ? ProductActivityPolicy.PriceHistoryActor(row.SourceType) : row.ActorUserId;

    private static string Source(ProductActivityRow row) => row.Type switch
    {
        ProductActivityTypes.OfferPrice => ProductActivityPolicy.PriceHistorySource(row.SourceType, row.Detail),
        ProductActivityTypes.Status or ProductActivityTypes.DefaultPrice or ProductActivityTypes.Field => row.SourceType,
        _ when row.SourceType == "RETURN_DISPOSITION" => ProductActivitySources.Return,
        _ => ProductActivityPolicy.LedgerSource(row.Type, row.SourceType, row.Detail)
    };

    // The free text worth showing: a manual stock change's or return disposition's reason, a change entry's note. An
    // id the ledger keeps as its source (an order line, a connection, a return number) is not text.
    private static string? Note(ProductActivityRow row) => row.Type switch
    {
        ProductActivityTypes.ManualAdjustment => row.Detail,
        ProductActivityTypes.Status or ProductActivityTypes.DefaultPrice or ProductActivityTypes.Field => row.Detail,
        _ when row.SourceType == "RETURN_DISPOSITION" => row.Detail,
        _ => null
    };
}

// One row of the union, as the SQL names its columns.
internal sealed class ProductActivityRow
{
    public Guid Id { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string Type { get; set; } = "";
    public Guid? VariantId { get; set; }
    public Guid? ProductId { get; set; }
    public decimal? QuantityDelta { get; set; }
    public decimal? PreviousSalePrice { get; set; }
    public decimal? NewSalePrice { get; set; }
    public decimal? PreviousListPrice { get; set; }
    public decimal? NewListPrice { get; set; }
    public string? Currency { get; set; }
    public string? PreviousStatus { get; set; }
    public string? NewStatus { get; set; }
    public string? Field { get; set; }
    public string? PreviousValue { get; set; }
    public string? NewValue { get; set; }
    public string SourceType { get; set; } = "";
    public string? Detail { get; set; }
    public Guid? ConnectionId { get; set; }
    public Guid? OrderId { get; set; }
    public Guid? ReturnId { get; set; }
    public Guid? ActorUserId { get; set; }
}

internal sealed class ProductActivityStockRow
{
    public Guid Id { get; set; }
    public decimal After { get; set; }
}

internal sealed class ProductActivityCountRow
{
    public string Kind { get; set; } = "";
    public int Count { get; set; }
}
