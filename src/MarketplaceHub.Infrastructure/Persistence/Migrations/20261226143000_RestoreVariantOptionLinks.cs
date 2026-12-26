using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceHub.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration(MigrationId)]
public sealed class RestoreVariantOptionLinks : Migration
{
    internal const string MigrationId = "20261226143000_RestoreVariantOptionLinks";

    // Until 23 Dec 2026 (65-1) an editor save of a changed variant deleted its colour and size links (catalog.variant_option_values):
    // the row marked for deletion was found again, given its value and still deleted. The card's options and values stayed, and so did
    // the variant's own option signature ("Renk: Mavi | Beden: XL"). Run read-only on live before
    // the release, this same selection resolved every variant that had lost its links.
    //
    // Only a missing link is added. A variant is left as it is when any part of its signature is not "Label: Value", names no option and
    // value of its own card written exactly so, or could mean more than one (the signature drops the inch mark: 34 may be 34"; Renk and
    // RENK); when a link it does have says another value; or when its own attribute of that name (Renk, Beden) does.
    // No link is changed or deleted, no option or value is added, no variant, card or marketplace link is written (UpdatedAt and Version
    // stay), and no job or outbox event is made. Each repaired variant is written to the audit log. A second run finds nothing to add;
    // a save of the old release running meanwhile that adds the same link wins (ON CONFLICT DO NOTHING).
    internal const string Selection = """
        WITH broken AS (
            SELECT v."TenantId" AS tenant_id, v."Id" AS variant_id, v."ProductId" AS product_id, v."OptionSignature" AS signature
            FROM catalog.product_variants v
            WHERE EXISTS (SELECT 1 FROM catalog.product_options o
                          WHERE o."TenantId" = v."TenantId" AND o."ProductId" = v."ProductId"
                            AND NOT EXISTS (SELECT 1 FROM catalog.variant_option_values l
                                            WHERE l."TenantId" = v."TenantId" AND l."VariantId" = v."Id" AND l."OptionId" = o."Id"))
        ), parts AS (
            SELECT b.tenant_id, b.variant_id, b.product_id, p.position,
                   CASE WHEN strpos(p.part, ': ') > 1 THEN btrim(split_part(p.part, ': ', 1)) END AS label,
                   CASE WHEN strpos(p.part, ': ') > 1 THEN btrim(substr(p.part, strpos(p.part, ': ') + 2)) END AS value
            FROM broken b
            CROSS JOIN LATERAL unnest(string_to_array(b.signature, ' | ')) WITH ORDINALITY AS p(part, position)
        ), candidates AS (
            SELECT p.variant_id, p.position, o."Id" AS option_id, ov."Id" AS value_id,
                   o."Label" = p.label AND ov."Label" = p.value AS exact
            FROM parts p
            JOIN catalog.product_options o ON o."TenantId" = p.tenant_id AND o."ProductId" = p.product_id AND lower(btrim(o."Label")) = lower(p.label)
            JOIN catalog.product_option_values ov ON ov."TenantId" = o."TenantId" AND ov."OptionId" = o."Id"
                AND lower(btrim(ov."Label", ' "“”')) = lower(btrim(p.value, ' "“”'))
        ), resolved AS (
            SELECT p.tenant_id, p.variant_id, p.product_id, p.position, p.label, p.value, c.option_id, c.value_id
            FROM parts p
            JOIN candidates c ON c.variant_id = p.variant_id AND c.position = p.position AND c.exact
            WHERE (SELECT count(*) FROM candidates x WHERE x.variant_id = p.variant_id AND x.position = p.position) = 1
              AND NOT EXISTS (SELECT 1 FROM catalog.variant_option_values l
                              WHERE l."TenantId" = p.tenant_id AND l."VariantId" = p.variant_id AND l."OptionId" = c.option_id AND l."OptionValueId" <> c.value_id)
              AND NOT EXISTS (SELECT 1 FROM catalog.product_attribute_assignments a
                              JOIN catalog.attribute_definitions d ON d."TenantId" = a."TenantId" AND d."Id" = a."AttributeId"
                              LEFT JOIN catalog.attribute_values av ON av."TenantId" = a."TenantId" AND av."Id" = a."ValueId"
                              WHERE a."TenantId" = p.tenant_id AND a."VariantId" = p.variant_id AND lower(btrim(d."Name")) = lower(p.label)
                                AND lower(btrim(coalesce(av."Value", a."TextValue", a."NumberValue"::text), ' "“”')) <> lower(btrim(p.value, ' "“”')))
        ), complete AS (
            SELECT p.variant_id
            FROM parts p
            LEFT JOIN resolved r ON r.variant_id = p.variant_id AND r.position = p.position
            GROUP BY p.variant_id
            HAVING count(*) = count(r.option_id) AND count(*) = count(DISTINCT r.option_id)
        ), missing AS (
            SELECT r.tenant_id, r.variant_id, r.product_id, r.option_id, r.value_id
            FROM resolved r
            JOIN complete c ON c.variant_id = r.variant_id
            WHERE NOT EXISTS (SELECT 1 FROM catalog.variant_option_values l
                              WHERE l."TenantId" = r.tenant_id AND l."VariantId" = r.variant_id AND l."OptionId" = r.option_id)
        )
        """;

    internal const string Restore = Selection + """
        , added AS (
            INSERT INTO catalog.variant_option_values ("Id", "TenantId", "VariantId", "OptionId", "OptionValueId")
            SELECT uuidv7(), m.tenant_id, m.variant_id, m.option_id, m.value_id
            FROM missing m
            ON CONFLICT ("TenantId", "VariantId", "OptionId") DO NOTHING
            RETURNING "TenantId", "VariantId"
        )
        INSERT INTO ops.audit_logs ("TenantId", "ActorUserId", "Action", "TargetType", "TargetId", "Reason", "CorrelationId", "CreatedAt")
        SELECT a."TenantId", NULL::uuid, 'VARIANT_OPTION_LINKS_RESTORED', 'ProductVariant', a."VariantId"::text,
               'Silinmiş renk ve beden bağı varyantın kendi seçeneklerinden geri kondu (' || count(*)::text || ' bağ).',
               'migration:20261226143000_RestoreVariantOptionLinks', now()
        FROM added a
        GROUP BY a."TenantId", a."VariantId";
        """;

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Restore);

    // Not reversed: the links say what the signature says, every release reads them, and a save made since may already rely on one.
    // The audit log (CorrelationId 'migration:20261226143000_RestoreVariantOptionLinks') names each repaired variant.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
