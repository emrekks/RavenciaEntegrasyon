using System.Runtime.CompilerServices;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Application.Tests;

// The offer write model's process shadow (OfferWriteModel.Current) stays the fixed one (enabled, mirror off, folds inline) for the whole
// test run. Every API host, worker graph and registration a test builds calls OfferWriteModel.Configure (AddMarketplaceInfrastructure,
// OfferWriteShadowStartup), which made the shadow of every later test in the process the configured one (mirror on, folds in the
// background): a test's result hung on which class ran before it, and on unit tests running beside it. A test that needs another shadow
// pins it for its own flow with OfferWriteModel.Use (StockResendPostgreSqlTests, 20 Dec 2026: failed in bulk runs, passed alone).
internal static class TestProcessShadow
{
#pragma warning disable CA2255 // Before any test, fixture or host of the assembly; nothing else runs that early.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Hold() => OfferWriteModelTestHold.Held = true;
}
