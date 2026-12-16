using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations
{
    // Ürün etiketleri, owner decision of 16 Dec 2026: "Şal" and "Sal" are separate tags. A tag's NameKey was the catalogue key
    // (CatalogKeyNormalizer.Key: accents, the Turkish letters and punctuation folded to ASCII); it becomes the tags' own key
    // (ProductTagNamePolicy.Key): the upper case of the composed (NFC) name with the Turkish pairs İ/i and I/ı, nothing else
    // folded. Data only: one UPDATE of catalog.product_tags."NameKey" (a handful of rows per tenant; live held none on 16 Dec).
    // No table, column, index or constraint changes, "Name" and "UpdatedAt" are not written, and the model snapshot is the same.
    //
    // The key in SQL (NewKey), step for step what ProductTagNamePolicy.Key does:
    //   normalize(.., NFC)                 the composed form;
    //   replace 'i' + U+0307 by U+0130     "i" + a combining dot above is İ;
    //   translate 'i', U+0131 to U+0130, I the Turkish pairs: i → İ, ı → I;
    //   upper(.. COLLATE pg_c_utf8)        Unicode's simple upper case of every other letter, one character for one, the same
    //                                      under every database locale (the built-in provider, PostgreSQL 17 and later; live
    //                                      and CI run 18). İ and I are upper case already.
    //
    // Why the unique index (TenantId, NameKey) cannot be violated. Write old(n) for the key the rows hold and new(n) for NewKey.
    //   1. new is finer than old: new(a) = new(b) means the composed names differ by letter case only, and old folds case too
    //      (and more), so old(a) = old(b). The rows of a tenant have different old keys (the index held), so they get
    //      different new keys.
    //   2. A new key never equals the old key another row still holds while the statement runs (PostgreSQL checks a unique
    //      index row by row): old(new(a)) = old(a) and old(old(b)) = old(b), so new(a) = old(b) gives old(a) = old(b), that is
    //      a = b.
    //   Both are pinned by ProductTagPolicyTests.The_key_is_finer_than_the_catalogue_key_the_tags_were_stored_with.
    //   3. And the statement does not rest on that proof: a row is left as it is when another row of its tenant would get the
    //      same new key or holds it now, so a row some other writer keyed differently cannot make the UPDATE fail. Such a row
    //      keeps its old key and is rekeyed at its next rename; the service compares names, not stored keys
    //      (ProductTagService.HolderAsync), so nothing reads a tag wrongly meanwhile.
    // The new key is never longer than the name (varchar(80)); the column is varchar(160).
    //
    // During the deploy the previous release still runs for a few minutes and keys a tag it creates the old way; that row is
    // found by its name all the same (HolderAsync) and rekeyed at its next rename.
    // Down writes nothing: the old key cannot be computed in SQL, and the previous release works with the new keys (it refuses a
    // name whose old key equals a stored key and otherwise inserts; the index still keeps the stored keys apart).
    public partial class ProductTagNameKeyExact : Migration
    {
        internal const string NewKey = """upper(translate(replace(normalize(t."Name", NFC), U&'i\0307', U&'\0130'), U&'i\0131', U&'\0130I') COLLATE pg_c_utf8)""";

        internal const string Rekey = $"""
            WITH keyed AS (
                SELECT t."Id", t."TenantId", t."NameKey", {NewKey} AS "NewKey" FROM catalog.product_tags t)
            UPDATE catalog.product_tags t SET "NameKey" = k."NewKey"
            FROM keyed k
            WHERE k."Id" = t."Id" AND k."NewKey" <> t."NameKey" AND char_length(k."NewKey") BETWEEN 1 AND 160
              AND NOT EXISTS (SELECT 1 FROM keyed o WHERE o."TenantId" = k."TenantId" AND o."Id" <> k."Id" AND (o."NewKey" = k."NewKey" OR o."NameKey" = k."NewKey"));
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Rekey);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
