using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The instant return decision (ProcessReturnActionInstantAsync), pinned before it is broken into stages. Each scenario
// records, step by step, the answer the panel gets (every refusal code and text, the claim view), the exact command the
// marketplace receives with its idempotency key, the read-back, and at the end every row the tenant holds (decision,
// effect record, verification job, evidence, claim, lines, stock and its ledger). Covered: an accepted approval that puts
// stock back, a decision on some lines, a rejection with evidence, a refusal, a quota answer, an unclear answer, a call
// that throws, a read-back that fails, conflicts or finds the claim cancelled, the same key again, every gate (write
// switch, flow switch, environment, capability, version, status) and the input refusals, on Trendyol, Hepsiburada and N11.
[Collection("postgres-integration")]
public sealed class InstantReturnDecisionGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private static readonly byte[] EvidenceBytes = Encoding.UTF8.GetBytes("%PDF-golden-evidence");

    private sealed record World(GoldenRun Run, GoldenMarketplace Port, Guid ClaimId, Guid[] LineIds, Guid UserId, Guid EvidenceId, Guid BadChecksumId, Guid WrongSizeId);

    private sealed record Seed(string Platform, string Environment = "PRODUCTION", bool WritesOn = true, bool FlowOn = true,
        ReturnClaimStatus Status = ReturnClaimStatus.ActionRequired, string RawStatus = "WaitingInAction", string? CustomerRequest = null,
        string? ReasonCode = null, string LineStatus = "WaitingInAction", bool Capability = false);

    private async Task<World> SeedAsync(Seed seed)
    {
        var run = new GoldenRun(fixture, seed.Platform) { Environment = seed.Environment, ConnectionSettingsJson = seed.WritesOn ? "{\"ExternalWritesEnabled\":true}" : null };
        run.Settings["FeatureFlags:ExternalWrites"] = "true";
        var port = new GoldenMarketplace();
        port.StoredFiles["stored/evidence.pdf"] = EvidenceBytes;
        port.StoredFiles["stored/bad-checksum.pdf"] = EvidenceBytes;
        port.StoredFiles["stored/wrong-size.pdf"] = EvidenceBytes;
        var userId = run.NewId();
        run.Known[userId] = "actor";
        Guid claimId = Guid.Empty, evidenceId = Guid.Empty, badChecksumId = Guid.Empty, wrongSizeId = Guid.Empty;
        var lineIds = new Guid[2];
        await run.SeedAsync(db =>
        {
            var tenantId = run.Tenant.Id;
            var connectionId = run.Connection.Id;
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = run.NewId(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = MarketplaceExternalWritePolicies.Return, IntervalSeconds = 0, Enabled = seed.FlowOn, Version = 1 });
            if (seed.Capability)
                db.PlatformCapabilities.Add(new PlatformCapability { Id = run.NewId(), TenantId = tenantId, ConnectionId = connectionId, Code = MarketplaceCapabilities.ReturnWrite, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = "V1", Environment = seed.Environment, StoreScope = "store-golden", Version = 0 });
            var order = GoldenSeeds.NewOrder(run, "R-ORDER", Start.AddDays(-5));
            db.Orders.Add(order);
            var product = new Product { Id = run.NewId(), TenantId = tenantId, Title = "İade ürünü", Description = "", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
            run.Known[product.Id] = "product";
            db.Products.Add(product);
            var claim = new ReturnClaim
            {
                Id = run.NewId(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                OrderId = order.Id,
                ExternalClaimId = "R-CLAIM",
                Status = seed.Status,
                RawStatus = seed.RawStatus,
                CustomerRequest = seed.CustomerRequest,
                ReasonCode = seed.ReasonCode,
                LastRemoteModifiedAt = Start.AddDays(-1),
                CreatedAt = Start,
                UpdatedAt = Start,
                Version = 1
            };
            claimId = claim.Id;
            run.Known[claim.Id] = "claim";
            db.ReturnClaims.Add(claim);
            for (var index = 1; index <= 2; index++)
            {
                var sku = $"R-SKU-{index}";
                var variant = new ProductVariant { Id = run.NewId(), TenantId = tenantId, ProductId = product.Id, SortOrder = index, Sku = sku, SkuNormalized = sku, OptionSignature = $"Beden={index}", CreatedAt = Start, UpdatedAt = Start, Version = 1 };
                run.Known[variant.Id] = $"variant-{index}";
                var orderLine = new OrderLine { Id = run.NewId(), TenantId = tenantId, OrderId = order.Id, VariantId = variant.Id, ExternalLineId = $"OL-{index}", Sku = sku, TitleSnapshot = $"Ürün {index}", OrderedQuantity = 2m, UnitPrice = 50m, VatRate = 20m, RawStatus = "Delivered" };
                run.Known[orderLine.Id] = $"order-line-{index}";
                var returnLine = new ReturnLine { Id = run.NewId(), TenantId = tenantId, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = $"CI-{index}", Quantity = 2m, RawStatus = seed.LineStatus };
                run.Known[returnLine.Id] = $"return-line-{index}";
                lineIds[index - 1] = returnLine.Id;
                db.ProductVariants.Add(variant);
                db.OrderLines.Add(orderLine);
                db.ReturnLines.Add(returnLine);
                // Only the first line's variant has a MAIN stock row: the second cannot go back to stock.
                if (index == 1)
                {
                    var item = new InventoryItem { Id = run.NewId(), TenantId = tenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 3m, Available = 3m };
                    run.Known[item.Id] = "stock-1";
                    db.InventoryItems.Add(item);
                }
            }
            var sha = Convert.ToHexString(SHA256.HashData(EvidenceBytes));
            FileAsset Asset(string name, string path, string hash, long size)
            {
                var asset = new FileAsset { Id = run.NewId(), TenantId = tenantId, Classification = "RETURN_EVIDENCE", RelativePath = path, OriginalNameSafe = $"{name}.pdf", MimeType = "application/pdf", SizeBytes = size, Sha256 = hash, Status = "ACTIVE", CreatedAt = Start };
                run.Known[asset.Id] = name;
                db.FileAssets.Add(asset);
                return asset;
            }
            evidenceId = Asset("evidence", "stored/evidence.pdf", sha, EvidenceBytes.Length).Id;
            badChecksumId = Asset("bad-checksum", "stored/bad-checksum.pdf", new string('0', 64), EvidenceBytes.Length).Id;
            wrongSizeId = Asset("wrong-size", "stored/wrong-size.pdf", sha, EvidenceBytes.Length + 1).Id;
        });
        port.Answers["returns.IssueReasons"] = _ => AdapterResult<IReadOnlyList<ReturnIssueReason>>.Success([new("R-EVIDENCE", "Kanıtlı neden", true), new("R-PLAIN", "Kanıtsız neden", false)]);
        return new(run, port, claimId, lineIds, userId, evidenceId, badChecksumId, wrongSizeId);
    }

    private MarketplaceSalesService Service(AppDbContext db, World world) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().AddInMemoryCollection(world.Run.Settings).Build(),
            null!, world.Port, world.Port, world.Port, world.Run.Clock);

    private async Task StepAsync(World world, string label, ReturnDecisionCommand command, string key, long? version = null, Guid? claimId = null)
    {
        long current;
        await using (var check = fixture.CreateContext())
            current = await check.ReturnClaims.AsNoTracking().Where(x => x.Id == world.ClaimId).Select(x => x.Version).SingleAsync();
        ServiceResult<ReturnDetailView> result;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            result = await Service(db, world).ProcessReturnActionInstantAsync(world.Run.Tenant.Id, world.UserId, claimId ?? world.ClaimId, version ?? current, command, key, "golden", CancellationToken.None);
        world.Run.Runs.Add(new { Run = label, Result = result, Calls = world.Port.Calls.ToList() });
        world.Port.Calls.Clear();
        world.Run.Clock.Advance(TimeSpan.FromMinutes(1));
    }

    private static AdapterResult<RemoteReturnClaim> Claim(string status, string line1, string line2, string? cargo = null) =>
        AdapterResult<RemoteReturnClaim>.Success(new("R-CLAIM", "R-ORDER", status, "R-REASON", "Neden metni", Start.AddDays(2), Start.AddMinutes(-5),
            [new("CI-1", "OL-1", 2m, RawStatus: line1), new("CI-2", "OL-2", 2m, RawStatus: line2)], "{}", CargoProviderName: cargo, CargoTrackingNumber: cargo is null ? null : "TRK-R"));

    private static void Accepts(World world, string status = "Accepted") =>
        world.Port.Answers["returns.Execute"] = args => AdapterResult<ReturnActionResult>.Success(new(((ReturnActionCommand)args[0]!).ExternalClaimId, status, "return-op-1"));

    private static ReturnDecisionCommand Approve(IReadOnlyList<Guid>? lines = null, IReadOnlyList<ReturnStockLineCommand>? stock = null, IReadOnlyList<Guid>? stockLineIds = null, bool addToStock = false, string? finalizedWith = null) =>
        new("APPROVE", null, null, null, lines, finalizedWith, addToStock, stockLineIds, stock);

    private static ReturnDecisionCommand Reject(string reason, string explanation, IReadOnlyList<Guid>? evidence = null, IReadOnlyList<Guid>? lines = null, ReturnShipmentCommand? shipment = null) =>
        new("REJECT", reason, explanation, evidence, lines, ReturnShipment: shipment);

    public static TheoryData<string> Scenarios => new()
    {
        "trendyol-approve-accepted-with-stock", "trendyol-approve-one-line-then-the-other", "trendyol-reject-with-evidence", "trendyol-refused",
        "trendyol-quota", "trendyol-uncertain", "trendyol-call-throws", "trendyol-readback-failed", "trendyol-readback-conflict",
        "trendyol-readback-cancelled", "trendyol-input-refusals", "trendyol-evidence-refusals", "trendyol-writes-off", "trendyol-flow-off",
        "trendyol-environment-invalid", "trendyol-not-actionable", "trendyol-lines-settled", "trendyol-exchange-request",
        "hepsiburada-stage-approve", "hepsiburada-missing-invoice", "hepsiburada-preapproval", "hepsiburada-production-unverified", "n11-reject"
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AnInstantReturnDecisionAnswersSendsAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var world = await RunScenarioAsync(scenario);
        await world.Run.MatchesAsync($"ReturnDecisions/instant-{scenario}.golden.json");
    }

    private async Task<string?> AskAsync(World world, ReturnDecisionCommand command)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var version = await db.ReturnClaims.AsNoTracking().Where(x => x.Id == world.ClaimId).Select(x => x.Version).SingleAsync();
        var answer = await Service(db, world).ProcessReturnActionInstantAsync(world.Run.Tenant.Id, world.UserId, world.ClaimId, version, command, "karar", "anahtar", CancellationToken.None);
        return answer.Error?.Code;
    }

    private static int Sent(World world) => world.Port.Calls.Count(call => call.ToString()!.Contains("returns.Execute", StringComparison.Ordinal));

    // The key of a decision belongs to that very decision: anything else asked of the same return under it is refused and never sent.
    // Without the effect (a decision from before the request was kept, or one the retention cleaned) its own fields decide.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADecisionsKeyRefusesAnyOtherDecisionOnTheSameReturn(bool requestKept)
    {
        const string conflict = "IDEMPOTENCY_KEY_CONFLICT";
        async Task ForgetAsync(World world) { if (requestKept) return; await using var db = fixture.CreateContext(); await db.ExternalEffectRecords.Where(x => x.TenantId == world.Run.Tenant.Id).ExecuteDeleteAsync(); }

        var approved = await SeedAsync(new("TRENDYOL"));
        Accepts(approved);
        approved.Port.Answers["returns.Get"] = _ => Claim("Accepted", "Accepted", "WaitingInAction");
        var first = approved.LineIds[0];
        var asked = Approve([first], [new(first, 1m)]);
        Assert.Null(await AskAsync(approved, asked));
        await ForgetAsync(approved);
        Assert.Null(await AskAsync(approved, asked));
        Assert.Equal(conflict, await AskAsync(approved, Approve(approved.LineIds, [new(first, 1m)])));
        Assert.Equal(conflict, await AskAsync(approved, Approve([approved.LineIds[1]], [new(first, 1m)])));
        Assert.Equal(conflict, await AskAsync(approved, Approve([first], [new(first, 2m)])));
        Assert.Equal(conflict, await AskAsync(approved, Approve([first])));
        Assert.Equal(conflict, await AskAsync(approved, Reject("R-PLAIN", "ret", lines: [first])));
        Assert.Equal(1, Sent(approved));

        var rejected = await SeedAsync(new("TRENDYOL"));
        Accepts(rejected, "Rejected");
        rejected.Port.Answers["returns.Get"] = _ => Claim("Rejected", "Rejected", "Rejected");
        Assert.Null(await AskAsync(rejected, Reject("R-PLAIN", "ret")));
        await ForgetAsync(rejected);
        Assert.Null(await AskAsync(rejected, Reject("R-PLAIN", " ret ")));
        Assert.Equal(conflict, await AskAsync(rejected, Reject("R-EVIDENCE", "ret")));
        Assert.Equal(conflict, await AskAsync(rejected, Reject("R-PLAIN", "başka")));
        if (requestKept) Assert.Equal(conflict, await AskAsync(rejected, Reject("R-PLAIN", "ret", [rejected.EvidenceId])));
        Assert.Equal(1, Sent(rejected));
    }

    // A named line the marketplace had already closed is left out of the decision: the honest repeat names it again and is answered.
    [PostgreSqlFact]
    public async Task ADecisionsKeyAnswersItsRepeatThoughAClosedLineWasLeftOut()
    {
        var world = await SeedAsync(new("TRENDYOL"));
        Accepts(world);
        world.Port.Answers["returns.Get"] = _ => Claim("Accepted", "Accepted", "Accepted");
        await using (var db = fixture.CreateContext()) await db.ReturnLines.Where(x => x.Id == world.LineIds[1]).ExecuteUpdateAsync(set => set.SetProperty(x => x.RawStatus, "Accepted"));
        Assert.Null(await AskAsync(world, Approve(world.LineIds)));
        await using (var db = fixture.CreateContext()) Assert.Equal([world.LineIds[0]], (await db.ReturnDecisions.SingleAsync(x => x.TenantId == world.Run.Tenant.Id)).ReturnLineIds!);
        Assert.Null(await AskAsync(world, Approve(world.LineIds)));
        Assert.Equal("IDEMPOTENCY_KEY_CONFLICT", await AskAsync(world, Approve([world.LineIds[0]])));
        Assert.Equal(1, Sent(world));
    }

    private async Task<World> RunScenarioAsync(string scenario)
    {
        World world;
        switch (scenario)
        {
            case "trendyol-approve-accepted-with-stock":
                world = await SeedAsync(new("TRENDYOL"));
                Accepts(world);
                world.Port.Answers["returns.Get"] = _ => Claim("Accepted", "Accepted", "Accepted", "ARAS");
                await StepAsync(world, "approve", Approve(stock: [new(world.LineIds[0], 1m)]), " golden-approve ");
                await StepAsync(world, "same-key-again", Approve(stock: [new(world.LineIds[0], 1m)]), "golden-approve");
                await StepAsync(world, "same-key-on-another-claim", Approve(), "golden-approve", claimId: world.Run.NewId());
                break;
            case "trendyol-approve-one-line-then-the-other":
                world = await SeedAsync(new("TRENDYOL"));
                Accepts(world);
                world.Port.Answers["returns.Get"] = _ => Claim("Accepted", "Accepted", "WaitingInAction");
                await StepAsync(world, "approve-first-line", Approve(lines: [world.LineIds[0]], addToStock: true), "golden-first");
                world.Port.Answers["returns.Get"] = _ => Claim("Accepted", "Accepted", "Rejected");
                await StepAsync(world, "reject-the-rest", Reject("R-PLAIN", " ikinci satır "), "golden-rest");
                await StepAsync(world, "nothing-left", Approve(), "golden-nothing");
                break;
            case "trendyol-reject-with-evidence":
                world = await SeedAsync(new("TRENDYOL"));
                Accepts(world, "Rejected");
                world.Port.Answers["returns.Get"] = _ => Claim("Rejected", "Rejected", "Rejected");
                await StepAsync(world, "reject-without-evidence", Reject("R-EVIDENCE", "kanıt yok"), "golden-no-evidence");
                await StepAsync(world, "reject", Reject("R-EVIDENCE", "kanıtlı ret", [world.EvidenceId, world.EvidenceId]), "golden-reject");
                break;
            case "trendyol-refused":
                world = await SeedAsync(new("TRENDYOL"));
                world.Port.Answers["returns.Execute"] = _ => AdapterResult<ReturnActionResult>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Validation, "REMOTE_VALIDATION", 400));
                await StepAsync(world, "approve", Approve(addToStock: false, stockLineIds: [world.LineIds[0]]), "golden-refused");
                await StepAsync(world, "same-key-again", Approve(addToStock: false, stockLineIds: [world.LineIds[0]]), "golden-refused");
                world.Port.Answers["returns.Execute"] = _ => AdapterResult<ReturnActionResult>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Validation, "REMOTE_VALIDATION"));
                await StepAsync(world, "new-key-no-status", Approve(), "golden-refused-2");
                break;
            case "trendyol-quota":
                world = await SeedAsync(new("TRENDYOL"));
                world.Port.Answers["returns.Execute"] = _ => AdapterResult<ReturnActionResult>.Failure(GoldenMarketplace.Error(AdapterErrorClass.RateLimit, "RATE_LIMITED", 429));
                await StepAsync(world, "approve", Approve(), "golden-quota");
                break;
            case "trendyol-uncertain":
                world = await SeedAsync(new("TRENDYOL"));
                world.Port.Answers["returns.Execute"] = _ => AdapterResult<ReturnActionResult>.Failure(GoldenMarketplace.Error(AdapterErrorClass.TransientNetwork, "NETWORK_TIMEOUT"));
                await StepAsync(world, "approve", Approve(stock: [new(world.LineIds[0], 2m)]), "golden-uncertain");
                await StepAsync(world, "same-key-again", Approve(stock: [new(world.LineIds[0], 2m)]), "golden-uncertain");
                await StepAsync(world, "new-key-same-lines", Approve(), "golden-uncertain-2");
                break;
            case "trendyol-call-throws":
                world = await SeedAsync(new("TRENDYOL"));
                world.Port.Answers["returns.Execute"] = _ => throw new InvalidOperationException("golden: connection reset");
                await StepAsync(world, "approve", Approve(), "golden-throws");
                break;
            case "trendyol-readback-failed":
                world = await SeedAsync(new("TRENDYOL"));
                Accepts(world, "Rejected");
                world.Port.Answers["returns.Get"] = _ => AdapterResult<RemoteReturnClaim>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "REMOTE_5XX", 503));
                await StepAsync(world, "reject", Reject("R-PLAIN", "okunamadı"), "golden-readback-failed");
                break;
            case "trendyol-readback-conflict":
                world = await SeedAsync(new("TRENDYOL"));
                Accepts(world);
                world.Port.Answers["returns.Get"] = _ => Claim("Rejected", "Rejected", "Rejected");
                await StepAsync(world, "approve", Approve(stockLineIds: [world.LineIds[0]]), "golden-conflict");
                break;
            case "trendyol-readback-cancelled":
                world = await SeedAsync(new("TRENDYOL"));
                Accepts(world);
                world.Port.Answers["returns.Get"] = _ => Claim("Cancelled", "Cancelled", "Cancelled");
                await StepAsync(world, "approve", Approve(), "golden-cancelled");
                break;
            case "trendyol-input-refusals":
                world = await SeedAsync(new("TRENDYOL"));
                Accepts(world);
                await StepAsync(world, "stale-version", Approve(), "golden-in-1", version: 99);
                await StepAsync(world, "unknown-action", new("HOLD", null, null, null), "golden-in-2");
                await StepAsync(world, "preapproval-off-hepsiburada", new("PREAPPROVAL_CONFIRM", null, null, null), "golden-in-3");
                await StepAsync(world, "shipment-on-approve", Approve() with { ReturnShipment = new("X", "Y") }, "golden-in-4");
                await StepAsync(world, "line-of-another-claim", Approve(lines: [world.Run.NewId()]), "golden-in-5");
                await StepAsync(world, "finalized-with-on-trendyol", Approve(finalizedWith: "Refund"), "golden-in-6");
                await StepAsync(world, "reject-without-explanation", Reject("R-PLAIN", " "), "golden-in-7");
                await StepAsync(world, "reject-explanation-too-long", Reject("R-PLAIN", new string('a', 501)), "golden-in-8");
                await StepAsync(world, "stock-on-reject", Reject("R-PLAIN", "ret") with { AddToStock = true }, "golden-in-9");
                await StepAsync(world, "stock-zero", Approve(stock: [new(world.LineIds[0], 0m)]), "golden-in-10");
                await StepAsync(world, "stock-line-not-approved", Approve(lines: [world.LineIds[0]], stockLineIds: [world.LineIds[1]]), "golden-in-11");
                await StepAsync(world, "stock-more-than-returned", Approve(stock: [new(world.LineIds[0], 3m)]), "golden-in-12");
                await StepAsync(world, "stock-without-stock-row", Approve(stockLineIds: [world.LineIds[1]]), "golden-in-13");
                break;
            case "trendyol-evidence-refusals":
                world = await SeedAsync(new("TRENDYOL"));
                Accepts(world, "Rejected");
                await StepAsync(world, "evidence-missing", Reject("R-EVIDENCE", "ret", [world.Run.NewId()]), "golden-ev-1");
                await StepAsync(world, "evidence-checksum", Reject("R-EVIDENCE", "ret", [world.BadChecksumId]), "golden-ev-2");
                await StepAsync(world, "evidence-size", Reject("R-EVIDENCE", "ret", [world.WrongSizeId]), "golden-ev-3");
                await StepAsync(world, "evidence-after-a-good-one", Reject("R-EVIDENCE", "ret", [world.EvidenceId, world.BadChecksumId]), "golden-ev-4");
                break;
            case "trendyol-writes-off":
                world = await SeedAsync(new("TRENDYOL", WritesOn: false));
                await StepAsync(world, "approve", Approve(), "golden-writes-off");
                break;
            case "trendyol-flow-off":
                world = await SeedAsync(new("TRENDYOL", FlowOn: false));
                await StepAsync(world, "approve", Approve(), "golden-flow-off");
                break;
            case "trendyol-environment-invalid":
                world = await SeedAsync(new("TRENDYOL", Environment: "SANDBOX"));
                await StepAsync(world, "approve", Approve(), "golden-environment");
                break;
            case "trendyol-not-actionable":
                world = await SeedAsync(new("TRENDYOL", Status: ReturnClaimStatus.InTransit, RawStatus: "Created"));
                await StepAsync(world, "approve", Approve(), "golden-not-actionable");
                break;
            case "trendyol-lines-settled":
                world = await SeedAsync(new("TRENDYOL", LineStatus: "Accepted"));
                await StepAsync(world, "approve", Approve(), "golden-settled");
                break;
            case "trendyol-exchange-request":
                world = await SeedAsync(new("TRENDYOL", CustomerRequest: ReturnCustomerRequestPolicy.Change));
                await StepAsync(world, "approve", Approve(), "golden-exchange");
                break;
            case "hepsiburada-stage-approve":
                world = await SeedAsync(new("HEPSIBURADA", Environment: "STAGE", RawStatus: "Open", CustomerRequest: ReturnCustomerRequestPolicy.Refund));
                Accepts(world, "Approved");
                world.Port.Answers["returns.Get"] = _ => Claim("Approved", "Approved", "Approved");
                await StepAsync(world, "without-finalized-with", Approve(), "golden-hb-1");
                await StepAsync(world, "one-line-only", Approve(lines: [world.LineIds[0]], finalizedWith: "Refund"), "golden-hb-2");
                await StepAsync(world, "change-on-a-refund-request", Approve(finalizedWith: "Change"), "golden-hb-3");
                await StepAsync(world, "approve-refund", Approve(finalizedWith: " Refund ", stockLineIds: [world.LineIds[0]]), "golden-hb-4");
                await StepAsync(world, "again-new-key", Approve(finalizedWith: "Refund"), "golden-hb-5");
                break;
            case "hepsiburada-missing-invoice":
                world = await SeedAsync(new("HEPSIBURADA", Environment: "STAGE", RawStatus: "Open", ReasonCode: "MissingInvoice"));
                await StepAsync(world, "approve", Approve(finalizedWith: "Refund"), "golden-hb-missing");
                break;
            case "hepsiburada-preapproval":
                world = await SeedAsync(new("HEPSIBURADA", Environment: "STAGE", Status: ReturnClaimStatus.Requested, RawStatus: "AwaitingPreApproval"));
                Accepts(world, "AwaitingShipment");
                world.Port.Answers["returns.Get"] = _ => Claim("AwaitingShipment", "AwaitingShipment", "AwaitingShipment");
                await StepAsync(world, "confirm-with-extras", new("PREAPPROVAL_CONFIRM", null, "not", null), "golden-pre-1");
                await StepAsync(world, "confirm", new(" preapproval_confirm ", null, null, null), "golden-pre-2");
                break;
            case "hepsiburada-production-unverified":
                world = await SeedAsync(new("HEPSIBURADA", RawStatus: "Open"));
                await StepAsync(world, "approve", Approve(finalizedWith: "Refund"), "golden-hb-unverified");
                break;
            case "n11-reject":
                world = await SeedAsync(new("N11"));
                Accepts(world, "Rejected");
                world.Port.Answers["returns.Get"] = _ => Claim("Rejected", "Rejected", "WaitingInAction");
                await StepAsync(world, "reject-with-evidence", Reject("5", "not", [world.EvidenceId], [world.LineIds[0]], new("ARAS", "TRK-N")), "golden-n11-1");
                await StepAsync(world, "reject-without-shipment", Reject("5", "not", lines: [world.LineIds[0]]), "golden-n11-2");
                await StepAsync(world, "reject", Reject("5", "not", lines: [world.LineIds[0]], shipment: new("ARAS", "TRK-N")), "golden-n11-3");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
        return world;
    }
}
