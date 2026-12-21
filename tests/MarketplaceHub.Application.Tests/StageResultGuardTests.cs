using System.Reflection;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Imports;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The stage stops of the publication composers, the Shopify CSV import and the instant return decision, all StageOutcome. A
// stage that stops with a SUCCEEDED result would end the flow silently, so the refusal-only Stop helpers throw on one; the
// return decision, which stops with OK answers on purpose, says Stop(answer) or Continue(value) by name, and StageOutcome
// has no implicit conversion from a ServiceResult.
public sealed class StageResultGuardTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    [Fact]
    public void Publication_stages_stop_with_a_refusal_and_throw_on_a_succeeded_result()
    {
        foreach (var composer in new[] { typeof(HepsiburadaProductPublicationComposer), typeof(PazaramaProductPublicationComposer) })
        {
            var refusal = ServiceResult<ProductPublicationDraft>.Fail("X", "refused", 422);
            StageOutcome<ServiceResult<ProductPublicationDraft>> stopped = Stop<ServiceResult<ProductPublicationDraft>>(composer, refusal);
            Assert.True(stopped.Stops);
            Assert.Same(refusal, stopped.Answer);

            var succeeded = ServiceResult<ProductPublicationDraft>.Ok(new(Guid.Empty, "", "", "", "", []));
            var thrown = Assert.Throws<TargetInvocationException>(() => Stop<ServiceResult<ProductPublicationDraft>>(composer, succeeded));
            Assert.Contains("only with a refusal", Assert.IsType<InvalidOperationException>(thrown.InnerException).Message);
        }
    }

    [Fact]
    public void Shopify_csv_import_stage_stops_with_a_refusal_and_throws_on_a_succeeded_result()
    {
        var service = typeof(ShopifyOrderCsvImportService);
        var refusal = ServiceResult<ShopifyOrderCsvImportResult>.Fail("X", "refused", 422);
        StageOutcome<ServiceResult<ShopifyOrderCsvImportResult>, int> stopped = Stop<ServiceResult<ShopifyOrderCsvImportResult>>(service, refusal);
        Assert.True(stopped.Stops);
        Assert.Same(refusal, stopped.Answer);

        var succeeded = new ServiceResult<ShopifyOrderCsvImportResult>(null, null);
        var thrown = Assert.Throws<TargetInvocationException>(() => Stop<ServiceResult<ShopifyOrderCsvImportResult>>(service, succeeded));
        Assert.Contains("only with a refusal", Assert.IsType<InvalidOperationException>(thrown.InnerException).Message);
    }

    [Fact]
    public void Instant_return_stage_has_no_implicit_conversion_from_a_result_and_keeps_both_meanings_by_name()
    {
        // The only implicit conversions are from the Stop(answer) and Continue(value) carriers: a ServiceResult never becomes a stop.
        var conversions = typeof(StageOutcome<ServiceResult<ReturnDetailView>, int>).GetMethods(Private).Where(method => method.Name == "op_Implicit")
            .Select(method => method.GetParameters().Single().ParameterType).ToHashSet();
        Assert.Equal(new HashSet<Type> { typeof(StageStop<ServiceResult<ReturnDetailView>>), typeof(StageContinue<int>) }, conversions);

        // Stop(ok answer) still stops, with that answer (the earlier decision read back, the "verifying" answer).
        var service = typeof(ReturnDecisionService);
        var okAnswer = new ServiceResult<ReturnDetailView>(null, null);
        StageOutcome<ServiceResult<ReturnDetailView>, int> stopped = Stop<ServiceResult<ReturnDetailView>>(service, okAnswer);
        Assert.True(stopped.Stops);
        Assert.Same(okAnswer, stopped.Answer);

        StageOutcome<ServiceResult<ReturnDetailView>, int> continued = (StageContinue<int>)service.GetMethods(Private).Single(method => method.Name == "Continue")
            .MakeGenericMethod(typeof(int)).Invoke(null, [7])!;
        Assert.False(continued.Stops);
        Assert.Equal(7, continued.Value);
    }

    private static StageStop<TAnswer> Stop<TAnswer>(Type owner, TAnswer answer) =>
        (StageStop<TAnswer>)owner.GetMethods(Private).Single(method => method.Name == "Stop" && method.ReturnType == typeof(StageStop<TAnswer>)).Invoke(null, [answer])!;
}
