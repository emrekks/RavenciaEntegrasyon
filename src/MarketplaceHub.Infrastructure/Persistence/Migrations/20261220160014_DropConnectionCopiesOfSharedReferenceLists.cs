using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DropConnectionCopiesOfSharedReferenceLists : Migration
    {
        // ARC-010 D7 (20 Dec 2026, the owner's go of 20 Dec 2026 on the verifier's "969 equal, 0 different"): the connections' own
        // copies of the shared reference lists go, and with them the two brand search indexes of integration.reference_items.
        // expand-contract: phase 2 of ARC-010 D6 (SharedReferenceWriter; its migration only adds a trigger): since D6 no read writes these rows and every
        // reader takes such a list from the shared store (ReferenceEntries.cs), so this release follows a live D6 (at least one category
        // read window and one verifier pass later).
        // 1. The two indexes (IX_reference_items_brand_name_prefix 182 MB, _trigram 87 MB on live, 20 Dec 2026) are dropped CONCURRENTLY,
        //    first (AddBrandReferenceSearchIndexes pattern: lock_timeout lifted for these statements, statement_timeout still bounds them;
        //    suppressed commands before the transactional one, docs/CI-CD-DEPLOY.md "Migration kuralları" 3). The brand picker searches
        //    the store's own indexes (AddSharedReferenceBrandSearchIndexes); what stays in reference_items is small.
        // 2. DeleteCopiesSql deletes the rows of every current snapshot of a shared marketplace and kind whose list the store holds
        //    exactly, proven entry by entry, all or nothing per snapshot: the same platform, environment, kind and scope, the same content
        //    hash and entry count, that many entries really in the store, as many own rows as the count, and none of them missing from the
        //    store or different from its entry in any column (NormalizedName, PayloadHash and SortOrder included). Those are the rows
        //    nobody reads: ReferenceEntries.cs reads such a snapshot from the store. Live, 21 Dec 2026 00:57Z (read only, this proof): 1,040,731 rows of 969
        //    current snapshots, every one of them so held and equal entry by entry, SortOrder included; 24 rows of Shopify stay. Kept:
        //    Shopify's lists (not shared), every not-current snapshot (a mapping's earlier list among them), RETIRED- (the entries mappings
        //    keep), PENDING- (a staging list), SUPERSEDED-, and any list the store does not hold entry for entry. The list rows are locked
        //    in SHARE mode first, in the same transaction: a D6 read that would change a list waits until the delete commits, so no list
        //    moves between the proof and the delete (no mapping's previous row lost, no false REFERENCE_DIFF_MISMATCH). One statement (a
        //    few tens of seconds; lock_timeout bounds a wait for a row a read holds, and the run is retried); a rerun deletes nothing. The
        //    space is reused by later rows after autovacuum; giving it back to the disk is a VACUUM FULL of the table, the owner's step
        //    (RUNBOOK-GERI-ALMA 14).
        // Down writes rows back, but not the deleted ones: RestoreCopiesSql writes the store's CURRENT version of each list, under new ids,
        // for every current snapshot whose list the store still holds by key, hash and count and that has no rows of its own (what Up
        // deleted while its list is unchanged, and every list read since). A snapshot whose store list has moved on since (another read
        // changed it) gets nothing back: its rows are gone with Up. Then the two indexes are built again CONCURRENTLY. Every Down command
        // is suppressed, so each commits alone and a rerun picks up where it stopped (the restore skips a snapshot that has rows).
        private const string SharedPlatforms = "'TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM'";
        private const string SharedKinds = "'BRANDS', 'CATEGORIES', 'CATEGORY_ATTRIBUTES', 'ATTRIBUTE_VALUES'";

        // The store's lists whose entries are all there (ItemCount is what a read wrote; the count proves it).
        private const string HeldLists = """
            held AS (
                SELECT l."Id", l."PlatformCode", l."Environment", l."ResourceType", l."ScopeExternalId", l."ContentHash", l."ItemCount"
                FROM integration.shared_reference_lists l
                WHERE l."Region" = '' AND l."ItemCount" = (SELECT count(*) FROM integration.shared_reference_items i WHERE i."ListId" = l."Id"))
            """;

        // A snapshot whose list the store holds by its key, content hash and entry count.
        private const string HeldSnapshots = """
            FROM integration.reference_snapshots s
            JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
            JOIN held l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment" AND l."ResourceType" = s."ResourceType"
                AND l."ScopeExternalId" = s."ScopeExternalId" AND l."ContentHash" = s."ContentHash" AND l."ItemCount" = s."ItemCount"
            """;

        // A current snapshot of a shared marketplace and kind, final (not a staging, kept or superseded list), whose list the store holds
        // exactly.
        private const string FinalSharedSnapshot = $"""
            WHERE c."PlatformCode" IN ({SharedPlatforms}) AND s."ResourceType" IN ({SharedKinds}) AND s."IsCurrent"
              AND s."ContentHash" NOT LIKE 'PENDING-%' AND s."ContentHash" NOT LIKE 'RETIRED-%' AND s."ContentHash" NOT LIKE 'SUPERSEDED-%'
            """;

        // Proven entry by entry, all or nothing per snapshot: as many own rows as the snapshot's count, and none of them missing from the
        // store's list or different from its entry in any column (NormalizedName, PayloadHash and SortOrder included). A hash and a count
        // alone never delete a row.
        private const string SameEntries = """
              AND (SELECT count(*) FROM integration.reference_items o WHERE o."TenantId" = s."TenantId" AND o."SnapshotId" = s."Id") = s."ItemCount"
              AND NOT EXISTS (
                  SELECT 1 FROM integration.reference_items o
                  LEFT JOIN integration.shared_reference_items i ON i."ListId" = l."Id" AND i."ExternalId" = o."ExternalId"
                  WHERE o."TenantId" = s."TenantId" AND o."SnapshotId" = s."Id"
                    AND (i."ExternalId" IS NULL
                         OR (o."ParentExternalId", o."Name", o."NormalizedName", o."Path", o."Depth", o."IsLeaf", o."IsActive", o."IsRequired",
                             o."AllowsCustomValue", o."AllowsMultipleValues", o."PayloadHash", o."SortOrder")
                            IS DISTINCT FROM (i."ParentExternalId", i."Name", i."NormalizedName", i."Path", i."Depth", i."IsLeaf", i."IsActive", i."IsRequired",
                             i."AllowsCustomValue", i."AllowsMultipleValues", i."PayloadHash", i."SortOrder")))
            """;

        // SHARE mode on the list rows first, in the delete's own transaction: a D6 read that would change a list (its FOR UPDATE row lock
        // and UPDATE, or a new list row) waits until this commits, so no list moves between the proof and the delete. Lock order: the list
        // table is the first lock this transaction takes, before any row of reference_items, the order the D6 store writers take them in
        // (the list row FOR UPDATE, then the entries and the connection rows); the index drops before it commit in their own transactions
        // and hold nothing. Only a connection that still keeps its own brand rows changes them before its copy locks the list (the diff
        // path, until its first D6 read drops them): should one meet this delete, PostgreSQL ends one side as a deadlock and the
        // migration's or the job's retry runs it again; nothing is half done.
        internal const string DeleteCopiesSql = $"""
            LOCK TABLE integration.shared_reference_lists IN SHARE MODE;
            WITH {HeldLists},
            copies AS (SELECT s."TenantId", s."Id", s."ResourceType" {HeldSnapshots} {FinalSharedSnapshot} {SameEntries})
            DELETE FROM integration.reference_items r
            USING copies
            WHERE r."TenantId" = copies."TenantId" AND r."SnapshotId" = copies."Id" AND r."ResourceType" = copies."ResourceType"
            """;

        // Down's restore: the store's version as it stands now, under new ids, for every current snapshot the store holds (see Down).
        internal const string RestoreCopiesSql = $"""
            WITH {HeldLists}
            INSERT INTO integration.reference_items ("Id", "TenantId", "ConnectionId", "SnapshotId", "ResourceType", "ExternalId", "ParentExternalId",
                "Name", "NormalizedName", "Path", "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
            SELECT gen_random_uuid(), s."TenantId", s."ConnectionId", s."Id", s."ResourceType", i."ExternalId", i."ParentExternalId",
                   i."Name", i."NormalizedName", i."Path", i."Depth", i."IsLeaf", i."IsActive", i."IsRequired", i."AllowsCustomValue", i."AllowsMultipleValues",
                   i."PayloadHash", i."SortOrder"
            {HeldSnapshots}
            JOIN integration.shared_reference_items i ON i."ListId" = l."Id"
            {FinalSharedSnapshot}
              AND NOT EXISTS (SELECT 1 FROM integration.reference_items o WHERE o."TenantId" = s."TenantId" AND o."SnapshotId" = s."Id")
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_reference_items_brand_name_prefix\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_reference_items_brand_name_trigram\"",
                suppressTransaction: true);
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);

            migrationBuilder.Sql(DeleteCopiesSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RestoreCopiesSql, suppressTransaction: true);

            migrationBuilder.Sql("SET lock_timeout = 0", suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_reference_items_brand_name_prefix\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_reference_items_brand_name_prefix\" ON integration.reference_items (\"TenantId\", \"SnapshotId\", \"NormalizedName\" COLLATE \"C\") WHERE \"ResourceType\" = 'BRANDS'",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS integration.\"IX_reference_items_brand_name_trigram\"",
                suppressTransaction: true);
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY \"IX_reference_items_brand_name_trigram\" ON integration.reference_items USING gin (\"NormalizedName\" gin_trgm_ops) WHERE \"ResourceType\" = 'BRANDS'",
                suppressTransaction: true);
            migrationBuilder.Sql("RESET lock_timeout", suppressTransaction: true);
        }
    }
}
