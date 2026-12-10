using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class IntegrationJobMetadataPolicyTests
{
    [Theory]
    [InlineData("TRENDYOL_ORDER_SYNC", "orders")]
    [InlineData("RETURN_RECONCILIATION", "returns")]
    [InlineData("PRICE_INVENTORY_SYNC", "inventory")]
    [InlineData("INVOICE_RECONCILE", "invoices")]
    [InlineData("PRODUCT_UPDATE", "products")]
    [InlineData("HEPSIBURADA_REFERENCE_SYNC", "connections")]
    [InlineData(MarketplaceJobTypes.N11ReferenceSync, "connections")]
    [InlineData(MarketplaceJobTypes.PazaramaReferenceSync, "connections")]
    [InlineData(MarketplaceJobTypes.PttAvmReferenceSync, "connections")]
    [InlineData("EFATURAM_CONNECTION_TEST", "connections")]
    public void Known_job_types_have_explicit_resource(string jobType, string resource)
    {
        Assert.Equal(resource, IntegrationJobMetadataPolicy.FromJobType(jobType).ResourceType);
    }

    [Fact]
    public void Unknown_job_type_does_not_match_by_substring()
    {
        Assert.Equal("jobs", IntegrationJobMetadataPolicy.FromJobType("THIRD_PARTY_ORDERLY_TASK").ResourceType);
    }

    // Job types no rule of the policy names: they are stored as jobs/execute/system (and their job events say "jobs"). Changing that is
    // a change of stored values and of what the panel refreshes, so it is a job of its own; this list is the open record of it. A new
    // job type is either named in IntegrationJobMetadataPolicy.FromJobType or added here on purpose.
    private static readonly string[] UnmappedOnPurpose =
    [
        "CATALOG_STRUCTURE_IMPORT", "EXTERNAL_EFFECT_RECONCILE", "PANEL_FACTORY_RESET",
        "HEPSIBURADA_FINANCE_SYNC", "HEPSIBURADA_ORDER_INVOICE_RECONCILIATION", "HEPSIBURADA_ORDER_STATUS_SYNC", "HEPSIBURADA_RETURN_SYNC", "HEPSIBURADA_WEBHOOK_INGEST",
        "MARKETPLACE_QUESTION_SYNC",
        "N11_CONNECTION_TEST", "N11_ORDER_RECOVERY_SYNC", "N11_ORDER_SYNC", "N11_SETTLEMENT_SYNC",
        "PAZARAMA_CONNECTION_TEST", "PAZARAMA_FINANCE_SYNC", "PAZARAMA_ORDER_RECOVERY_SYNC", "PAZARAMA_ORDER_STATUS_SYNC", "PAZARAMA_ORDER_SYNC",
        "PTTAVM_CONNECTION_TEST", "PTTAVM_ORDER_RECOVERY_SYNC", "PTTAVM_ORDER_STATUS_SYNC", "PTTAVM_ORDER_SYNC",
        "SHOPIFY_ORDER_INVOICE_RECONCILIATION", "SHOPIFY_ORDER_RECONCILIATION", "SHOPIFY_ORDER_RECOVERY_SYNC", "SHOPIFY_ORDER_STATUS_SYNC", "SHOPIFY_ORDER_SYNC",
        "SHOPIFY_PRODUCT_SYNC", "SHOPIFY_WEBHOOK_INGEST",
        "TRENDYOL_FINANCE_SYNC", "TRENDYOL_ORDER_CARGO_INFO_RECONCILIATION", "TRENDYOL_STAGE_TEST_ORDER",
    ];

    [Fact]
    public void Every_job_type_constant_is_named_by_the_policy_or_listed_as_unmapped_on_purpose()
    {
        var constants = new[] { typeof(MarketplaceJobTypes), typeof(InvoicingJobTypes), typeof(PanelJobTypes) }
            .SelectMany(type => type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy))
            .Where(field => field.IsLiteral && field.FieldType == typeof(string) && !field.Name.EndsWith("Prefix", StringComparison.Ordinal))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var unmapped = constants.Where(type => IntegrationJobMetadataPolicy.FromJobType(type).ResourceType == IntegrationJobMetadataPolicy.UnsetResourceType)
            .Order(StringComparer.Ordinal).ToList();
        Assert.True(unmapped.SequenceEqual(UnmappedOnPurpose.Order(StringComparer.Ordinal), StringComparer.Ordinal),
            $"Unmapped job types: {string.Join(", ", unmapped.Select(x => $"\"{x}\""))}\nName a new type in IntegrationJobMetadataPolicy.FromJobType, or add it to UnmappedOnPurpose with the reason.");
        // The list names no type the policy now maps (a stale entry would hide the next one).
        Assert.All(UnmappedOnPurpose, type => Assert.Contains(type, constants));
    }

    [Fact]
    public void Hepsiburada_reference_sync_has_a_provider_specific_read_job_type()
    {
        Assert.Equal(MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.ForPlatform("hepsiburada", MarketplaceJobTypes.ReferenceSync));
        Assert.True(MarketplaceJobTypes.IsMarketplaceProcessorJob(MarketplaceJobTypes.HepsiburadaReferenceSync));
    }
}
