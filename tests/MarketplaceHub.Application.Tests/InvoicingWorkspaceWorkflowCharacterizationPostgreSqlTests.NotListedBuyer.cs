using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 25 Dec 2026: a corporate buyer with an 11-digit tax number whom the answered e-Invoice list does not hold. The invoice is an
// e-Archive to that number, never to 11111111111; every lookup here is an answer body read by the adapter's own mapper.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private const string NotListedBuyer = HepsiburadaCorporateBuyerTests.SoleProprietorTaxNumber;

    private static string TaxpayerRow(string alias, string postBoxType, string aliasType, string? deletedAt = null) => JsonSerializer.Serialize(new[]
    {
        new { taxId = NotListedBuyer, alias, title = "ÖRNEK", postBoxType, aliasType, deletedAt }
    });

    public static TheoryData<string, string> NotListedAnswers => new()
    {
        { "empty", "[]" },
        { "deleted", TaxpayerRow("urn:mail:eskipk@example.test", "PK", "INVOICE", "2025-01-01T00:00:00Z") }
    };

    private World NotListedWorld(string code)
    {
        var world = NewWorld($"wf-notlisted-{code}", platformCode: "HEPSIBURADA");
        world.Order.CustomerSnapshotJson = HepsiburadaCorporateBuyerTests.CorporateCustomer;
        world.Order.InvoiceAddressSnapshotJson = $$"""
            {"name":"Ahmet Esnaf","address":"Örnek Mah. Deneme Sk. No:1","district":"Örnek","town":"Kadıköy","city":"İstanbul","countryCode":"TR",
             "turkishIdentityNumber":"11111111111","taxNumber":"{{NotListedBuyer}}","taxOffice":"ÖRNEKVD"}
            """;
        world.Order.Derived();
        return world;
    }

    // Approved twice, and its job run twice: one invoice, one job, one request to the provider.
    [PostgreSqlTheory]
    [MemberData(nameof(NotListedAnswers))]
    public async Task ABuyerTheListDoesNotHold_GetsOneEArchiveToTheOrdersOwnNumber(string code, string answer)
    {
        var world = NotListedWorld(code);
        FakeProvider Provider() => new(TrendyolEFaturamJsonMapper.TaxPayers(answer, NotListedBuyer));
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world, provider: Provider());
            Assert.Equal((true, (string?)null, "EARSIVFATURA", "NOT_REGISTERED", NotListedBuyer), (row.CanConfirm, row.BlockedReason, row.InvoiceType, row.TaxpayerStatus, row.TaxIdentityNumber));

            var first = await ConfirmOneAsync(world, row, $"notlisted-{code}-1", Provider());
            Assert.Equal("QUEUED", first.Status);
            await ConfirmAsync(world, [row], $"notlisted-{code}-2", Provider());
            Assert.Equal(first.InvoiceId, (await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id))).Id);

            // The worker asks afresh and reads the same answer by the same rule: not EINVOICE_TAXPAYER_STATUS_CHANGED.
            var ports = new SubmissionPorts { Lookup = taxId => TrendyolEFaturamJsonMapper.TaxPayers(answer, taxId) };
            var sent = await SubmitQueuedAsync(world, first.InvoiceId!.Value, ports);
            Assert.True(sent.Succeeded, $"{sent.ErrorCode}: {sent.ErrorSummary}");
            Assert.Equal(1, ports.FreshLookups);
            await SubmitQueuedAsync(world, first.InvoiceId.Value, ports);

            using var request = JsonDocument.Parse(TrendyolEFaturamCanonicalPayload.Create(new(1, 2, null), Assert.Single(ports.Sent).PayloadJson));
            var recipient = request.RootElement.GetProperty("recipientInfo");
            Assert.Equal((NotListedBuyer, "Ahmet", "Esnaf", "ÖRNEKVD"), (recipient.GetProperty("taxId").GetString(), recipient.GetProperty("name").GetString(),
                recipient.GetProperty("surname").GetString(), recipient.GetProperty("taxOffice").GetString()));
        });
    }

    public static TheoryData<string, string> UnclearAnswers => new()
    {
        { "despatch", TaxpayerRow("urn:mail:irsaliyepk@example.test", "PK", "DESPATCH_ADVICE") },
        { "sender", TaxpayerRow("urn:mail:defaultgb@example.test", "GB", "INVOICE") },
        { "other", TaxpayerRow("urn:mail:defaultpk@example.test", "PK", "INVOICE").Replace(NotListedBuyer, HepsiburadaCorporateBuyerTests.Vkn, StringComparison.Ordinal) }
    };

    // A live row that is no invoice mailbox, or another buyer's row: the type is not known, so nothing is drafted. The same answer at
    // the worker, after an approval on an earlier "not registered", stops the request.
    [PostgreSqlTheory]
    [MemberData(nameof(UnclearAnswers))]
    public async Task ABuyerWhoseAnswerIsUnclear_StillStopsAtThePreviewAndAtTheWorker(string code, string answer)
    {
        var world = NotListedWorld(code);
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world, provider: new FakeProvider(TrendyolEFaturamJsonMapper.TaxPayers(answer, NotListedBuyer)));
            Assert.Equal((false, InvoiceIssuePolicy.EInvoiceRecipientReview.Message, "UNKNOWN"), (row.CanConfirm, row.BlockedReason, row.TaxpayerStatus));

            var approved = await RowAsync(world, provider: new FakeProvider(EInvoiceTaxpayerLookup.NotRegistered()));
            var confirmed = await ConfirmOneAsync(world, approved, $"unclear-{code}", new FakeProvider(EInvoiceTaxpayerLookup.NotRegistered()));
            var ports = new SubmissionPorts { Lookup = taxId => TrendyolEFaturamJsonMapper.TaxPayers(answer, taxId) };
            var stopped = await SubmitQueuedAsync(world, confirmed.InvoiceId!.Value, ports);
            Assert.Equal((false, InvoiceIssuePolicy.EInvoiceRecipientReviewCode), (stopped.Succeeded, stopped.ErrorCode));
            Assert.Empty(ports.Sent);
        });
    }

    // The marketplace says the buyer is an e-Invoice taxpayer and the list does not hold them: a person decides, as after a 404.
    [Theory]
    [MemberData(nameof(NotListedAnswers))]
    public void ANotListedBuyerTheMarketplaceCallsATaxpayer_IsStillAConflict(string code, string answer)
    {
        var decision = EInvoiceRecipientPolicy.Decide("TEMELFATURA", corporateRecipient: true, TrendyolEFaturamJsonMapper.TaxPayers(answer, NotListedBuyer));
        Assert.True(decision.Refusal?.Code == InvoiceIssuePolicy.EInvoiceTaxpayerConflictCode, code);
    }
}
