using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Admin Paneli's window of a workspace: its problems with who solves each, the cells of its stores, a store's counts of today, and the two things the
// administrator can do there: Kilidi Aç and Firmaya Bildir. Numbers and codes alone; what another workspace has is never counted.
[Collection("postgres-integration")]
public sealed partial class PlatformTenantProblemsPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Tenants = "/api/v1/platform/tenants";
    private const string Secret = "SECRET-BUYER 5551112233";
    private static readonly string[] CellNames = ["orders", "returns", "questions", "products", "stock", "price", "invoices"];

    [PostgreSqlFact]
    public async Task EachProblemIsOneLine_WithItsSolverItsCountAndNoText_TheListAgrees_AndTheShopsOwnWorkIsInItsPanelAlone()
    {
        var firm = await SeedFirmAsync();
        var other = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        Guid[] sizes = [];
        await InFirm(firm, db =>
        {
            Reads(db, firm, now.AddMinutes(-5));
            sizes = [.. Enumerable.Range(0, 6).Select(index => Variant(db, firm.Tenant, $"S{index}"))];
            // Two prices refused; a third was taken later, and a fourth line changed nothing.
            Sent(db, firm, sizes[0], now.AddHours(-3), PriceStockSendResults.Rejected, price: (100, 90));
            Sent(db, firm, sizes[1], now.AddHours(-2), PriceStockSendResults.Rejected, price: (100, 90));
            Sent(db, firm, sizes[2], now.AddHours(-3), PriceStockSendResults.Rejected, price: (100, 90));
            Sent(db, firm, sizes[2], now.AddHours(-1), PriceStockSendResults.Applied, price: (100, 90));
            Sent(db, firm, sizes[3], now.AddHours(-3), PriceStockSendResults.Rejected, price: (90, 90));
            // Three sizes differed when the store was read; one was sent since, one more is another field's difference.
            var run = Comparison(db, firm, now.AddHours(-4));
            foreach (var size in sizes[3..6]) Difference(db, firm.Tenant, run, size, ",STOCK,");
            Difference(db, firm.Tenant, run, sizes[0], ",SALE_PRICE,");
            Sent(db, firm, sizes[5], now.AddHours(-1), PriceStockSendResults.Applied, stock: (3, 4));
            // A question read that gave up, one that a later read made good, and a product send.
            Failed(db, firm, MarketplaceJobTypes.ReferenceSync, "REMOTE_TIMEOUT", now.AddHours(-6));
            Failed(db, firm, MarketplaceJobTypes.QuestionSync, "REMOTE_TIMEOUT", now.AddHours(-6));
            db.MarketplaceQuestionSyncStates.Add(new MarketplaceQuestionSyncState { TenantId = firm.Tenant, ConnectionId = firm.Store, LastSuccessAt = now.AddMinutes(-9) });
            Failed(db, firm, MarketplaceJobTypes.ProductUpdate, $"{Secret} ürününüz reddedildi", now.AddHours(-1));
            // Work that waits for the shop's decision: a product the marketplace refused, a send of refused prices, and a size sold more than there is.
            Job(db, firm, MarketplaceJobTypes.ProductUpdate, JobStatus.ManualReview, "TEST_REFUSED", Secret, now.AddHours(-1));
            Job(db, firm, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, "PRICE_INVENTORY_REJECTED", Secret, now.AddHours(-1));
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, ConnectionId = firm.Store, Kind = OperationalIssueKinds.StockShortfall, Code = "TEST", DedupeKey = $"window-{firm.Store:N}", Summary = Secret, Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now });
            db.OrderQuarantine.Add(new OrderQuarantineEntry { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, ConnectionId = firm.Store, PlatformCode = "TRENDYOL", ExternalOrderId = Secret, ReasonCode = "TEST", Status = OrderQuarantinePolicy.NeedsReview, FirstSeenAt = now.AddHours(-2), LastSeenAt = now });
        });
        await InFirm(other, db =>
        {
            Reads(db, other, now.AddMinutes(-5));
            Sent(db, other, Variant(db, other.Tenant, "S0"), now.AddHours(-3), PriceStockSendResults.Rejected, stock: (5, 4));
        });
        var (client, _, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var body = await client.GetStringAsync($"{Tenants}/{firm.Tenant}");
            Assert.DoesNotContain("SECRET-BUYER", body, StringComparison.Ordinal);
            var detail = JsonDocument.Parse(body).RootElement;
            Assert.Equal([("READ_STOPPED", "ADMIN", 1, "REFERENCE"), ("ORDERS_UNREADABLE", "ADMIN", 1, null), ("PRODUCT_SEND_FAILED", "ADMIN", 1, null)],
                Problems(detail).Select(line => (Text(line, "kind")!, Text(line, "solver")!, line.GetProperty("count").GetInt32(), Text(line, "area"))));
            Assert.Equal("NO_ANSWER", Text(Problems(detail)[0], "code"));
            Assert.Equal("OTHER", Text(Problems(detail)[2], "code"));
            Assert.Equal(["UNREADABLE", "OK", "OK", "FAILED", "OK", "OK", "OK"], Cells(detail).Select(cell => Text(cell, "state")));
            // Never read is not known, and no time.
            Assert.Equal([true, false, true, false, true, true, false], Cells(detail).Select(cell => cell.GetProperty("at").ValueKind != JsonValueKind.Null));

            Assert.Empty(Problems(await DetailAsync(client, other)));
            // The list counts the same.
            var rows = (await client.GetFromJsonAsync<JsonElement>(Tenants)).GetProperty("items").EnumerateArray().ToDictionary(row => row.GetProperty("id").GetGuid(), row => row.GetProperty("problems").GetInt32());
            Assert.Equal((3, 0), (rows[firm.Tenant], rows[other.Tenant]));
        }
        Assert.Equal([(ShopWorkKinds.PriceRejected, 2), (ShopWorkKinds.StockDifference, 2)], await ShopAsync(firm));
        Assert.Equal([(ShopWorkKinds.StockRejected, 1)], await ShopAsync(other));
    }

    // His own workspace is not told by himself: each line leads to the page of his own panel that shows the same thing.
    [PostgreSqlFact]
    public async Task InTheAdministratorsOwnWorkspaceALineLeadsToItsPage_AndAnotherFirmsLineDoesNot()
    {
        var other = await SeedFirmAsync();
        var store = Store(fixture.TenantId, "N11", ConnectionStatus.Active);
        var own = new Firm(fixture.TenantId, store.Id, Guid.Empty);
        await using (var scope = fixture.Host!.Services.CreateAsyncScope()) await HostMarker.SetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), fixture.TenantId);
        await InFirm(own, db => db.PlatformConnections.Add(store));
        foreach (var firm in new[] { own, other })
            await InFirm(firm, db =>
            {
                Reads(db, firm, DateTimeOffset.UtcNow.AddMinutes(-5));
                Failed(db, firm, MarketplaceJobTypes.PriceInventorySync, "TRENDYOL_TIMEOUT", DateTimeOffset.UtcNow.AddHours(-3));
            });
        var mine = Assert.Single((await JudgeAsync(own)).Problems, line => line.ConnectionId == store.Id);
        Assert.Equal((PlatformProblemKinds.SendsFailed, "/jobs?sekme=sorunlar", null), (mine.Kind, mine.Href, mine.Notice));
        var theirs = Assert.Single((await JudgeAsync(other)).Problems);
        Assert.Null(theirs.Href);
        Assert.NotNull(theirs.Notice);
    }

    // The key is refused: the reads and sends that stopped of it are not told a second time, and the cells give way to the store's state.
    [PostgreSqlFact]
    public async Task ARefusedKeyIsTheOneLineOfItsStore_UntilAReadPassesAgain()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        await InFirm(firm, db =>
        {
            Reads(db, firm, now.AddHours(-7));
            Failed(db, firm, MarketplaceJobTypes.OrderSync, "TRENDYOL_CREDENTIALS_REJECTED", now.AddHours(-6));
            Failed(db, firm, MarketplaceJobTypes.ReturnSync, "TRENDYOL_CREDENTIALS_REJECTED", now.AddHours(-6));
            // As a send ends: a refused key is not tried again (JobExecutionResult.FromError).
            Job(db, firm, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, "TRENDYOL_CREDENTIALS_REJECTED", Secret, now.AddHours(-5));
        });
        var refused = await JudgeAsync(firm);
        var line = Assert.Single(refused.Problems);
        Assert.Equal((PlatformProblemKinds.KeyRejected, PlatformProblemSolvers.Admin), (line.Kind, line.Solver));
        Assert.NotNull(line.Notice);
        Assert.Equal((PlatformStoreStates.KeyRejected, null), (Assert.Single(refused.Stores).State, refused.Stores[0].Cells));

        await InFirm(firm, db => Succeeded(db, firm, MarketplaceJobTypes.OrderSync, now.AddMinutes(-2)));
        await InFirm(firm, db => Succeeded(db, firm, MarketplaceJobTypes.ReturnSync, now.AddMinutes(-2)));
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().SyncCursors.Where(row => row.TenantId == firm.Tenant).ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSuccessAt, now.AddMinutes(-2)));
        var passed = await JudgeAsync(firm);
        // The send that stopped of the key still waits: nothing sends it again by itself.
        Assert.Equal((PlatformProblemKinds.SendsFailed, 1), (Assert.Single(passed.Problems).Kind, passed.Problems[0].Count));
        Assert.Equal((PlatformStoreStates.Working, PlatformCellStates.Failed), (passed.Stores[0].State, passed.Stores[0].Cells!.Stock.State));
    }

    // Blocked or awaiting review: the panel's own fault, and a permission its key lacks, are the administrator's; what was refused for its content is not.
    [PostgreSqlTheory]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, JobStatus.ManualReview, "DATABASE_DUPLICATE_KEY", PlatformProblemKinds.SendsFailed, null)]
    [InlineData(MarketplaceJobTypes.ProductUpdate, JobStatus.ManualReview, "PRODUCT_UPDATE_BATCH_CONTRACT_INVALID", PlatformProblemKinds.ProductSendFailed, null)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, "SHOPIFY_ACCESS_DENIED", PlatformProblemKinds.SendsFailed, "ACCESS_DENIED")]
    [InlineData(MarketplaceJobTypes.ProductUpdate, JobStatus.Blocked, "PRODUCT_PAYLOAD_INVALID", null, null)]
    [InlineData(MarketplaceJobTypes.ShipmentAction, JobStatus.Blocked, "F3_JOB_REJECTED", null, null)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, JobStatus.Dead, "EFATURAM_TIMEOUT", null, null)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, JobStatus.ManualReview, "UNEXPECTED_JOB_STATE", PlatformProblemKinds.WorkFailed, null)]
    public async Task AStoppedWorkIsTheAdministratorsOnlyWhereThePanelOrTheKeyStoppedIt(string type, JobStatus status, string code, string? kind, string? told)
    {
        var firm = await SeedFirmAsync();
        await InFirm(firm, db =>
        {
            Reads(db, firm, DateTimeOffset.UtcNow);
            Job(db, firm, type, status, code, Secret, DateTimeOffset.UtcNow.AddMinutes(-3));
        });
        var problems = (await JudgeAsync(firm)).Problems;
        Assert.Equal(kind is null ? [] : [kind], problems.Select(problem => problem.Kind));
        if (told is not null) Assert.Equal(told, problems[0].Code);
    }

    [PostgreSqlFact]
    public async Task AStoreNeverTestedOneSwitchedOffAndAnAccountHeldElsewhereAreToldApart()
    {
        var firm = await SeedFirmAsync();
        await InFirm(firm, db =>
        {
            Reads(db, firm, DateTimeOffset.UtcNow);
            db.PlatformConnections.AddRange(Store(firm.Tenant, "HEPSIBURADA", ConnectionStatus.Draft), Store(firm.Tenant, "N11", ConnectionStatus.Disabled),
                Store(firm.Tenant, "PAZARAMA", ConnectionStatus.Draft, "CONNECTION_USED_ELSEWHERE"), Store(firm.Tenant, "PTTAVM", ConnectionStatus.Draft, "PTTAVM_TIMEOUT"));
        });
        var judged = await JudgeAsync(firm);
        Assert.Equal([("STORE_UNTESTED", "ADMIN"), ("STORE_ELSEWHERE", "ADMIN"), ("RETRYING", "ITSELF")], judged.Problems.Select(line => (line.Kind, line.Solver)));
        // What passes by itself is no problem to count.
        Assert.Equal(2, judged.Tenant.Problems);
        Assert.Equal([("HEPSIBURADA", "UNTESTED"), ("N11", "OFF"), ("PAZARAMA", "ELSEWHERE"), ("PTTAVM", "TESTING"), ("TRENDYOL", "WORKING")], judged.Stores.Select(store => (store.PlatformCode, store.State)));

        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.Where(tenant => tenant.Id == firm.Tenant).ExecuteUpdateAsync(set => set.SetProperty(tenant => tenant.Status, RecordStatus.Disabled));
        Assert.Empty((await JudgeAsync(firm)).Problems);
    }

    // An order read past its limit, one the wall between workspaces stopped, and a workspace nobody owns.
    [PostgreSqlFact]
    public async Task ASilentOrderReadAndThePanelsOwnFaultAreTold_AndAWorkspaceWithoutAnOwner()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        await InFirm(firm, db =>
        {
            Reads(db, firm, now.AddHours(-3));
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, ConnectionId = firm.Store, ResourceType = "ORDERS", Enabled = true, IntervalSeconds = 120, EnabledAt = now.AddDays(-2) });
            Failed(db, firm, MarketplaceJobTypes.ShipmentAction, "UNHANDLED_EXECUTION_FAILURE", now.AddHours(-1), $"stopped (TenantWriteRefusedException: TENANT_WRITE_REFUSED: {Secret})");
        });
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().TenantMemberships.Where(member => member.TenantId == firm.Tenant).ExecuteDeleteAsync();
        var judged = await JudgeAsync(firm);
        Assert.Equal(["ORDERS_STALLED", "OWNER_MISSING", "PANEL_FAULT"], judged.Problems.Select(line => line.Kind));
        Assert.Equal((PlatformCellStates.Stopped, "SOFTWARE"), (judged.Stores[0].Cells!.Orders.State, judged.Problems[2].Solver));
        Assert.True(judged.Problems[0].Since <= now.AddHours(-3).AddSeconds(1));
    }

    [PostgreSqlFact]
    public async Task TheOwnersSignInBlockIsLifted_WithThePasswordAskedAgain_AndHisWorkspaceIsTold()
    {
        var firm = await SeedFirmAsync();
        await InFirm(firm, db => Reads(db, firm, DateTimeOffset.UtcNow));
        var throttle = fixture.Host!.Services.GetRequiredService<SignInThrottle>();
        Assert.Same(throttle, fixture.Host!.Services.GetRequiredService<ISignInBlocks>());
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var path = $"{firm.Tenant}/owners/{firm.Owner}/unlock";
            object Body(int code) => new { reason = "Telefonla aradı", password = ApiEndToEndFixture.Password, recoveryCode = codes[code] };
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_OWNER_NOT_LOCKED"), await PostAsync(client, csrf, path, Body(0)));
            for (var failure = 0; failure < SignInThrottle.FailuresPerBlock; failure++) throttle.RegisterFailure(firm.Owner, "203.0.113.7");
            await using (var scope = fixture.Host!.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(user => user.Id == firm.Owner)
                    .ExecuteUpdateAsync(set => set.SetProperty(user => user.LockoutEnd, DateTimeOffset.UtcNow.AddMinutes(5)).SetProperty(user => user.AccessFailedCount, 3));

            var locked = Assert.Single(Problems(await DetailAsync(client, firm)));
            Assert.Equal(("OWNER_LOCKED", "ADMIN", firm.Owner), (Text(locked, "kind"), Text(locked, "solver"), locked.GetProperty("ownerUserId").GetGuid()));
            Assert.InRange(locked.GetProperty("until").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(13), DateTimeOffset.UtcNow.AddMinutes(16));
            Assert.Equal(JsonValueKind.Null, locked.GetProperty("notice").ValueKind);

            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, csrf, path, new { reason = "x", password = ApiEndToEndFixture.Password })).Status);
            Assert.Equal((HttpStatusCode.BadRequest, "INVALID_REQUEST"), await PostAsync(client, csrf, path, new { reason = " ", password = ApiEndToEndFixture.Password, recoveryCode = codes[1] }));
            Assert.True(throttle.IsBlocked(firm.Owner, "203.0.113.7"));
            // Another workspace is no way to him.
            var other = await SeedFirmAsync();
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, csrf, $"{other.Tenant}/owners/{firm.Owner}/unlock", Body(1))).Status);

            var hash = await PasswordHashAsync(firm.Owner);
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, path, Body(2))).Status);
            Assert.False(throttle.IsBlocked(firm.Owner, "203.0.113.7"));
            var detail = await DetailAsync(client, firm);
            Assert.Empty(Problems(detail));
            Assert.Equal((TenantLifecycleService.OwnerUnlockedAction, "Telefonla aradı"), (Text(detail.GetProperty("history")[0], "action"), Text(detail.GetProperty("history")[0], "reason")));
            Assert.Equal(hash, await PasswordHashAsync(firm.Owner));
            var told = Assert.Single(await BellAsync(firm.Tenant, firm.Owner));
            Assert.Equal(PlatformTenantOwnerService.UnlockNoticeTitle, told.Title);
            Assert.Contains("giriş engeli yazılımın yöneticisi tarafından kaldırıldı", told.Message, StringComparison.Ordinal);
        }
    }

    [PostgreSqlFact]
    public async Task AProblemIsToldInTheFirmsOwnBell_OnceInTwelveHours_AndOnlyWhileItStands()
    {
        var firm = await SeedFirmAsync();
        var other = await SeedFirmAsync();
        var (administrator, viewer) = (Guid.Empty, Guid.Empty);
        var now = DateTimeOffset.UtcNow;
        await InFirm(firm, db =>
        {
            Reads(db, firm, now);
            Sent(db, firm, Variant(db, firm.Tenant, "S0"), now.AddHours(-1), PriceStockSendResults.Rejected, price: (100, 90));
            Failed(db, firm, MarketplaceJobTypes.PriceInventorySync, "TRENDYOL_TIMEOUT", now.AddHours(-1));
            Failed(db, firm, MarketplaceJobTypes.ReferenceSync, "REMOTE_TIMEOUT", now.AddHours(-1));
            administrator = Member(db, firm.Tenant, MembershipRole.Administrator);
            viewer = Member(db, firm.Tenant, MembershipRole.Operations);
        });
        var (client, csrf, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var path = $"{firm.Tenant}/notices";
            var preview = Problems(await DetailAsync(client, firm)).Single(line => Text(line, "kind") == "SENDS_FAILED").GetProperty("notice");
            Assert.Equal(JsonValueKind.Null, preview.GetProperty("sentAt").ValueKind);
            var body = new { kind = "SENDS_FAILED", connectionId = firm.Store };
            // The shop's own work is not told from here.
            foreach (var kind in new[] { "ANYTHING", ShopWorkKinds.PriceRejected })
                Assert.Equal((HttpStatusCode.BadRequest, "INVALID_REQUEST"), await PostAsync(client, csrf, path, new { kind, connectionId = firm.Store }));
            // What the administrator solves himself, what does not stand, and another workspace's store.
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_PROBLEM_OVER"), await PostAsync(client, csrf, path, new { kind = "READ_STOPPED", connectionId = firm.Store }));
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_PROBLEM_OVER"), await PostAsync(client, csrf, path, new { kind = "PRODUCT_SEND_FAILED", connectionId = firm.Store }));
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_PROBLEM_OVER"), await PostAsync(client, csrf, $"{other.Tenant}/notices", body));
            Assert.Equal((HttpStatusCode.NotFound, "PLATFORM_TENANT_NOT_FOUND"), await PostAsync(client, csrf, $"{Guid.CreateVersion7()}/notices", body));
            Assert.Empty(await BellAsync(firm.Tenant, firm.Owner));

            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, path, body)).Status);
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_TOLD_ALREADY"), await PostAsync(client, csrf, path, body));
            foreach (var person in new[] { firm.Owner, administrator })
            {
                var told = Assert.Single(await BellAsync(firm.Tenant, person));
                Assert.Equal((Text(preview, "title"), Text(preview, "message"), "/jobs?sekme=sorunlar", PlatformTenantNotices.ActionLabel), (told.Title, told.Message, told.Href, told.ActionLabel));
                Assert.True(PanelNotificationPolicy.IsServerKey(told.ClientKey));
            }
            Assert.Empty(await BellAsync(firm.Tenant, viewer));
            var detail = await DetailAsync(client, firm);
            Assert.NotEqual(JsonValueKind.Null, Problems(detail).Single(line => Text(line, "kind") == "SENDS_FAILED").GetProperty("notice").GetProperty("sentAt").ValueKind);
            Assert.Equal((TenantLifecycleService.NotifiedAction, Text(preview, "title")), (Text(detail.GetProperty("history")[0], "action"), Text(detail.GetProperty("history")[0], "reason")));

            await using (var scope = fixture.Host!.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().PanelNotifications.Where(row => row.TenantId == firm.Tenant)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.CreatedAt, now - PlatformTenantNotices.Pause - TimeSpan.FromMinutes(1)));
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, path, body)).Status);
            Assert.Equal(2, (await BellAsync(firm.Tenant, firm.Owner)).Count);
        }
    }

    [PostgreSqlFact]
    public async Task AStoresCountsOfTodayAreItsOwn_AndNoneOfThemIsForAnOwner()
    {
        var firm = await SeedFirmAsync();
        var other = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        var today = ReturnQueryService.IstanbulDayStart(now);
        await InFirm(firm, db =>
        {
            foreach (var at in new[] { today, now, today.AddSeconds(-1) }) Question(db, firm, at);
            var (first, second) = (Variant(db, firm.Tenant, "S0"), Variant(db, firm.Tenant, "S1"));
            Sent(db, firm, first, today, PriceStockSendResults.Applied, stock: (5, 4));
            Sent(db, firm, first, today.AddTicks(10), PriceStockSendResults.Applied, stock: (4, 3));
            Sent(db, firm, second, today, PriceStockSendResults.Rejected, stock: (5, 4), price: (100, 90));
            Sent(db, firm, second, today.AddDays(-1), PriceStockSendResults.Rejected, stock: (5, 4));
            // Its stock was taken since; the refused price was not. Whose answer is awaited or never came was not sent yet.
            Sent(db, firm, second, today.AddTicks(20), PriceStockSendResults.Applied, stock: (5, 3));
            Sent(db, firm, Variant(db, firm.Tenant, "S2"), today, PriceStockSendResults.Submitted, stock: (5, 4), price: (100, 90));
            Sent(db, firm, Variant(db, firm.Tenant, "S3"), today, PriceStockSendResults.Unknown, stock: (5, 4));
            // Taken and refused later: what it took of the day is told.
            Sent(db, firm, Variant(db, firm.Tenant, "S5"), today, PriceStockSendResults.Applied, price: (100, 90));
            // Pazarama's answer to one request with both: the stock was written, the price refused.
            Sent(db, firm, Variant(db, firm.Tenant, "S6"), today, PriceStockSendResults.Rejected, stock: (5, 4), price: (100, 90), code: PazaramaBatchMapper.PriceRejected);
            // Refused by Trendyol for its price: its stock was neither written nor refused.
            Sent(db, firm, Variant(db, firm.Tenant, "S4"), today, PriceStockSendResults.Rejected, stock: (5, 4), price: (100, 90), code: TrendyolPriceRefusal.Code);
            Succeeded(db, firm, MarketplaceJobTypes.ProductUpdate, today);
        });
        await InFirm(other, db => Question(db, other, now));
        var (client, _, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var day = await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{firm.Tenant}/stores/{firm.Store}/today");
            Assert.Equal([0, 0, 2, 1, 3, 1, 0], new[] { "orders", "returns", "questions", "products", "stockSent", "priceSent", "invoices" }.Select(name => day.GetProperty(name).GetInt32()));
            using var foreign = await client.GetAsync($"{Tenants}/{firm.Tenant}/stores/{other.Store}/today");
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }
        var (owner, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (owner)
        using (signIn)
        {
            using (var read = await owner.GetAsync($"{Tenants}/{firm.Tenant}/stores/{firm.Store}/today")) Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
            Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await PostAsync(owner, csrf, $"{firm.Tenant}/notices", new { kind = "SENDS_FAILED", connectionId = firm.Store }));
            Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await PostAsync(owner, csrf, $"{firm.Tenant}/owners/{firm.Owner}/unlock", new { reason = "x", password = ApiEndToEndFixture.Password }));
        }
    }

    private sealed record Firm(Guid Tenant, Guid Store, Guid Owner);

    private static List<JsonElement> Problems(JsonElement detail) => [.. detail.GetProperty("problems").EnumerateArray()];
    private static IEnumerable<JsonElement> Cells(JsonElement detail) => CellNames.Select(name => detail.GetProperty("stores")[0].GetProperty("cells").GetProperty(name));
    private static string? Text(JsonElement row, string name) => row.GetProperty(name).GetString();
    private static Task<JsonElement> DetailAsync(HttpClient client, Firm firm) => client.GetFromJsonAsync<JsonElement>($"{Tenants}/{firm.Tenant}");

    private async Task<PlatformTenantDetail> JudgeAsync(Firm firm)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<PlatformTenantService>().DetailAsync(firm.Tenant, default))!;
    }

    private static readonly string[] ShopWorkNames = [ShopWorkKinds.PriceRejected, ShopWorkKinds.StockRejected, ShopWorkKinds.PriceStockRejected, ShopWorkKinds.StockDifference, ShopWorkKinds.InvoiceProblem];

    // What the workspace's own panel tells of the shop's work, beside its Sorunlar list. The Admin Paneli has none of it.
    private async Task<IEnumerable<(string Kind, int Count)>> ShopAsync(Firm firm)
    {
        Assert.DoesNotContain((await JudgeAsync(firm)).Problems, line => ShopWorkNames.Contains(line.Kind));
        return (await ElsewhereAsync(firm)).Select(line => (line.Kind, line.Count));
    }

    private async Task<IReadOnlyList<ProblemElsewhereView>> ElsewhereAsync(Firm firm)
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(firm.Tenant);
        return await scope.ServiceProvider.GetRequiredService<IOperationalProblemService>().ElsewhereAsync(firm.Tenant, CancellationToken.None);
    }

    private async Task<IReadOnlyList<PanelNotificationView>> BellAsync(Guid tenant, Guid person)
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(tenant);
        return await scope.ServiceProvider.GetRequiredService<IPanelNotificationService>().NewOrdersAsync(tenant, person, default);
    }

    private async Task<string?> PasswordHashAsync(Guid user)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(row => row.Id == user).Select(row => row.PasswordHash).SingleAsync();
    }

    private static async Task<(HttpStatusCode Status, string? Code)> PostAsync(HttpClient client, string csrf, string path, object body)
    {
        using var response = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"{Tenants}/{path}", csrf, body));
        return (response.StatusCode, response.IsSuccessStatusCode ? null : (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }

    private async Task InFirm(Firm firm, Action<AppDbContext> seed)
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(firm.Tenant);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private async Task<Firm> SeedFirmAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"window-{Guid.NewGuid():N}"[..20], DisplayName = "Uydurma Firma", CreatedAt = now, UpdatedAt = now };
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var store = Store(tenant.Id, "TRENDYOL", ConnectionStatus.Active);
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(store);
        var owner = Member(db, tenant.Id, MembershipRole.Owner);
        await db.SaveChangesAsync();
        return new(tenant.Id, store.Id, owner);
    }

    private static PlatformConnection Store(Guid tenant, string platform, string status, string? error = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = "Uydurma Mağaza",
        ExternalStoreId = $"window-{tenant:N}",
        Status = status,
        ApiVersion = "V1",
        LastErrorCode = error,
        LastTestedAt = error is null ? null : DateTimeOffset.UtcNow.AddHours(-1)
    };

    private static Guid Member(AppDbContext db, Guid tenant, MembershipRole role)
    {
        var (id, now) = (Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        var email = $"window-{id:N}@example.invalid";
        db.Users.Add(new ApplicationUser { Id = id, DisplayName = "Uydurma Kişi", Email = email, NormalizedEmail = email.ToUpperInvariant(), UserName = email, NormalizedUserName = email.ToUpperInvariant(), PasswordHash = "x", SecurityStamp = Guid.NewGuid().ToString("N"), EmailConfirmed = true });
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenant, UserId = id, Role = role, CreatedAt = now, UpdatedAt = now });
        return id;
    }

    private static void Reads(AppDbContext db, Firm firm, DateTimeOffset at) =>
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, ConnectionId = firm.Store, ResourceType = OrderReadStallPolicy.Resource, LastAttemptAt = at, LastSliceAt = at, LastSuccessAt = at });

    private static Guid Variant(AppDbContext db, Guid tenant, string sku)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant, Title = sku, Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            ProductId = product.Id,
            Sku = sku,
            SkuNormalized = CatalogKeyNormalizer.Key(sku),
            Barcode = $"BC-{sku}",
            BarcodeNormalized = CatalogKeyNormalizer.Key($"BC-{sku}"),
            OptionSignature = sku,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        return variant.Id;
    }

    private static void Sent(AppDbContext db, Firm firm, Guid variant, DateTimeOffset at, string result, (decimal From, decimal To)? stock = null, (decimal From, decimal To)? price = null, Guid? job = null, string code = Secret)
    {
        // Trendyol sends only to a confirmed link.
        if (result == PriceStockSendResults.Rejected && db.MarketplaceVariantLinks.Local.All(link => link.VariantId != variant)) db.MarketplaceVariantLinks.Add(Link(firm, variant));
        db.PriceStockSendLogs.Add(new PriceStockSendLog
        {
            Id = Guid.CreateVersion7(),
            TenantId = firm.Tenant,
            ConnectionId = firm.Store,
            PlatformCode = "TRENDYOL",
            JobId = job ?? Guid.CreateVersion7(),
            VariantId = variant,
            OfferId = Guid.CreateVersion7(),
            Barcode = "B",
            PreviousQuantity = stock?.From,
            NewQuantity = stock?.To,
            PreviousSalePrice = price?.From,
            NewSalePrice = price?.To,
            Currency = "TRY",
            Trigger = "TEST",
            Result = result,
            ErrorCode = result == PriceStockSendResults.Rejected ? code : null,
            ErrorMessage = result == PriceStockSendResults.Rejected ? Secret : null,
            CreatedAt = at
        });
    }

    private static MarketplaceVariantLink Link(Firm firm, Guid variant) =>
        new() { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, ConnectionId = firm.Store, VariantId = variant, ExternalId = $"{variant:N}", ExternalBarcode = "B" };

    private static Guid Comparison(AppDbContext db, Firm firm, DateTimeOffset at, int different = 9, DateTimeOffset? purged = null)
    {
        var id = Guid.CreateVersion7();
        db.MarketplaceComparisonRuns.Add(new MarketplaceComparisonRun { Id = id, TenantId = firm.Tenant, ConnectionId = firm.Store, BatchId = id, Scope = MarketplaceComparisonPolicy.ScopeAll, Fields = "SALE_PRICE,STOCK", Status = MarketplaceComparisonStatuses.Completed, Different = different, RowsPurgedAt = purged, StartedAt = at.AddMinutes(-5), CreatedAt = at.AddMinutes(-6), CompletedAt = at });
        return id;
    }

    private static void Difference(AppDbContext db, Guid tenant, Guid run, Guid variant, string fields) =>
        db.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = tenant, RunId = run, Outcome = MarketplaceComparisonOutcomes.Different, VariantId = variant, DifferingFields = fields, Title = Secret });

    private static Guid Failed(AppDbContext db, Firm firm, string type, string code, DateTimeOffset at, string summary = Secret) => Job(db, firm, type, JobStatus.Dead, code, summary, at);
    private static void Succeeded(AppDbContext db, Firm firm, string type, DateTimeOffset at) => Job(db, firm, type, JobStatus.Succeeded, null, null, at);

    private static Guid Job(AppDbContext db, Firm firm, string type, JobStatus status, string? code, string? summary, DateTimeOffset at)
    {
        var job = IntegrationJobFactory.New(new(firm.Tenant, firm.Store, type, "{}", $"window-{Guid.NewGuid():N}", "window-test", at) { CreatedAt = at.AddMinutes(-1) });
        (job.Status, job.LastErrorCode, job.LastErrorSummary, job.StartedAt, job.CompletedAt) = (status, code, summary, at.AddMinutes(-1), at);
        db.IntegrationJobs.Add(job);
        return job.Id;
    }

    private static void Question(AppDbContext db, Firm firm, DateTimeOffset at) =>
        db.MarketplaceQuestions.Add(new MarketplaceQuestion { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, ConnectionId = firm.Store, ExternalQuestionId = Guid.NewGuid().ToString("N"), Kind = "PRODUCT", Status = "WAITING_FOR_ANSWER", QuestionText = Secret, CreatedAt = at, LastRemoteModifiedAt = at, LastSyncedAt = at });
}
