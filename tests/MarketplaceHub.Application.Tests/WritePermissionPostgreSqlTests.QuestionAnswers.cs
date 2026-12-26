using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Infrastructure.Adapters;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The answer to a customer question asks no write policy of its own: the server's flag and the connection's switch hold it, on every
// marketplace that takes one (Shopify and PTT AVM have no question service). The real clients, as in the .Adapters part.
public sealed partial class WritePermissionPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task AQuestionAnswerIsHeldByEitherWriteSwitch(string platform)
    {
        foreach (var (global, connectionSwitch) in new[] { (false, true), (true, false), (false, false), (true, true) })
        {
            var seed = await SeedAsync(new GateState(platform, Global: global, Switch: connectionSwitch));
            var (sent, trace) = await AdapterAsync(seed, IntegrationOperation.Manual, async (client, context) =>
                Answer(await ((IQuestionPort)client).AnswerQuestionAsync(context, platform == "PAZARAMA" ? PazaramaGuid : "9001", "PRODUCT", "Bu bir deneme cevabıdır, gönderilmemelidir.", CancellationToken.None)));
            Assert.True(sent == (global && connectionSwitch), $"{platform}, server flag {global}, connection switch {connectionSwitch}: {trace}");
            await RetireAsync(seed);
        }
    }
}
