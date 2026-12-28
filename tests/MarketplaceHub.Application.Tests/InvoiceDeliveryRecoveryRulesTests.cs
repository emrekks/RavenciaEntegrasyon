using System.Reflection;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The delivery recovery's pure rules (IJP slice I-b), pinned before they leave the processor: the recovery job's key
// (jobs already in the queue are matched by it, so it must not change by a byte), how a delivery job's payload names its
// invoice and package, which package a job covers, and which deliveries keep their own resend schedule. They are
// reached by name (some are private there), so the same table runs unchanged once they move.
public sealed class InvoiceDeliveryRecoveryRulesTests
{
    private static readonly Type Rules = typeof(InvoiceDeliveryRecoveryRules);

    private static T Call<T>(string name, Type[] parameters, params object?[] arguments)
    {
        var method = Rules.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, parameters, null)
            ?? throw new MissingMethodException(Rules.Name, name);
        return (T)method.Invoke(null, arguments)!;
    }

    private static T Constant<T>(string name) =>
        (T)(Rules.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(Rules.Name, name)).GetValue(null)!;

    private static readonly Guid InvoiceId = Guid.Parse("0193f4a2-b1c3-7d8e-9f00-112233445566");
    private static readonly Guid PackageId = Guid.Parse("0193f4a2-b1c3-7d8e-9f00-112233445577");
    private static readonly Guid OtherPackageId = Guid.Parse("0193f4a2-b1c3-7d8e-9f00-112233445588");

    [Fact]
    public void The_recovery_job_key_is_the_delivery_type_invoice_package_state_version_and_five_minute_bucket()
    {
        var key = Call<string>("RecoveryDedupKey", [typeof(Guid), typeof(Guid), typeof(long), typeof(long)], InvoiceId, PackageId, 3L, 5_867_028L);
        Assert.Equal("INVOICE_MARKETPLACE_DELIVERY:0193f4a2-b1c3-7d8e-9f00-112233445566:0193f4a2-b1c3-7d8e-9f00-112233445577:recovery:3:5867028", key);
        // It starts with the prefix every delivery job of the invoice shares (InvoiceDeliveryJobHygiene.KeyPrefix).
        Assert.StartsWith(InvoiceDeliveryJobHygiene.KeyPrefix(InvoiceId), key);
    }

    [Fact]
    public void The_recovery_codes_are_the_stored_texts()
    {
        Assert.Equal("INVOICE_DELIVERY_CONFIRMED_BY_ANOTHER_JOB", Constant<string>("DeliverySettledElsewhereCode"));
        Assert.Equal("MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS", Constant<string>("ManualDocumentPresentCode"));
    }

    [Theory]
    [InlineData("""{"invoiceId":"0193f4a2-b1c3-7d8e-9f00-112233445566","packageId":"0193f4a2-b1c3-7d8e-9f00-112233445577"}""", true, true)]
    [InlineData("""{"invoiceId":"0193f4a2-b1c3-7d8e-9f00-112233445566","manualDeliveryRetry":false}""", true, false)]
    [InlineData("""{"invoiceId":"0193f4a2-b1c3-7d8e-9f00-112233445566","packageId":42}""", true, false)]
    [InlineData("""{"invoiceId":"0193f4a2-b1c3-7d8e-9f00-112233445566","packageId":"not-a-guid"}""", true, false)]
    [InlineData("""{"packageId":"0193f4a2-b1c3-7d8e-9f00-112233445577"}""", false, false)]
    [InlineData("""{"invoiceId":"not-a-guid"}""", false, false)]
    [InlineData("not json", false, false)]
    [InlineData("[]", false, false)]
    [InlineData("""{"invoiceId":5}""", false, false)]
    public void A_delivery_job_payload_names_its_invoice_and_perhaps_its_package(string payload, bool hasTarget, bool hasPackage)
    {
        var target = Call<(Guid InvoiceId, Guid? PackageId)?>("DeliveryJobTarget", [typeof(string)], payload);
        Assert.Equal(hasTarget, target is not null);
        if (target is not { } value) return;
        Assert.Equal(InvoiceId, value.InvoiceId);
        Assert.Equal(hasPackage ? PackageId : null, value.PackageId);
    }

    // An invoice-level job (or one whose payload cannot be read) covers every package; a package job only its own.
    [Theory]
    [InlineData("""{"invoiceId":"0193f4a2-b1c3-7d8e-9f00-112233445566","packageId":"0193f4a2-b1c3-7d8e-9f00-112233445577"}""", true, false)]
    [InlineData("""{"invoiceId":"0193f4a2-b1c3-7d8e-9f00-112233445566"}""", true, true)]
    [InlineData("not json", true, true)]
    public void A_delivery_job_covers_its_own_package_or_all_of_them(string payload, bool coversOwn, bool coversOther)
    {
        Assert.Equal(coversOwn, Call<bool>("DeliveryJobCoversPackage", [typeof(string), typeof(Guid)], payload, PackageId));
        Assert.Equal(coversOther, Call<bool>("DeliveryJobCoversPackage", [typeof(string), typeof(Guid)], payload, OtherPackageId));
    }

    // An uncertain delivery (UNKNOWN) on n11, Pazarama or PTT AVM keeps its own resend schedule; every other state, and an
    // uncertain one on Trendyol, Hepsiburada or Shopify, is an automatic recovery attempt.
    [Theory]
    [InlineData("UNKNOWN", "N11", true)]
    [InlineData("UNKNOWN", "PAZARAMA", true)]
    [InlineData("UNKNOWN", "PTTAVM", true)]
    [InlineData("UNKNOWN", "TRENDYOL", false)]
    [InlineData("UNKNOWN", "HEPSIBURADA", false)]
    [InlineData("UNKNOWN", "SHOPIFY", false)]
    [InlineData("RETRYABLE_FAILURE", "N11", false)]
    [InlineData("CONFIRMATION_RETRYABLE", "PTTAVM", false)]
    public void An_uncertain_resend_is_the_uncertain_state_on_a_marketplace_that_retries_it(string stateStatus, string platformCode, bool expected) =>
        Assert.Equal(expected, Call<bool>("UncertainResendRecovery", [typeof(string), typeof(string)], stateStatus, platformCode));
}
