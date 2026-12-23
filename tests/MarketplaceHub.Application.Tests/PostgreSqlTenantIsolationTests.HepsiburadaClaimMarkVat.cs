using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The VAT side of J5: a Hepsiburada claim names no VAT rate, so the line of an order built from it holds none (0, which the
// invoice gate stops); the real order read brings the rate, and a later claim-built read does not take it away again.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task J5_TheRealHepsiburadaOrderReadBringsTheVatRate_AndAClaimBuiltReadKeepsIt()
    {
        var tenant = NewTenant("j5-hb-claim-vat");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        connection.Environment = "PRODUCTION";
        await SeedTenantAndConnectionAsync(tenant, connection);
        const string orderNumber = "j5-vat-order-1";
        var claimBuilt = new RemoteOrder(orderNumber, orderNumber, fixture.Now.AddDays(-3), DateTimeOffset.UnixEpoch, "TRY", 50m, 0m, 50m,
            TrendyolJsonMapper.WithReturnClaimReadModelMark("""{"customerName":"Alıcı"}"""), "{}", "{}",
            [new RemoteOrderLine("j5-vat-line-1", "SKU-J5-VAT", null, "Ürün", 1m, 50m, null, "ClaimCreated", "{}")], [], "{}");
        var real = claimBuilt with
        {
            LastModifiedAt = fixture.Now.AddDays(-2),
            CustomerSnapshotJson = """{"customerName":"Alıcı"}""",
            Lines = [new RemoteOrderLine("j5-vat-line-1", "SKU-J5-VAT", null, "Ürün", 1m, 50m, 20m, "Delivered", "{}")]
        };
        // Newer than the real read, so its lines are applied; its raw status shows that they were.
        var claimAgain = claimBuilt with
        {
            LastModifiedAt = fixture.Now.AddDays(-1),
            Lines = [new RemoteOrderLine("j5-vat-line-1", "SKU-J5-VAT", null, "Ürün", 1m, 50m, null, "ClaimAccepted", "{}")]
        };
        var port = new SequenceOrderPort(claimBuilt, real, claimAgain);
        async Task<(decimal VatRate, string? RawStatus)> ReadAsync()
        {
            await RunClaimMarkReadAsync(tenant.Id, connection.Id, port, orderNumber);
            await using var check = fixture.CreateContext();
            var line = await check.OrderLines.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            return (line.VatRate, line.RawStatus);
        }
        try
        {
            Assert.Equal((0m, "ClaimCreated"), await ReadAsync());
            Assert.Equal((20m, "Delivered"), await ReadAsync());
            Assert.Equal((20m, "ClaimAccepted"), await ReadAsync());
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.JobVariantResults.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }
}
