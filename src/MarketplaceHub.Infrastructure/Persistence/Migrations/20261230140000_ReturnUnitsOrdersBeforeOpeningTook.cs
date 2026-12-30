using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration(MigrationId)]
public sealed class ReturnUnitsOrdersBeforeOpeningTook : Migration
{
    internal const string MigrationId = "20261230140000_ReturnUnitsOrdersBeforeOpeningTook";

    // The repair of what OpeningStockOrderPolicy now prevents: a workspace that read its old orders while the catalog import was
    // opening its stock cards had units of orders placed before the opening taken from the number the marketplace had just named.
    // Only workspaces opened on 30 Dec 2026 or later (Istanbul) are touched; an older one has counted its stock since.
    //
    // 1. A card the import opened with 0 gets the marker the import writes from this release on, dated when its variant was made.
    // 2. A card gets the units back that lines of orders placed before its opening still hold, as one marketplace stock row. It is
    //    left alone when its stock was set by hand or from the marketplace after the first of them left: that count is right.
    //    The lines keep what they took, so no later read takes it again and a later cancellation gives it back. An order placed
    //    after the opening that found the stock emptied by them takes its units from what comes back first, oldest order first.
    // 3. The shortfall of a line of an order placed before the opening becomes part of its baseline, as the policy would have
    //    written it.
    // 4. The notices of the lines that lack nothing any more close.
    //
    // The cards are locked first, by a statement of its own: a count or an order a running worker is writing is seen, not overwritten.
    // No row is changed or deleted but the card's own number and the notices' state; no job or outbox event is made (the nightly
    // stock pass sends the number where sending is open). Each repaired card is written to the audit log; a second run does nothing.
    private const string Scope = """
        WITH scoped AS (
            SELECT t."Id" AS tenant_id FROM iam.tenants t WHERE t."CreatedAt" >= TIMESTAMPTZ '2026-12-30 00:00:00+03'
        ), opened AS (
            SELECT e."TenantId" AS tenant_id, e."InventoryItemId" AS item_id, min(e."OccurredAt") AS opened_at
            FROM inventory.stock_ledger_entries e JOIN scoped s ON s.tenant_id = e."TenantId"
            WHERE e."MovementType" IN ('IMPORT_OPENING', 'IMPORT_OPENING_EMPTY') AND e."SourceType" = 'MARKETPLACE_CATALOG'
            GROUP BY 1, 2
        ), early AS (
            SELECT e."TenantId" AS tenant_id, e."InventoryItemId" AS item_id, l."Id" AS line_id, l."OrderId" AS order_id,
                   coalesce(-sum(e."QuantityDelta") FILTER (WHERE e."MovementType" = 'ORDER_RECEIVED'), 0) AS taken,
                   coalesce(sum(e."QuantityDelta") FILTER (WHERE e."MovementType" = 'ORDER_STOCK_SHORTFALL'), 0) AS shortfall,
                   min(e."RecordedAt") FILTER (WHERE e."MovementType" = 'ORDER_RECEIVED') AS first_taken_at
            FROM inventory.stock_ledger_entries e
            JOIN opened o ON o.tenant_id = e."TenantId" AND o.item_id = e."InventoryItemId"
            JOIN sales.order_lines l ON l."TenantId" = e."TenantId" AND l."Id"::text = e."SourceId"
            JOIN sales.orders s ON s."TenantId" = l."TenantId" AND s."Id" = l."OrderId"
            WHERE e."SourceType" = 'ORDER_LINE' AND e."MovementType" IN ('ORDER_RECEIVED', 'ORDER_STOCK_SHORTFALL') AND s."OrderedAt" < o.opened_at
            GROUP BY 1, 2, 3, 4
        )
        """;

    internal const string LockCards = """
        DO $lock$ BEGIN
            PERFORM 1 FROM inventory.inventory_items i
            JOIN iam.tenants t ON t."Id" = i."TenantId" AND t."CreatedAt" >= TIMESTAMPTZ '2026-12-30 00:00:00+03'
            ORDER BY i."Id" FOR UPDATE OF i;
        END $lock$;
        """;

    internal const string MarkEmptyOpenings = """
        INSERT INTO inventory.stock_ledger_entries ("Id", "TenantId", "InventoryItemId", "MovementType", "QuantityDelta", "SourceType", "SourceId", "SourceEventId", "IdempotencyKey", "OccurredAt", "RecordedAt", "CorrelationId")
        SELECT uuidv7(), i."TenantId", i."Id", 'IMPORT_OPENING_EMPTY', 0, 'MARKETPLACE_CATALOG', '20261230140000', 'opening-marker:' || i."Id"::text, 'opening-marker:' || i."Id"::text,
               v."CreatedAt", now(), 'migration:20261230140000_ReturnUnitsOrdersBeforeOpeningTook'
        FROM inventory.inventory_items i
        JOIN iam.tenants t ON t."Id" = i."TenantId" AND t."CreatedAt" >= TIMESTAMPTZ '2026-12-30 00:00:00+03'
        JOIN catalog.product_variants v ON v."TenantId" = i."TenantId" AND v."Id" = i."VariantId"
        WHERE i."ObservedRemoteQuantity" IS NOT NULL AND i."ReconciledAt" IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM inventory.stock_ledger_entries e
                          WHERE e."TenantId" = i."TenantId" AND e."InventoryItemId" = i."Id"
                            AND e."MovementType" IN ('IMPORT_OPENING', 'IMPORT_OPENING_EMPTY', 'MANUAL_ADJUSTMENT', 'MARKETPLACE_STOCK_IMPORT'))
        ON CONFLICT ("TenantId", "IdempotencyKey") DO NOTHING;
        """;

    internal const string ReturnUnits = Scope + """
        , owed AS (
            SELECT e.tenant_id, e.item_id, sum(e.taken) AS units, count(*) AS lines
            FROM early e
            WHERE e.taken > 0
            GROUP BY e.tenant_id, e.item_id
            HAVING NOT EXISTS (SELECT 1 FROM inventory.stock_ledger_entries c
                               WHERE c."TenantId" = e.tenant_id AND c."InventoryItemId" = e.item_id
                                 AND c."MovementType" IN ('MANUAL_ADJUSTMENT', 'MARKETPLACE_STOCK_IMPORT') AND c."RecordedAt" >= min(e.first_taken_at))
        ), given AS (
            INSERT INTO inventory.stock_ledger_entries ("Id", "TenantId", "InventoryItemId", "MovementType", "QuantityDelta", "SourceType", "SourceId", "SourceEventId", "IdempotencyKey", "OccurredAt", "RecordedAt", "CorrelationId")
            SELECT uuidv7(), o.tenant_id, o.item_id, 'MARKETPLACE_STOCK_IMPORT', o.units, 'MARKETPLACE_CATALOG', '20261230140000', 'opening-repair:' || o.item_id::text, 'opening-repair:' || o.item_id::text,
                   now(), now(), 'migration:20261230140000_ReturnUnitsOrdersBeforeOpeningTook'
            FROM owed o
            ON CONFLICT ("TenantId", "IdempotencyKey") DO NOTHING
            RETURNING "TenantId" AS tenant_id, "InventoryItemId" AS item_id, "QuantityDelta" AS units
        ), late AS (
            SELECT g.tenant_id, g.item_id, g.units, l."Id" AS line_id, l."OrderId" AS order_id, s."OrderedAt" AS ordered_at, sum(e."QuantityDelta") AS shortfall
            FROM given g
            JOIN opened o ON o.tenant_id = g.tenant_id AND o.item_id = g.item_id
            JOIN inventory.stock_ledger_entries e ON e."TenantId" = g.tenant_id AND e."InventoryItemId" = g.item_id
                AND e."SourceType" = 'ORDER_LINE' AND e."MovementType" = 'ORDER_STOCK_SHORTFALL'
            JOIN sales.order_lines l ON l."TenantId" = e."TenantId" AND l."Id"::text = e."SourceId"
            JOIN sales.orders s ON s."TenantId" = l."TenantId" AND s."Id" = l."OrderId" AND s."OrderedAt" >= o.opened_at
            GROUP BY 1, 2, 3, 4, 5, 6
            HAVING sum(e."QuantityDelta") > 0
        ), served AS (
            SELECT l.*, greatest(0, least(l.shortfall, l.units - coalesce(sum(l.shortfall) OVER (
                PARTITION BY l.item_id ORDER BY l.ordered_at, l.line_id ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING), 0))) AS taken
            FROM late l
        ), written AS (
            INSERT INTO inventory.stock_ledger_entries ("Id", "TenantId", "InventoryItemId", "MovementType", "QuantityDelta", "SourceType", "SourceId", "SourceEventId", "IdempotencyKey", "OccurredAt", "RecordedAt", "CorrelationId")
            SELECT uuidv7(), s.tenant_id, s.item_id, row_kind.movement, -s.taken, 'ORDER_LINE', s.line_id::text, 'opening-repair:' || s.line_id::text, 'opening-repair:' || row_kind.movement || ':' || s.line_id::text,
                   now(), now(), 'order:' || replace(s.order_id::text, '-', '')
            FROM served s CROSS JOIN (VALUES ('ORDER_RECEIVED'), ('ORDER_STOCK_SHORTFALL')) AS row_kind(movement)
            WHERE s.taken > 0
        ), change AS (
            SELECT g.tenant_id, g.item_id, g.units, g.units - coalesce((SELECT sum(s.taken) FROM served s WHERE s.item_id = g.item_id), 0) AS delta
            FROM given g
        ), moved AS (
            UPDATE inventory.inventory_items i
            SET "OnHand" = i."OnHand" + g.delta, "Available" = greatest(0, i."OnHand" + g.delta - i."Reserved"), "ProjectionVersion" = i."ProjectionVersion" + 1, "Version" = i."Version" + 1
            FROM change g
            WHERE i."TenantId" = g.tenant_id AND i."Id" = g.item_id
            RETURNING i."TenantId" AS tenant_id, i."VariantId" AS variant_id, g.units
        )
        INSERT INTO ops.audit_logs ("TenantId", "ActorUserId", "Action", "TargetType", "TargetId", "Reason", "CorrelationId", "CreatedAt")
        SELECT m.tenant_id, NULL::uuid, 'OPENING_STOCK_REPAIRED', 'ProductVariant', m.variant_id::text,
               'Stok pazaryerinden alınmadan önce verilmiş siparişlerin ikinci kez düşürdüğü stok geri kondu (' || trim_scale(m.units)::text || ' adet).',
               'migration:20261230140000_ReturnUnitsOrdersBeforeOpeningTook', now()
        FROM moved m;
        """;

    internal const string SettleShortfalls = Scope + """
        , short AS (
            SELECT e.*, row_kind.movement, row_kind.sign
            FROM early e CROSS JOIN (VALUES ('ORDER_STOCK_BASELINE', 1), ('ORDER_STOCK_SHORTFALL', -1)) AS row_kind(movement, sign)
            WHERE e.shortfall > 0
        )
        INSERT INTO inventory.stock_ledger_entries ("Id", "TenantId", "InventoryItemId", "MovementType", "QuantityDelta", "SourceType", "SourceId", "SourceEventId", "IdempotencyKey", "OccurredAt", "RecordedAt", "CorrelationId")
        SELECT uuidv7(), s.tenant_id, s.item_id, s.movement, s.sign * s.shortfall, 'ORDER_LINE', s.line_id::text, 'opening-repair:' || s.line_id::text, 'opening-repair:' || s.movement || ':' || s.line_id::text,
               now(), now(), 'order:' || replace(s.order_id::text, '-', '')
        FROM short s
        ON CONFLICT ("TenantId", "IdempotencyKey") DO NOTHING;
        """;

    internal const string CloseNotices = """
        UPDATE ops.operational_issues i
        SET "Status" = 'Resolved', "ResolvedAt" = now(), "ResolutionKind" = 'AUTO'
        FROM inventory.stock_ledger_entries e
        JOIN iam.tenants t ON t."Id" = e."TenantId" AND t."CreatedAt" >= TIMESTAMPTZ '2026-12-30 00:00:00+03'
        WHERE e."SourceType" = 'ORDER_LINE' AND e."MovementType" = 'ORDER_STOCK_SHORTFALL' AND e."IdempotencyKey" = 'opening-repair:ORDER_STOCK_SHORTFALL:' || e."SourceId"
          AND i."TenantId" = e."TenantId" AND i."Code" = 'STOCK_ORDER_CONSUMPTION_BLOCKED' AND i."Status" <> 'Resolved'
          AND i."DedupeKey" = 'stock-order-consumption:' || replace(e."SourceId", '-', '')
          AND (SELECT sum(x."QuantityDelta") FROM inventory.stock_ledger_entries x
               WHERE x."TenantId" = e."TenantId" AND x."SourceType" = 'ORDER_LINE' AND x."SourceId" = e."SourceId" AND x."MovementType" = 'ORDER_STOCK_SHORTFALL') <= 0;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(LockCards);
        migrationBuilder.Sql(MarkEmptyOpenings);
        migrationBuilder.Sql(ReturnUnits);
        migrationBuilder.Sql(SettleShortfalls);
        migrationBuilder.Sql(CloseNotices);
    }

    // Not reversed: the units are the marketplace's own count, and orders read since rest on it. The audit log names each repaired card.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
