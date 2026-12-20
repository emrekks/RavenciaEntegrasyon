namespace MarketplaceHub.Infrastructure.Persistence;

// The test assembly sets Held before anything of it runs (TestProcessShadow), and OfferWriteModel.Configure then leaves the process's
// fixed shadow in place: every API host, worker graph and registration a test builds calls Configure, and the configured shadow one
// left behind (mirror on, folds in the background) decided the flows of every later test in the process, so a result hung on the
// order the classes ran in (StockResendPostgreSqlTests, 20 Dec 2026). The API and the worker never set it.
internal static class OfferWriteModelTestHold
{
    internal static volatile bool Held;
}
