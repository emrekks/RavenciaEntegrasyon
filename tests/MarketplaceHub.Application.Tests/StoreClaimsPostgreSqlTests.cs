using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The installation's store directory (StoreClaims): one store, or one marketplace account, is used by one workspace.
[Collection("postgres-integration")]
public sealed class StoreClaimsPostgreSqlTests(PostgreSqlTenantIsolationShadowFixture fixture) : IClassFixture<PostgreSqlTenantIsolationShadowFixture>
{
    private const string UsedElsewhere = "CONNECTION_USED_ELSEWHERE";
    private readonly EphemeralDataProtectionProvider _dataProtection = new();
    private readonly WarningLog _log = new();

    // What names the account on each marketplace: the store id where the marketplace has one, else the key it is reached with.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", true)]
    [InlineData("HEPSIBURADA", true)]
    [InlineData("SHOPIFY", true)]
    [InlineData("PTTAVM", true)]
    [InlineData("N11", false)]
    [InlineData("PAZARAMA", false)]
    [InlineData("TRENDYOL_EFATURAM", false)]
    public async Task AStoreOfAnotherWorkspaceIsRefused_AndOnlyWrittenDownWhileCounting(string platform, bool knownByStore)
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var (store, key) = (Unique("Magaza"), Unique("Anahtar"));
            var owner = await ConnectAsync(first, platform, store, key);
            var later = await ConnectAsync(second, platform, knownByStore ? $" {store.ToUpperInvariant()} " : Unique("baska"), knownByStore ? Unique("baska") : key.ToUpperInvariant());

            Assert.Null(await TestedAsync(owner, enforce: true));
            Assert.Null(await TestedAsync(later, enforce: false));
            Assert.Single(_log.Warnings, x => x.Contains(later.Id.ToString(), StringComparison.Ordinal));
            Assert.DoesNotContain(_log.Warnings, x => x.Contains(first.ToString(), StringComparison.Ordinal) || x.Contains(owner.Id.ToString(), StringComparison.Ordinal));

            var refused = await TestedAsync(later, enforce: true);
            Assert.Equal((UsedElsewhere, AdapterErrorClass.BusinessConflict), (refused!.Code, refused.Class));
            Assert.DoesNotContain(store, refused.SafeMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Equal([owner.Id], await HoldersAsync(first, second));
            Assert.Null(await TestedAsync(owner, enforce: true));
        });
    }

    [PostgreSqlFact]
    public async Task AWorkspaceMayConnectItsOwnStoreTwice_AndATestStoreIsNobodys()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var store = Unique("magaza");
            var owner = await ConnectAsync(first, "PAZARAMA", Unique("bir"), store);
            var again = await ConnectAsync(first, "PAZARAMA", Unique("iki"), store);
            Assert.Null(await TestedAsync(owner, enforce: true));
            Assert.Null(await TestedAsync(again, enforce: true));
            Assert.Equal(new[] { owner.Id, again.Id }.Order(), (await HoldersAsync(first)).Order());

            foreach (var tenant in new[] { first, second })
                Assert.Null(await TestedAsync(await ConnectAsync(tenant, "TRENDYOL", "2738", null, environment: "STAGE"), enforce: true));
            Assert.Equal(new[] { owner.Id, again.Id }.Order(), (await HoldersAsync(first, second)).Order());
        });
    }

    [PostgreSqlFact]
    public async Task ARenewedKeyMovesTheConnectionsOwnEntry_AndADeletedConnectionFreesItsStore()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var (old, renewed) = (Unique("eski"), Unique("yeni"));
            var owner = await ConnectAsync(first, "PAZARAMA", Unique("bir"), old);
            Assert.Null(await TestedAsync(owner, enforce: true));
            await SaveKeyAsync(owner, renewed);
            Assert.Null(await TestedAsync(owner, enforce: true));

            var onNew = await ConnectAsync(second, "PAZARAMA", Unique("iki"), renewed);
            Assert.Equal(UsedElsewhere, (await TestedAsync(onNew, enforce: true))?.Code);
            var onOld = await ConnectAsync(second, "PAZARAMA", Unique("uc"), old);
            Assert.Null(await TestedAsync(onOld, enforce: true));

            await using (var db = fixture.CreateContext())
            {
                await db.PlatformConnections.Where(x => x.Id == owner.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "DELETED"));
                Assert.True(await ConnectionLeftovers.PurgeAsync(db, owner.TenantId, owner.Id, CancellationToken.None));
            }
            Assert.Null(await TestedAsync(onNew, enforce: true));
        });
    }

    // An n11 store without a product has no number yet: two workspaces with two keys of one store meet at its first product, and the
    // one connected later is stopped by the hourly pass, whichever of the two is tested then.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnN11StoreKnownByItsKeyFirst_StaysWithTheWorkspaceThatCameFirst(bool enforce)
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var number = Unique("satici");
            var owner = await ConnectAsync(first, "N11", Unique("bir"), Unique("anahtar"));
            Assert.Null(await TestedAsync(owner, enforce, sellerNumber: null));
            await Task.Delay(5);
            var later = await ConnectAsync(second, "N11", Unique("iki"), Unique("anahtar"));
            Assert.Null(await TestedAsync(later, enforce, number));

            Assert.Null(await TestedAsync(owner, enforce, number));
            await SettleAsync(enforce);
            await using (var db = fixture.CreateContext())
            {
                var stopped = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == later.Id);
                Assert.Equal(enforce ? ("DISABLED", UsedElsewhere, false) : ("ACTIVE", null, true),
                    (stopped.Status, stopped.LastErrorCode, ConnectionActivationPolicy.HasTestSinceDisabled(stopped.LastSuccessAt, stopped.DisabledAt)));
                Assert.Equal("ACTIVE", (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == owner.Id)).Status);
            }
            Assert.Equal(enforce ? UsedElsewhere : null, (await TestedAsync(later, enforce, number))?.Code);
            if (enforce) Assert.Equal([owner.Id, owner.Id], await HoldersAsync(first, second));
        });
    }

    [PostgreSqlFact]
    public async Task TwoWorkspacesTestingOneStoreAtOnce_LeaveItWithOne()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var store = Unique("magaza");
            var connections = new[] { await ConnectAsync(first, "TRENDYOL", store, null), await ConnectAsync(second, "TRENDYOL", store, null) };
            var answers = await Task.WhenAll(connections.Select(x => Task.Run(() => TestedAsync(x, enforce: true))));
            Assert.Contains(answers, x => x is null);
            Assert.All(answers, x => Assert.True(x is null || x.Code == UsedElsewhere));
            await SettleAsync(enforce: true);
            Assert.Single(await HoldersAsync(first, second));
        });
    }

    // The stores connected before the directory was there: entered from what is saved, without asking a marketplace.
    [PostgreSqlFact]
    public async Task TheHourlyPassEntersTestedStoresOnly()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var store = Unique("magaza");
            var tested = await ConnectAsync(first, "TRENDYOL", store, null);
            var byKey = await ConnectAsync(first, "N11", Unique("n11"), Unique("anahtar"));
            _ = await ConnectAsync(first, "HEPSIBURADA", Unique("hb"), null, tested: false);
            var clash = await ConnectAsync(second, "TRENDYOL", store, null);
            for (var pass = 0; pass < 2; pass++)
                await SettleAsync(enforce: true);
            Assert.Equal(new[] { tested.Id, byKey.Id }.Order(), (await HoldersAsync(first, second)).Order());
            Assert.Contains(_log.Warnings, x => x.Contains(clash.Id.ToString(), StringComparison.Ordinal));
            await using var after = fixture.CreateContext();
            var stopped = await after.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == clash.Id);
            Assert.Equal(("DISABLED", UsedElsewhere, true), (stopped.Status, stopped.LastErrorCode, stopped.LastSuccessAt is null));
        });
    }

    [PostgreSqlTheory]
    [InlineData("ACTIVE", "DISABLED")]
    [InlineData("DRAFT", "DRAFT")]
    public async Task ARefusedMarketplaceTestLeavesTheConnectionClosed(string status, string expected)
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var store = Unique("magaza");
            Assert.Null(await TestedAsync(await ConnectAsync(first, "TRENDYOL", store, null), enforce: true));
            var later = await ConnectAsync(second, "TRENDYOL", store, null, status: status);
            await using (var db = fixture.CreateContext())
            {
                var result = await new MarketplaceJobProcessor(db, new AcceptingMarketplace(store), null!, null!, null!, null!, null!, null!, null!, null!, null!,
                        new ConfigurationBuilder().Build(), fixture.TimeProvider, storeClaims: Claims(db, enforce: true))
                    .ProcessAsync(second, later.Id, "TRENDYOL_CONNECTION_TEST", "{}", "store-claims", CancellationToken.None);
                Assert.Equal((JobCompletionKind.Blocked, UsedElsewhere), (result.Kind, result.ErrorCode));
            }
            await using var after = fixture.CreateContext();
            var stopped = await after.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == later.Id);
            Assert.Equal((expected, UsedElsewhere, nameof(AdapterErrorClass.BusinessConflict), true), (stopped.Status, stopped.LastErrorCode, stopped.LastErrorClass, stopped.LastSuccessAt is null));

            // Nothing asks again by itself: the error is not a passing one, and a passive connection is left alone.
            await using var transaction = await after.Database.BeginTransactionAsync();
            var producer = new ScheduledJobProducer(after, fixture.TimeProvider, new ConfigurationBuilder().Build());
            await producer.RetestTransientDraftsAsync(fixture.Now.AddDays(2), CancellationToken.None);
            await producer.RetestFailedOperationalConnectionsAsync(fixture.Now.AddDays(2), CancellationToken.None);
            Assert.Equal(0, await after.IntegrationJobs.CountAsync(x => x.TenantId == second));
            await transaction.RollbackAsync();
        });
    }

    [PostgreSqlFact]
    public async Task TheFirstToConnectAnN11StoreKeepsIt()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var number = Unique("satici");
            var owner = await ConnectAsync(first, "N11", Unique("bir"), Unique("anahtar"));
            Assert.Null(await TestedAsync(owner, true));
            await Task.Delay(20);
            var later = await ConnectAsync(second, "N11", Unique("iki"), Unique("anahtar"));
            Assert.Null(await TestedAsync(later, true));
            await Task.Delay(20);
            Assert.Null(await TestedAsync(owner, true, number));
            await Task.Delay(20);
            var answer = await TestedAsync(later, true, number);
            await using var db = fixture.CreateContext();
            Assert.Equal((UsedElsewhere, "ACTIVE"), (answer?.Code, (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == owner.Id)).Status));
        });
    }

    [PostgreSqlFact]
    public async Task AConnectionTestedWhileCountingIsNotActivatedOnceRefusing()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var store = "7" + Random.Shared.NextInt64(1_000_000_000, 9_000_000_000);
            Assert.Null(await TestedAsync(await ConnectAsync(first, "TRENDYOL", store, null), true));
            var later = await ConnectAsync(second, "TRENDYOL", store, "k", status: "VERIFIED");
            Assert.Null(await TestedAsync(later, false));
            await using (var seed = fixture.CreateContext())
            {
                seed.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = second, ConnectionId = later.Id, Code = MarketplaceCapabilities.ConnectionTest, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = "V1", Environment = "PRODUCTION", StoreScope = store, EvidenceNote = "x", Version = 1 });
                await seed.SaveChangesAsync();
            }
            await using var db = fixture.CreateContext();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [StoreClaims.SwitchKey] = "enforce" }).Build();
            var service = new MarketplaceConnectionService(db, null!, _dataProtection, fixture.TokenHasher, fixture.TimeProvider, configuration);
            var version = await db.PlatformConnections.Where(x => x.Id == later.Id).Select(x => x.Version).SingleAsync();
            var result = await service.SetActiveAsync(second, later.Id, version, true, CancellationToken.None);
            Assert.Equal((false, UsedElsewhere), (result.Succeeded, result.Error?.Code));
        });
    }

    [PostgreSqlFact]
    public async Task TheWorkspacesSecondConnectionKeepsTheStoreWhenItsFirstIsDeleted()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var key = Unique("k");
            var one = await ConnectAsync(first, "PAZARAMA", Unique("bir"), key);
            var two = await ConnectAsync(first, "PAZARAMA", Unique("iki"), key);
            Assert.Null(await TestedAsync(one, true));
            Assert.Null(await TestedAsync(two, true));
            await using (var db = fixture.CreateContext())
            {
                await db.PlatformConnections.Where(x => x.Id == one.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "DELETED"));
                await ConnectionLeftovers.PurgeAsync(db, first, one.Id, CancellationToken.None);
            }
            var other = await ConnectAsync(second, "PAZARAMA", Unique("uc"), key);
            var otherAnswer = await TestedAsync(other, true);
            var ownAnswer = await TestedAsync(two, true);
            Assert.Equal((UsedElsewhere, null), (otherAnswer?.Code, ownAnswer?.Code));
        });
    }

    [PostgreSqlFact]
    public async Task ADeletedConnectionHoldsNothing_BeforeItsRowsAreSwept()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var store = Unique("m");
            var one = await ConnectAsync(first, "TRENDYOL", store, null);
            Assert.Null(await TestedAsync(one, true));
            await using (var db = fixture.CreateContext())
                await db.PlatformConnections.Where(x => x.Id == one.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "DELETED"));
            Assert.Null((await TestedAsync(await ConnectAsync(second, "TRENDYOL", store, null), true))?.Code);
        });
    }

    [PostgreSqlFact]
    public async Task AReopeningWorkspaceDoesNotOpenAStoreUsedElsewhere()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var number = Unique("satici");
            var owner = await ConnectAsync(first, "N11", Unique("bir"), Unique("anahtar"));
            Assert.Null(await TestedAsync(owner, true));
            await Task.Delay(20);
            var later = await ConnectAsync(second, "N11", Unique("iki"), Unique("anahtar"));
            Assert.Null(await TestedAsync(later, true, number));
            var now = DateTimeOffset.UtcNow;
            await using (var db = fixture.CreateContext())
            {
                await db.Tenants.Where(x => x.Id == second).ExecuteUpdateAsync(s => s.SetProperty(x => x.SendHeldSince, now.AddMinutes(-1)));
                await db.PlatformConnections.Where(x => x.Id == later.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "DISABLED").SetProperty(x => x.StatusBeforeTenantClose, "ACTIVE").SetProperty(x => x.ReopenState, ReopenStates.Testing).SetProperty(x => x.LastSuccessAt, now));
                TenantReopeningService.QueueTest(db, await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == later.Id), now);
                await db.SaveChangesAsync();
                await db.IntegrationJobs.Where(x => x.TenantId == second).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, JobStatus.Succeeded));
            }
            Assert.Null(await TestedAsync(owner, true, number));
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal("DISABLED", (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == later.Id)).Status);
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [StoreClaims.SwitchKey] = "enforce" }).Build();
                await new TenantReopeningService(db, new FullStockReconcileService(db, fixture.TimeProvider, configuration), fixture.TimeProvider, configuration, Microsoft.Extensions.Logging.Abstractions.NullLogger<TenantReopeningService>.Instance).AdvanceAsync(second, CancellationToken.None);
            }
            await using var after = fixture.CreateContext();
            var judged = await after.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == later.Id);
            Assert.Equal(("DISABLED", ReopenStates.Failed), (judged.Status, judged.ReopenState));
        });
    }

    // Counting: inside a caller's transaction, a clash with another tenant's store throws nothing and leaves the transaction usable.
    [PostgreSqlFact]
    public async Task CountingInsideATransactionLeavesItUsable()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var store = Unique("m");
            Assert.Null(await TestedAsync(await ConnectAsync(first, "TRENDYOL", store, null), false));
            var later = await ConnectAsync(second, "TRENDYOL", store, null);
            await using var db = fixture.CreateContext();
            await using var tx = await db.Database.BeginTransactionAsync();
            var tracked = await db.PlatformConnections.SingleAsync(x => x.Id == later.Id);
            tracked.DisplayName = "degisti";
            Assert.Null(await Claims(db, false).AfterTestAsync(tracked, null, CancellationToken.None));
            Assert.Equal(EntityState.Modified, db.Entry(tracked).State);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        });
    }

    // The number says that it is still the same store.
    [PostgreSqlFact]
    public async Task ARenewedN11KeyKeepsItsPlaceInTime()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var (number, renewed) = (Unique("satici"), Unique("yeni"));
            var owner = await ConnectAsync(first, "N11", Unique("bir"), Unique("anahtar"));
            Assert.Null(await TestedAsync(owner, true, number));
            await Task.Delay(20);
            var later = await ConnectAsync(second, "N11", Unique("iki"), renewed);
            Assert.Null(await TestedAsync(later, false, number));
            await Task.Delay(20);
            await SaveKeyAsync(owner, renewed);
            Assert.Null((await TestedAsync(owner, true, number))?.Code);
            Assert.Equal(UsedElsewhere, (await TestedAsync(later, true, number))?.Code);
        });
    }

    // A connection that had another store before (its key was changed while no number was known) does not bring its old time along.
    [PostgreSqlFact]
    public async Task ANewKeyOfAnotherWorkspacesN11StoreDoesNotTakeIt()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var number = Unique("satici");
            var older = await ConnectAsync(second, "N11", Unique("iki"), Unique("anahtar"));
            Assert.Null(await TestedAsync(older, true));
            await Task.Delay(20);
            var owner = await ConnectAsync(first, "N11", Unique("bir"), Unique("anahtar"));
            Assert.Null(await TestedAsync(owner, true, number));
            await Task.Delay(20);
            await SaveKeyAsync(older, Unique("anahtar"));
            Assert.Equal(UsedElsewhere, (await TestedAsync(older, true, number))?.Code);
            await SettleAsync(enforce: true);
            await using var db = fixture.CreateContext();
            Assert.Equal("ACTIVE", (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == owner.Id)).Status);
        });
    }

    // The second connection was entered after the other workspace's; the first one, whose number came last, was there before both.
    [PostgreSqlFact]
    public async Task TheFirstWorkspacesSecondConnectionStaysOpen()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var number = Unique("satici");
            var one = await ConnectAsync(first, "N11", Unique("bir"), Unique("anahtar"));
            Assert.Null(await TestedAsync(one, false));
            await Task.Delay(20);
            var other = await ConnectAsync(second, "N11", Unique("iki"), Unique("anahtar"));
            Assert.Null(await TestedAsync(other, false, number));
            await Task.Delay(20);
            var two = await ConnectAsync(first, "N11", Unique("uc"), Unique("anahtar"));
            Assert.Null(await TestedAsync(two, false, number));
            Assert.Null(await TestedAsync(one, false, number));
            await SettleAsync(enforce: true);
            await using var db = fixture.CreateContext();
            var open = await db.PlatformConnections.AsNoTracking().Where(x => (x.TenantId == first || x.TenantId == second) && x.Status == "ACTIVE").Select(x => x.Id).ToListAsync();
            Assert.Equal(new[] { one.Id, two.Id }.Order(), open.Order());
        });
    }

    // Counting: a directory that does not answer in time (EF wraps a timeout) fails neither the test nor the caller's transaction.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADirectoryThatDoesNotAnswerFailsNoTestWhileCounting(bool insideTransaction)
    {
        await WithTenantsAsync(async (first, _) =>
        {
            var connection = await ConnectAsync(first, "TRENDYOL", Unique("m"), null);
            await using var blocker = fixture.CreateContext();
            await using var held = await blocker.Database.BeginTransactionAsync();
            await blocker.Database.ExecuteSqlRawAsync("LOCK TABLE integration.store_claims IN ACCESS EXCLUSIVE MODE");
            await using var db = fixture.CreateContext();
            db.Database.SetCommandTimeout(1);
            await using var tx = insideTransaction ? await db.Database.BeginTransactionAsync() : null;
            Assert.Null(await Claims(db, false).AfterTestAsync(connection, null, CancellationToken.None));
            Assert.Equal(1, await db.PlatformConnections.CountAsync(x => x.Id == connection.Id));
            if (tx is not null) await tx.CommitAsync();
            Assert.Contains(_log.Warnings, x => x.Contains(connection.Id.ToString(), StringComparison.Ordinal));
        });
    }

    // Known by its key alone (tested before the directory was there): tested once a day for its number, and then the store is one again.
    [PostgreSqlFact]
    public async Task AnN11StoreKnownByItsKeyAloneIsTestedForItsNumber()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var number = Unique("satici");
            var owner = await ConnectAsync(first, "N11", Unique("bir"), Unique("anahtar"));
            await SettleAsync(enforce: true);
            await SettleAsync(enforce: true);
            await using var db = fixture.CreateContext();
            var test = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == first);
            Assert.Equal((MarketplaceJobTypes.N11ConnectionTest, owner.Id), (test.JobType, test.ConnectionId));
            await Task.Delay(5);
            var later = await ConnectAsync(second, "N11", Unique("iki"), Unique("anahtar"));
            Assert.Null(await TestedAsync(later, enforce: true, number));
            Assert.Null(await TestedAsync(owner, enforce: true, number));
            await SettleAsync(enforce: true);
            var state = await db.PlatformConnections.AsNoTracking().Where(x => x.Id == owner.Id || x.Id == later.Id).ToDictionaryAsync(x => x.Id, x => (x.Status, x.LastErrorCode));
            Assert.Equal((("ACTIVE", null), ("DISABLED", UsedElsewhere)), (state[owner.Id], state[later.Id]));
            // The workspace is told, without the other's name; a store with its number is not tested again.
            var told = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == second);
            Assert.StartsWith(ReactivationCatchUpPolicy.KeyPrefix, told.ClientKey, StringComparison.Ordinal);
            Assert.Contains("başka bir çalışma alanına bağlı", told.Message, StringComparison.Ordinal);
            Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == first) || await db.IntegrationJobs.AnyAsync(x => x.TenantId == second));
        });
    }

    [PostgreSqlFact]
    public async Task ATrendyolNumberWithALeadingZeroIsTheSameStore()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var number = $"7{Random.Shared.NextInt64(1_000_000_000)}";
            Assert.Null(await TestedAsync(await ConnectAsync(first, "TRENDYOL", number, null), true));
            Assert.Equal(UsedElsewhere, (await TestedAsync(await ConnectAsync(second, "TRENDYOL", $"0{number}", null), true))?.Code);
        });
    }

    // Tried by another workspace while clashes were only counted: whatever became of that connection, it holds nothing once clashes are refused.
    [PostgreSqlTheory]
    [InlineData("DRAFT")]
    [InlineData("DISABLED")]
    [InlineData("ACTIVE")]
    public async Task TheOwnerAddsTheStoreAgain_AfterAnotherWorkspaceTriedItWhileCounting(string status)
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var store = Unique("m");
            var owner = await ConnectAsync(first, "TRENDYOL", store, null);
            Assert.Null(await TestedAsync(owner, false));
            await Task.Delay(5);
            await TestedAsync(await ConnectAsync(second, "TRENDYOL", store, null, status: status), false);
            for (var pass = 0; pass < 2; pass++) await SettleAsync(enforce: true);
            await using var db = fixture.CreateContext();
            Assert.Equal(status == "ACTIVE" ? 1 : 0, await db.PanelNotifications.CountAsync(x => x.TenantId == second));
            await db.PlatformConnections.Where(x => x.Id == owner.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "DELETED"));
            Assert.Null((await TestedAsync(await ConnectAsync(first, "TRENDYOL", store, null), true))?.Code);
        });
    }

    // Every clash of the pass is closed, each with its notices: the workspace's own and the installation's.
    [PostgreSqlFact]
    public async Task EveryClashIsClosed_AndTheInstallationsOwnWorkspaceIsTold()
    {
        await WithTenantsAsync(async (first, second) =>
        {
            await using var db = fixture.CreateContext();
            await HostMarker.SetAsync(db, first);
            try
            {
                for (var i = 0; i < 2; i++)
                {
                    var store = Unique("m");
                    Assert.Null(await TestedAsync(await ConnectAsync(first, "TRENDYOL", store, null), false));
                    await Task.Delay(5);
                    Assert.Null(await TestedAsync(await ConnectAsync(second, "TRENDYOL", store, null), false));
                }
                await SettleAsync(enforce: true);
                Assert.Equal(["DISABLED", "DISABLED"], await db.PlatformConnections.Where(x => x.TenantId == second).Select(x => x.Status).ToListAsync());
                Assert.Equal(["ACTIVE", "ACTIVE"], await db.PlatformConnections.Where(x => x.TenantId == first).Select(x => x.Status).ToListAsync());
                Assert.Equal(2, await db.PanelNotifications.CountAsync(x => x.TenantId == second && x.ClientKey.StartsWith(ReactivationCatchUpPolicy.KeyPrefix)));
                Assert.Equal(2, await db.PanelNotifications.CountAsync(x => x.TenantId == first && x.ClientKey.StartsWith(InstallationRoomPolicy.KeyPrefix)));
            }
            finally
            {
                await HostMarker.ForgetAsync(db, first);
            }
        });
    }

    // Its test passed, the owner's number came and the pass refused it before the reopening of its workspace judged that test: it stays closed.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReopenedWorkspacesStoreThatThePassRefusedIsNotOpened(bool pass)
    {
        await WithTenantsAsync(async (first, second) =>
        {
            var number = Unique("satici");
            var owner = await ConnectAsync(first, "N11", Unique("bir"), Unique("anahtar"));
            Assert.Null(await TestedAsync(owner, true));
            await Task.Delay(5);
            var later = await ConnectAsync(second, "N11", Unique("iki"), Unique("anahtar"));
            Assert.Null(await TestedAsync(later, true, number));
            var now = DateTimeOffset.UtcNow;
            await using var db = fixture.CreateContext();
            await db.Tenants.Where(x => x.Id == second).ExecuteUpdateAsync(s => s.SetProperty(x => x.SendHeldSince, now.AddMinutes(-1)));
            await db.PlatformConnections.Where(x => x.Id == later.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "DISABLED").SetProperty(x => x.StatusBeforeTenantClose, "ACTIVE")
                .SetProperty(x => x.ReopenState, ReopenStates.Testing).SetProperty(x => x.LastSuccessAt, now));
            TenantReopeningService.QueueTest(db, await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == later.Id), now);
            await db.SaveChangesAsync();
            await db.IntegrationJobs.Where(x => x.TenantId == second).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, JobStatus.Succeeded));
            Assert.Null(await TestedAsync(owner, true, number));
            if (pass) await SettleAsync(enforce: true);
            db.ChangeTracker.Clear();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [StoreClaims.SwitchKey] = "enforce" }).Build();
            await new TenantReopeningService(db, new FullStockReconcileService(db, fixture.TimeProvider, configuration), fixture.TimeProvider, configuration,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<TenantReopeningService>.Instance).AdvanceAsync(second, CancellationToken.None);
            db.ChangeTracker.Clear();
            var judged = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == later.Id);
            Assert.Equal(("DISABLED", ReopenStates.Failed), (judged.Status, judged.ReopenState));
        });
    }

    private static string Unique(string name) => $"{name}-{Guid.NewGuid():N}";

    private StoreClaims Claims(AppDbContext db, bool enforce) => new(db, fixture.TokenHasher, _dataProtection,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [StoreClaims.SwitchKey] = enforce ? "enforce" : null }).Build(), fixture.TimeProvider, _log);

    private async Task<AdapterError?> TestedAsync(PlatformConnection connection, bool enforce, string? sellerNumber = null)
    {
        await using var db = fixture.CreateContext();
        return await Claims(db, enforce).AfterTestAsync(connection, sellerNumber, CancellationToken.None);
    }

    private async Task SettleAsync(bool enforce)
    {
        await using var db = fixture.CreateContext();
        await Claims(db, enforce).SettleAsync(CancellationToken.None);
    }

    private async Task<Guid[]> HoldersAsync(params Guid[] tenants)
    {
        await using var db = fixture.CreateContext();
        return await db.StoreClaims.AsNoTracking().Where(x => tenants.Contains(x.TenantId)).OrderBy(x => x.ClaimedAt).Select(x => x.ConnectionId).ToArrayAsync();
    }

    private async Task<PlatformConnection> ConnectAsync(Guid tenantId, string platform, string store, string? key, string environment = "PRODUCTION", string status = "ACTIVE", bool tested = true)
    {
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = environment,
            DisplayName = platform,
            ExternalStoreId = store,
            Status = status,
            ApiVersion = "V1",
            SettingsJson = "{}",
            LastSuccessAt = tested ? fixture.Now.AddDays(-1) : null
        };
        await using (var db = fixture.CreateContext())
        {
            db.PlatformConnections.Add(connection);
            await db.SaveChangesAsync();
        }
        if (key is not null) await SaveKeyAsync(connection, key);
        return connection;
    }

    private async Task SaveKeyAsync(PlatformConnection connection, string key)
    {
        await using var db = fixture.CreateContext();
        await db.PlatformCredentials.Where(x => x.ConnectionId == connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.RevokedAt, DateTimeOffset.UtcNow));
        db.PlatformCredentials.Add(new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = connection.TenantId,
            ConnectionId = connection.Id,
            CredentialType = "TEST",
            ProtectedPayload = BoundSecret.ProtectForConnection(_dataProtection.CreateProtector(BoundSecret.CredentialPurpose), connection.TenantId, connection.Id,
                JsonSerializer.Serialize(connection.PlatformCode == PlatformCodes.TrendyolEFaturam ? new { Email = key } : (object)new { ApiKey = key, ApiSecret = "gizli" })),
            MaskedHint = "test",
            CreatedAt = DateTimeOffset.UtcNow,
            Version = 1
        });
        await db.SaveChangesAsync();
    }

    private async Task WithTenantsAsync(Func<Guid, Guid, Task> run)
    {
        var tenants = Enumerable.Range(0, 2).Select(_ => new Tenant
        {
            Id = Guid.CreateVersion7(),
            Code = Unique("store-claims"),
            DisplayName = "store-claims",
            Status = RecordStatus.Active,
            Timezone = "Europe/Istanbul",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        }).ToArray();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.AddRange(tenants);
            await seed.SaveChangesAsync();
        }
        try
        {
            await run(tenants[0].Id, tenants[1].Id);
        }
        finally
        {
            var ids = tenants.Select(x => x.Id).ToArray();
            await using var cleanup = fixture.CreateContext();
            await cleanup.StoreClaims.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.SyncCursors.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.PanelNotifications.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.PlatformCapabilities.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.PlatformCredentials.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.AuditLogs.Where(x => x.TenantId != null && ids.Contains(x.TenantId.Value)).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
        }
    }

    private sealed class WarningLog : ILogger<StoreClaims>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Enqueue(formatter(state, exception));
        }
    }

    private sealed class AcceptingMarketplace(string store) : IConnectionPort
    {
        public Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<ConnectionIdentity>.Success(new(PlatformCodes.Trendyol, "PRODUCTION", store, "V1", store)));

        public Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success([]));
    }
}
