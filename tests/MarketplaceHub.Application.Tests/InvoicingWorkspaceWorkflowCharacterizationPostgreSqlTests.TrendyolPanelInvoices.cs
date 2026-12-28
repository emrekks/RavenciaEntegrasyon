using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Trendyol Siparişine Panelden Fatura" (tenant plan 4.2): a Trendyol order's new invoice needs it, stored or not it starts off, and the
// invoices that exist are retried and delivered without it.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private const string PanelInvoicesNeverSet = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true}""";

    [PostgreSqlTheory]
    [InlineData("TRENDYOL", false)]
    [InlineData("HEPSIBURADA", true)]
    public async Task PanelInvoices_OffStopsOnlyTheNewInvoiceOfATrendyolOrder(string platform, bool offered)
    {
        var world = NewWorld($"wf-panel-new-{platform}", platform);
        world.Marketplace.SettingsJson = PanelInvoicesNeverSet;
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.Equal((offered, offered ? null : MarketplaceInvoiceCreationPolicy.PanelInvoicesOffMessage), (row.CanConfirm, row.BlockedReason));
            var result = await ConfirmOneAsync(world, row, $"wf-panel-new-{platform}");
            Assert.Equal(offered ? "QUEUED" : "BLOCKED", result.Status);
            Assert.Equal(offered, await ReadAsync(db => db.Invoices.AnyAsync(x => x.OrderId == world.Order.Id)));
        });
    }

    // A refused draft of before stays retryable with the setting off, also when the order outgrew it and it is drafted again.
    [PostgreSqlFact]
    public async Task PanelInvoices_OffLeavesTheRetryAndTheRedraftOfAnExistingInvoice()
    {
        foreach (var outgrown in new[] { false, true })
        {
            var world = NewWorld($"wf-panel-retry-{outgrown}");
            await WithWorldAsync(world, async () =>
            {
                var invoiceId = await RefusedDraftAsync(world);
                await using (var db = fixture.CreateContext())
                {
                    if (outgrown) await db.InvoiceLines.Where(x => x.InvoiceId == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(line => line.DescriptionSnapshot, "Eski açıklama"));
                    await db.PlatformConnections.Where(x => x.Id == world.Marketplace.Id).ExecuteUpdateAsync(x => x.SetProperty(connection => connection.SettingsJson, PanelInvoicesNeverSet));
                }
                var row = await RowAsync(world);
                Assert.Equal((true, "SUBMIT_RETRY"), (row.CanConfirm, row.NextAction));
                var result = await ConfirmOneAsync(world, row, $"wf-panel-retry-{outgrown}");
                Assert.Equal(("QUEUED", !outgrown), (result.Status, result.InvoiceId == invoiceId));
            });
        }
    }
}
