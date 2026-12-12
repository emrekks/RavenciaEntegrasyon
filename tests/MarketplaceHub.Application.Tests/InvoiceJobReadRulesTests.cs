using System.Reflection;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The invoice job processor's answer-reading and mapping rules (IJP slice I-a), pinned before they leave the processor.
// They are reached by name (they are private there), so the same table runs unchanged once they move.
public sealed class InvoiceJobReadRulesTests
{
    private static readonly Type Rules = typeof(InvoicingJobProcessor);

    private static T Call<T>(string name, Type[] parameters, params object?[] arguments)
    {
        var method = Rules.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, parameters, null)
            ?? throw new MissingMethodException(Rules.Name, name);
        return (T)method.Invoke(null, arguments)!;
    }

    // Hash keys every request identity of a delivery (RequestHash) and a manual document's identity: the upper-case
    // hexadecimal SHA-256 of the UTF-8 text, byte for byte (the expected values were computed outside the code, sha256sum).
    [Theory]
    [InlineData("abc", "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD")]
    [InlineData("remote-proof:0193f4a2b1c37d8e9f00112233445566:0193f4a2b1c37d8e9f00112233445577:GIB2026000000001:https://efaturam.example.test/doc/1",
        "87BE6333B11A94B8462A917C5FAF2F7BD6525FD09E266AE64C6FA90763B55DB9")]
    public void Hash_is_the_upper_case_sha256_of_the_utf8_text(string value, string expected) =>
        Assert.Equal(expected, Call<string>("Hash", [typeof(string)], value));

    // The marketplaces' own invoice read statuses (marketplace-docs: Trendyol NotInvoiced / Received / Rejected / Invoiced;
    // Hepsiburada, Shopify and PTT AVM answer INVOICED / NOT_INVOICED / UNVERIFIED), as the delivery confirmation compares them.
    [Theory]
    [InlineData("Invoiced", "INVOICED")]
    [InlineData("NotInvoiced", "NOTINVOICED")]
    [InlineData("Received", "RECEIVED")]
    [InlineData("Rejected", "REJECTED")]
    [InlineData("INVOICED", "INVOICED")]
    [InlineData("NOT_INVOICED", "NOT_INVOICED")]
    [InlineData(MarketplaceInvoiceStatePolicy.Unverified, "UNVERIFIED")]
    [InlineData(" Invoiced ", "INVOICED")]
    [InlineData(null, "EMPTY")]
    [InlineData("  ", "EMPTY")]
    public void A_remote_delivery_status_is_compared_upper_case_and_trimmed(string? raw, string expected) =>
        Assert.Equal(expected, Call<string>("NormalizeRemoteStatus", [typeof(string)], raw));

    [Theory]
    [InlineData("""{"name":"X","pazaramaOrderId":" 0f8fad5b-d9cb-469f-a165-70867728950e "}""", "0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("""{"pazaramaOrderId":735071747}""", null)]
    [InlineData("""["pazaramaOrderId"]""", null)]
    [InlineData("{}", null)]
    [InlineData("not json", null)]
    [InlineData(null, null)]
    public void The_pazarama_order_id_is_read_from_the_customer_snapshot(string? snapshot, string? expected) =>
        Assert.Equal(expected, Call<string?>("PazaramaOrderId", [typeof(string)], snapshot));

    [Fact]
    public void A_delivery_job_names_its_package_by_a_guid_or_not_at_all()
    {
        var packageId = Guid.Parse("0193f4a2-b1c3-7d8e-9f00-112233445566");
        Assert.Equal(packageId, Call<Guid?>("ReadPackageId", [typeof(string)], $$"""{"invoiceId":"{{Guid.Empty}}","packageId":"{{packageId}}"}"""));
        Assert.Null(Call<Guid?>("ReadPackageId", [typeof(string)], """{"invoiceId":"x"}"""));
        Assert.Null(Call<Guid?>("ReadPackageId", [typeof(string)], """{"packageId":"not-a-guid"}"""));
        Assert.Null(Call<Guid?>("ReadPackageId", [typeof(string)], """{"packageId":42}"""));
        Assert.Null(Call<Guid?>("ReadPackageId", [typeof(string)], "not json"));
    }

    // Shopify's GraphQL order id (gid://shopify/Order/<id>), from the numeric id the REST reads stored or the gid itself.
    [Theory]
    [InlineData("450789469", "gid://shopify/Order/450789469")]
    [InlineData("gid://shopify/Order/450789469", "gid://shopify/Order/450789469")]
    [InlineData("#1001", null)]
    [InlineData("-450789469", null)]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void The_shopify_order_gid_is_built_only_from_a_numeric_id(string? externalOrderId, string? expected) =>
        Assert.Equal(expected, Call<string?>("ShopifyOrderGid", [typeof(string)], externalOrderId));

    [Fact]
    public void The_marketplace_read_carries_the_orders_window_and_the_packages_last_status_time()
    {
        var orderedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var modifiedAt = orderedAt.AddHours(5);
        var package = new ShipmentPackage { ExternalPackageId = "3471234567", RawStatus = "Delivered", StatusOccurredAt = orderedAt.AddDays(2) };
        var lookupTypes = new[] { typeof(DateTimeOffset?), typeof(DateTimeOffset?), typeof(string), typeof(ShipmentPackage) };
        var lookup = Call<PackageLookup?>("LookupFor", lookupTypes, orderedAt, modifiedAt, "AZ", package);
        Assert.Equal(new PackageLookup(package.StatusOccurredAt, new OrderLookupHint(orderedAt, modifiedAt, "AZ"), InvoiceOnly: true), lookup);
        Assert.Equal(new PackageLookup(null, new OrderLookupHint(orderedAt, null, null), InvoiceOnly: true), Call<PackageLookup?>("LookupFor", lookupTypes, orderedAt, null, null, null));
        // Without the order's date there is no window: the adapter reads its own default.
        Assert.Null(Call<PackageLookup?>("LookupFor", lookupTypes, null, modifiedAt, "TR", package));

        var reference = new ExternalInvoiceDeliveryReference("3471234567", "10583914730");
        var order = new Order
        {
            ExternalOrderId = "10583914730",
            OrderNumber = "10583914730",
            Currency = "TRY",
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            OrderedAt = orderedAt,
            LastRemoteModifiedAt = modifiedAt,
            StoreFrontCode = "TR"
        };
        var withTypes = new[] { typeof(ExternalInvoiceDeliveryReference), typeof(Order), typeof(ShipmentPackage) };
        Assert.Equal(reference with { Lookup = new PackageLookup(package.StatusOccurredAt, new OrderLookupHint(orderedAt, modifiedAt, "TR"), InvoiceOnly: true) },
            Call<ExternalInvoiceDeliveryReference>("WithLookup", withTypes, reference, order, package));
        Assert.Equal(reference with { Lookup = null }, Call<ExternalInvoiceDeliveryReference>("WithLookup", withTypes, reference, null, package));
    }

    // InvoiceDeliveryProofPolicy as the delivery reads it: authoritative references need both the number and the link,
    // others either; with the invoice's own links, any of them may match.
    [Fact]
    public void Exact_delivery_proof_follows_the_proof_policy()
    {
        var single = new[] { typeof(InvoiceDeliveryStatus), typeof(string), typeof(string) };
        var many = new[] { typeof(InvoiceDeliveryStatus), typeof(string), typeof(IReadOnlyCollection<string>) };
        const string number = "GIB2026000000001";
        const string link = "https://efaturam.example.test/doc/1";
        var authoritative = new InvoiceDeliveryStatus("3471234567", "Invoiced", true, number, link, ReferencesAreAuthoritative: true);
        Assert.True(Call<bool>("HasExactDeliveryProof", single, authoritative, number, link));
        Assert.False(Call<bool>("HasExactDeliveryProof", single, authoritative, number, "https://other.example.test/x"));
        var partial = authoritative with { ReferencesAreAuthoritative = false, VerifiedInvoiceLink = null };
        Assert.True(Call<bool>("HasExactDeliveryProof", single, partial, number, link));
        Assert.False(Call<bool>("HasExactDeliveryProof", single, partial, "GIB2026000000002", link));
        Assert.True(Call<bool>("HasExactDeliveryProof", many, authoritative, number, (IReadOnlyCollection<string>)["https://old.example.test/a.pdf", link]));
        Assert.False(Call<bool>("HasExactDeliveryProof", many, authoritative, number, (IReadOnlyCollection<string>)[]));
        Assert.True(Call<bool>("HasExactDeliveryProof", many, partial, number, (IReadOnlyCollection<string>)[]));
    }

    // The delivery's "micro" fields: needed for a micro export and for an order whose kind is unknown; a domestic order
    // and every other marketplace keep the domestic form (MicroExportRule).
    [Theory]
    [InlineData("HEPSIBURADA", null, "{}", false)]
    [InlineData("TRENDYOL", "TR", """{"micro":false}""", false)]
    [InlineData("TRENDYOL", "AZ", """{"micro":true}""", true)]
    [InlineData("TRENDYOL", "TR", "{}", true)]
    [InlineData(null, null, "{}", true)]
    public void Micro_export_fields_are_sent_unless_the_order_is_domestic(string? platform, string? storefront, string snapshot, bool expected) =>
        Assert.Equal(expected, Call<bool>("NeedsMicroExportInvoiceFields", [typeof(string), typeof(string), typeof(string)], platform, storefront, snapshot));
}
