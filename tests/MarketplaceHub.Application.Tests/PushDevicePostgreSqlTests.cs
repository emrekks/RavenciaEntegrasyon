using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The phones that receive push notifications (PushDeviceStore) on PostgreSQL: one row and one owner per phone, a cap per user and
// tenant, and the retention.
[Collection("postgres-integration")]
public sealed class PushDevicePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    internal static string NewToken() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    [PostgreSqlFact]
    public async Task RegisteringTwiceKeepsOneRowAndMovesLastSeen()
    {
        var (tenant, user) = await Seed();
        var token = NewToken();
        await Register(tenant, user, token, Now);
        var first = Assert.Single(await Devices(token));
        await Register(tenant, user, token, Now.AddDays(3));

        var again = Assert.Single(await Devices(token));
        Assert.Equal((first.Id, Now, Now.AddDays(3)), (again.Id, again.CreatedAt, again.LastSeenAt));
        Assert.Equal((tenant, user, PushEnvironments.Production), (again.TenantId, again.UserId, again.Environment));
    }

    [PostgreSqlFact]
    public async Task AnUppercaseTokenIsTheSameDevice()
    {
        var (tenant, user) = await Seed();
        var token = NewToken();
        await Register(tenant, user, token, Now);
        await Register(tenant, user, token.ToUpperInvariant(), Now.AddMinutes(1));
        Assert.Equal(Now.AddMinutes(1), Assert.Single(await Devices(token)).LastSeenAt);

        await InTransaction(db => PushDeviceStore.RemoveOwnAsync(db, tenant, user, token.ToUpperInvariant(), CancellationToken.None));
        Assert.Empty(await Devices(token));
    }

    [PostgreSqlFact]
    public async Task RegisteringUnderAnotherUserDropsTheWaitingDeliveries()
    {
        var (tenant, user) = await Seed();
        var (_, other) = await Seed();
        await AssertTheDevicePasses((tenant, user), (tenant, other));
    }

    [PostgreSqlFact]
    public async Task RegisteringInTheUsersOtherTenantDropsTheWaitingDeliveries()
    {
        var (tenant, user) = await Seed();
        var (otherTenant, _) = await Seed();
        await AssertTheDevicePasses((tenant, user), (otherTenant, user));
    }

    private async Task AssertTheDevicePasses((Guid Tenant, Guid User) from, (Guid Tenant, Guid User) to)
    {
        var token = NewToken();
        await Register(from.Tenant, from.User, token, Now);
        var before = Assert.Single(await Devices(token));
        await using (var db = fixture.CreateContext())
        {
            var notice = new PanelNotification { Id = Guid.CreateVersion7(), TenantId = from.Tenant, ClientKey = $"new-orders:{Guid.NewGuid():N}", Severity = "SUCCESS", Category = "ORDER", Title = "t", Message = "m", CreatedAt = Now, UpdatedAt = Now };
            db.PanelNotifications.Add(notice);
            db.PushDeliveries.Add(new PushDelivery { Id = Guid.CreateVersion7(), TenantId = from.Tenant, NotificationId = notice.Id, DeviceId = before.Id, Kind = "NEW_ORDERS", Body = "b", Href = "/orders", State = PushDeliveryStates.Pending, NextAttemptAt = Now, CreatedAt = Now });
            await db.SaveChangesAsync();
        }

        await Register(to.Tenant, to.User, token, Now.AddMinutes(1));

        var after = Assert.Single(await Devices(token));
        Assert.NotEqual(before.Id, after.Id);
        Assert.Equal((to.Tenant, to.User, Now.AddMinutes(1)), (after.TenantId, after.UserId, after.CreatedAt));
        await using var check = fixture.CreateContext();
        Assert.False(await check.PushDeliveries.AnyAsync(x => x.DeviceId == before.Id || x.DeviceId == after.Id));
    }

    [PostgreSqlFact]
    public async Task TwoRegistrationsAtOnceLeaveOneRow()
    {
        var (tenant, user) = await Seed();
        var (otherTenant, other) = await Seed();
        for (var round = 0; round < 10; round++)
        {
            var token = NewToken();
            await Task.WhenAll(Register(tenant, user, token, Now), Register(tenant, user, token, Now), Register(otherTenant, other, token, Now));
            Assert.Single(await Devices(token));
        }
    }

    [PostgreSqlFact]
    public async Task TheEleventhDeviceRemovesTheOldest()
    {
        var (tenant, user) = await Seed();
        var (otherTenant, _) = await Seed();
        var elsewhere = NewToken();
        await Register(otherTenant, user, elsewhere, Now.AddDays(-9));
        var tokens = Enumerable.Range(0, 11).Select(_ => NewToken()).ToArray();
        for (var index = 0; index < 10; index++) await Register(tenant, user, tokens[index], Now.AddMinutes(index));
        // Seen again, the first phone is no longer the oldest.
        await Register(tenant, user, tokens[0], Now.AddMinutes(30));
        await Register(tenant, user, tokens[10], Now.AddMinutes(31));

        await using var db = fixture.CreateContext();
        var left = await db.PushDevices.Where(x => x.TenantId == tenant && x.UserId == user).Select(x => x.DeviceToken).ToListAsync();
        Assert.Equal(tokens.Where((_, index) => index != 1).Order(StringComparer.Ordinal), left.Order(StringComparer.Ordinal));
        Assert.Single(await Devices(elsewhere));
    }

    [PostgreSqlFact]
    public async Task RemovingForAUserTakesOneTenantOrAll()
    {
        var (tenant, user) = await Seed();
        var (otherTenant, other) = await Seed();
        var (here, there, colleague) = (NewToken(), NewToken(), NewToken());
        await Register(tenant, user, here, Now);
        await Register(otherTenant, user, there, Now);
        await Register(tenant, other, colleague, Now);

        await InTransaction(db => PushDeviceStore.RemoveForUserAsync(db, user, tenant, CancellationToken.None));
        Assert.Empty(await Devices(here));
        Assert.Single(await Devices(there));
        await Register(tenant, user, here, Now);
        await InTransaction(db => PushDeviceStore.RemoveForUserAsync(db, user, null, CancellationToken.None));
        Assert.Empty(await Devices(here));
        Assert.Empty(await Devices(there));
        Assert.Single(await Devices(colleague));
    }

    [PostgreSqlFact]
    public async Task PurgeRemovesOnlyDevicesUnseenFor180Days()
    {
        var (tenant, user) = await Seed();
        var (gone, kept) = (NewToken(), NewToken());
        // Far before every other test's rows and the cut-off below, so the pass takes this test's phone only.
        var longAgo = Now.AddYears(-20);
        await Register(tenant, user, gone, longAgo);
        await Register(tenant, user, kept, longAgo.AddMinutes(2));
        await using var db = fixture.CreateContext();
        Assert.Equal(1, await PushDeviceStore.PurgeAsync(db, longAgo.AddDays(180).AddMinutes(1), CancellationToken.None));
        Assert.Empty(await Devices(gone));
        Assert.Single(await Devices(kept));
        await PushDeviceStore.RemoveForUserAsync(db, user, tenant, CancellationToken.None);
    }

    private async Task<(Guid Tenant, Guid User)> Seed()
    {
        await using var db = fixture.CreateContext();
        return await PushTestData.SeedAsync(db);
    }

    private Task Register(Guid tenant, Guid user, string token, DateTimeOffset now) =>
        InTransaction(db => PushDeviceStore.RegisterAsync(db, tenant, user, null, token, PushEnvironments.Production, now, CancellationToken.None));

    private async Task InTransaction(Func<AppDbContext, Task> work)
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await work(db);
        await transaction.CommitAsync();
    }

    private async Task<List<PushDevice>> Devices(string token)
    {
        await using var db = fixture.CreateContext();
        return await db.PushDevices.AsNoTracking().Where(x => x.DeviceToken == token).ToListAsync();
    }
}
