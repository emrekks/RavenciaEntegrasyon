using System.Reflection;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Imports;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The stage-result types of the publication composers, the Shopify CSV import and the instant return decision. A stage
// that stops with a SUCCEEDED result would end the flow silently, so the refusal-only types throw on one; the return
// decision, which stops with OK answers on purpose, says Stop(answer) or Continue(value) by name instead.
public sealed class StageResultGuardTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    [Fact]
    public void Publication_stages_stop_with_a_refusal_and_throw_on_a_succeeded_result()
    {
        foreach (var composer in new[] { typeof(HepsiburadaProductPublicationComposer), typeof(PazaramaProductPublicationComposer) })
        {
            var stage = composer.GetNestedType("Stage", Private)!;
            var refusal = ServiceResult<ProductPublicationDraft>.Fail("X", "refused", 422);
            var stopped = Convert(stage, refusal);
            Assert.True((bool)stage.GetProperty("Stops")!.GetValue(stopped)!);
            Assert.Same(refusal, stage.GetProperty("Refusal")!.GetValue(stopped));

            var succeeded = ServiceResult<ProductPublicationDraft>.Ok(new(Guid.Empty, "", "", "", "", []));
            var thrown = Assert.Throws<TargetInvocationException>(() => Convert(stage, succeeded));
            Assert.Contains("only with a refusal", Assert.IsType<InvalidOperationException>(thrown.InnerException).Message);
        }
    }

    [Fact]
    public void Shopify_csv_import_stage_stops_with_a_refusal_and_throws_on_a_succeeded_result()
    {
        var stage = typeof(ShopifyOrderCsvImportService).GetNestedType("ImportStage`1", Private)!.MakeGenericType(typeof(int));
        var refusal = ServiceResult<ShopifyOrderCsvImportResult>.Fail("X", "refused", 422);
        Assert.Same(refusal, stage.GetProperty("Refusal")!.GetValue(Convert(stage, refusal)));

        var succeeded = new ServiceResult<ShopifyOrderCsvImportResult>(null, null);
        var thrown = Assert.Throws<TargetInvocationException>(() => Convert(stage, succeeded));
        Assert.Contains("only with a refusal", Assert.IsType<InvalidOperationException>(thrown.InnerException).Message);
    }

    [Fact]
    public void Instant_return_stage_has_no_implicit_conversion_from_a_result_and_keeps_both_meanings_by_name()
    {
        var service = typeof(ReturnDecisionService);
        var stage = service.GetNestedType("InstantStage`1", Private)!.MakeGenericType(typeof(int));
        // The only implicit conversion left is from the Stop(answer) marker: a ServiceResult no longer becomes a stop.
        var conversions = stage.GetMethods(Private).Where(method => method.Name == "op_Implicit").ToList();
        Assert.Equal(service.GetNestedType("InstantStop", Private), Assert.Single(conversions).GetParameters().Single().ParameterType);

        // Stop(ok answer) still stops, with that answer (the earlier decision read back, the "verifying" answer).
        var okAnswer = new ServiceResult<ReturnDetailView>(null, null);
        var stop = service.GetMethod("Stop", Private)!.Invoke(null, [okAnswer])!;
        var stopped = Assert.Single(conversions).Invoke(null, [stop])!;
        Assert.Same(okAnswer, stage.GetProperty("Answer")!.GetValue(stopped));

        var continued = service.GetMethods(Private).Single(method => method.Name == "Continue").MakeGenericMethod(typeof(int)).Invoke(null, [7])!;
        Assert.Null(stage.GetProperty("Answer")!.GetValue(continued));
        Assert.Equal(7, stage.GetProperty("Value")!.GetValue(continued));
    }

    private static object Convert(Type stage, object result) =>
        stage.GetMethods(Private).Single(method => method.Name == "op_Implicit").Invoke(null, [result])!;
}
