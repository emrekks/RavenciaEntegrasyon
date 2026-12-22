using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What the push sender does with each answer of APNs: give the phone up, try again, or stop because the key is refused.
[Collection("postgres-integration")]
public sealed class PushSenderAnswersPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IDisposable
{
    private readonly PushSenderWorld world = new(fixture);

    public void Dispose() => world.Dispose();

    [PostgreSqlFact]
    public async Task ADeviceRemovedDuringTheSendIsNotRetried()
    {
        var (tenant, _, phone) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Answer = async (_, _) =>
        {
            await using var db = world.Db();
            await db.PushDevices.Where(x => x.Id == phone.Id).ExecuteDeleteAsync();
            return FakeApns.Reply(503, "ServiceUnavailable");
        };
        await world.PassAsync();
        Assert.Empty(await world.DeliveriesAsync(tenant));
        world.Clock.Now += TimeSpan.FromHours(1);
        await world.PassAsync();
        Assert.Single(world.Apns.Calls);
    }

    [PostgreSqlFact]
    public async Task ALate410KeepsADeviceRegisteredAfterIt()
    {
        var (tenant, owner, gone) = await world.OwnerWithPhoneAsync();
        var back = await world.DeviceAsync(tenant, owner);
        await using (var db = world.Db())
            await db.PushDevices.Where(x => x.Id == back.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSeenAt, world.Clock.Now.AddMinutes(-1)));
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Always(410, "Unregistered", world.Clock.Now.AddMinutes(-2));

        Assert.Equal(new PushPassResult(1, 2, 0, 2), await world.PassAsync());
        Assert.Equal((false, true), (await world.DeviceExistsAsync(gone.Id), await world.DeviceExistsAsync(back.Id)));
        Assert.Equal((PushDeliveryStates.Dropped, "Unregistered"), Assert.Single((await world.DeliveriesAsync(tenant)).Select(x => (x.State, x.LastErrorCode!))));
    }

    [PostgreSqlFact]
    public async Task ABadTokenRemovesTheDeviceUnlessItRegisteredMeanwhile()
    {
        var (tenant, owner, bad) = await world.OwnerWithPhoneAsync();
        var back = await world.DeviceAsync(tenant, owner);
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Answer = async (call, _) =>
        {
            await using var db = world.Db();
            if (call.DeviceToken == back.DeviceToken) await db.PushDevices.Where(x => x.Id == back.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSeenAt, world.Clock.Now));
            return FakeApns.Reply(400, "BadDeviceToken");
        };
        await world.PassAsync();
        Assert.Equal((false, true), (await world.DeviceExistsAsync(bad.Id), await world.DeviceExistsAsync(back.Id)));
        await using var check = world.Db();
        Assert.Equal("BadDeviceToken", (await check.PushDevices.SingleAsync(x => x.Id == back.Id)).LastErrorCode);
    }

    [PostgreSqlFact]
    public async Task AServerErrorStopsAfterThreeAttempts()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Always(503, "ServiceUnavailable");
        await AttemptsAsync(tenant, "ServiceUnavailable", 15, 30);
        Assert.Single(world.Apns.Calls.Select(x => x.Headers["apns-collapse-id"]).Distinct());
    }

    [PostgreSqlFact]
    public async Task ANetworkFailureIsTriedSooner()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Answer = (_, _) => throw new HttpRequestException("no route");
        await AttemptsAsync(tenant, ApnsClient.NetworkReason, 1, 5);
    }

    private async Task AttemptsAsync(Guid tenant, string reason, int firstWait, int secondWait)
    {
        await world.PassAsync();
        var calls = 1;
        foreach (var wait in new[] { firstWait, secondWait })
        {
            Assert.Equal((PushDeliveryStates.Pending, reason), Assert.Single((await world.DeliveriesAsync(tenant)).Select(x => (x.State, x.LastErrorCode!))));
            world.Clock.Now += TimeSpan.FromMinutes(wait) - TimeSpan.FromSeconds(1);
            await world.PassAsync();
            Assert.Equal(calls, world.Apns.Calls.Count);
            world.Clock.Now += TimeSpan.FromSeconds(1);
            await world.PassAsync();
            Assert.Equal(++calls, world.Apns.Calls.Count);
        }
        world.Clock.Now += TimeSpan.FromMinutes(60);
        await world.PassAsync();
        Assert.Equal(3, world.Apns.Calls.Count);
        Assert.Equal((PushDeliveryStates.Dropped, 3, reason), Assert.Single((await world.DeliveriesAsync(tenant)).Select(x => (x.State, x.AttemptCount, x.LastErrorCode!))));
    }

    [PostgreSqlFact]
    public async Task ARejectedPushIsDropped()
    {
        var (tenant, _, phone) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Always(400, "BadTopic");
        Assert.Equal(new PushPassResult(1, 1, 0, 1), await world.PassAsync());
        Assert.Equal((PushDeliveryStates.Dropped, "BadTopic"), Assert.Single((await world.DeliveriesAsync(tenant)).Select(x => (x.State, x.LastErrorCode!))));
        Assert.True(await world.DeviceExistsAsync(phone.Id));
    }

    [PostgreSqlFact]
    public async Task AProviderRefusalPausesAndKeepsDevices()
    {
        var (tenant, owner, first) = await world.OwnerWithPhoneAsync();
        var phones = new[] { first, await world.DeviceAsync(tenant, owner), await world.DeviceAsync(tenant, owner) };
        // The other tenant's phone is a development build: the pause of the production host is not its host's.
        var healthy = await world.TenantAsync();
        var healthyPhone = await world.DeviceAsync(healthy, await world.MemberAsync(healthy), environment: PushEnvironments.Sandbox);
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Answer = (call, _) => Task.FromResult(call.DeviceToken == healthyPhone.DeviceToken ? FakeApns.Reply(200) : FakeApns.Reply(403, "InvalidProviderToken"));

        // The first request shows it: the others are not even tried.
        Assert.Equal(new PushPassResult(1, 3, 0, 0), await world.PassAsync());
        Assert.Single(world.Apns.Calls);
        Assert.All(await world.DeliveriesAsync(tenant), push => Assert.Equal((PushDeliveryStates.Pending, 0), (push.State, push.AttemptCount)));

        // Paused: nothing is claimed or sent for this tenant, the one with a phone on the other host goes on.
        world.Clock.Now += TimeSpan.FromMinutes(14);
        await world.WriteAsync(world.OrderNotice(tenant, "Beklerken"));
        await world.WriteAsync(world.OrderNotice(healthy));
        Assert.Equal(new PushPassResult(1, 1, 1, 0), await world.PassAsync());

        world.Apns.Always(200);
        world.Clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(new PushPassResult(1, 3, 6, 0), await world.PassAsync());
        foreach (var phone in phones) Assert.True(await world.DeviceExistsAsync(phone.Id));

        var error = Assert.Single(world.Log.Lines, line => line.Level == LogLevel.Error);
        Assert.Contains("InvalidProviderToken", error.Message, StringComparison.Ordinal);
        foreach (var secret in world.Apns.Calls.SelectMany(call => new[] { call.DeviceToken, call.Bearer }))
            Assert.DoesNotContain(world.Log.Lines, line => line.Message.Contains(secret, StringComparison.Ordinal));
    }

    // A renewed token is what this answer complains of, so the pause must not end with a younger one than Apple allows.
    [PostgreSqlTheory]
    [InlineData(429, "TooManyProviderTokenUpdates")]
    [InlineData(403, "ExpiredProviderToken")]
    public async Task APauseKeepsTheProviderToken(int status, string reason)
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Always(status, reason);
        await world.PassAsync();
        world.Apns.Always(200);
        // After 15 and 20 minutes the same token, after that a new one.
        foreach (var minutes in new[] { 15, 5, 1 })
        {
            world.Clock.Now += TimeSpan.FromMinutes(minutes);
            await world.WriteAsync(world.OrderNotice(tenant));
            await world.PassAsync();
        }
        var bearers = world.Apns.Calls.Select(x => x.Bearer).ToList();
        Assert.Equal(5, bearers.Count);
        Assert.Single(bearers.Take(4).Distinct());
        Assert.NotEqual(bearers[0], bearers[4]);
    }

    [PostgreSqlFact]
    public async Task ARefusalOfOneHostLeavesTheOtherSending()
    {
        var (tenant, owner, production) = await world.OwnerWithPhoneAsync();
        var sandbox = await world.DeviceAsync(tenant, owner, environment: PushEnvironments.Sandbox);
        int Calls(PushDevice phone) => world.Apns.Calls.Count(x => x.DeviceToken == phone.DeviceToken);
        world.Apns.Answer = (call, _) => Task.FromResult(call.DeviceToken == sandbox.DeviceToken ? FakeApns.Reply(403, "BadEnvironmentKeyIdInToken") : FakeApns.Reply(200));

        await world.WriteAsync(world.OrderNotice(tenant));
        Assert.Equal(new PushPassResult(1, 2, 1, 0), await world.PassAsync());
        world.Clock.Now += TimeSpan.FromSeconds(15);
        await world.WriteAsync(world.OrderNotice(tenant));
        Assert.Equal(new PushPassResult(1, 2, 1, 0), await world.PassAsync());
        Assert.Equal((2, 1), (Calls(production), Calls(sandbox)));

        // The sandbox host is tried once more after its own pause; the production phone still gets every push once.
        world.Clock.Now += TimeSpan.FromMinutes(15);
        await world.WriteAsync(world.OrderNotice(tenant));
        Assert.Equal(new PushPassResult(1, 2, 1, 0), await world.PassAsync());
        Assert.Equal((3, 2), (Calls(production), Calls(sandbox)));
        Assert.True(await world.DeviceExistsAsync(sandbox.Id));
    }

    // The key is everyone's: what one tenant's push showed about it spares the others the same refusal.
    [PostgreSqlFact]
    public async Task ARefusedKeyPausesTheHostForEveryTenant()
    {
        foreach (var _ in new[] { 1, 2 })
        {
            var (tenant, _, _) = await world.OwnerWithPhoneAsync();
            await world.WriteAsync(world.OrderNotice(tenant));
        }
        world.Apns.Always(403, "InvalidProviderToken");
        Assert.Equal(new PushPassResult(1, 1, 0, 0), await world.PassAsync());
        Assert.Single(world.Apns.Calls);
        world.Apns.Always(200);
        world.Clock.Now += TimeSpan.FromMinutes(15);
        Assert.Equal(new PushPassResult(1, 1, 2, 0), await world.PassAsync());
    }

    [PostgreSqlFact]
    public async Task APausedKeyIsNotCalledMissing()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Always(403, "InvalidProviderToken");
        await world.PassAsync();
        world.Clock.Now += TimeSpan.FromMinutes(1);
        await world.PassAsync();
        Assert.Equal(LogLevel.Error, Assert.Single(world.Log.Lines).Level);
    }

    [PostgreSqlFact]
    public async Task AFailureOfOneTenantLeavesTheOthersSending()
    {
        var worlds = new[] { await world.OwnerWithPhoneAsync(), await world.OwnerWithPhoneAsync() }.OrderBy(x => x.Tenant.ToString("N"), StringComparer.Ordinal).ToList();
        foreach (var (tenant, _, _) in worlds) await world.WriteAsync(world.OrderNotice(tenant));
        var (failing, healthy) = (worlds[0].Device.DeviceToken, worlds[1].Device.DeviceToken);
        world.Apns.Answer = (call, _) => call.DeviceToken == failing ? throw new InvalidOperationException($"broken {call.DeviceToken}") : Task.FromResult(FakeApns.Reply(200));

        Assert.Equal(1, (await world.PassAsync()).Sent);
        Assert.Equal([failing, healthy], world.Apns.Calls.Select(x => x.DeviceToken));
        var line = Assert.Single(world.Log.Lines);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains(worlds[0].Tenant.ToString(), line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(failing, line.Message, StringComparison.Ordinal);
    }

    // A loop of the leadership before may still be in its pass when the next one starts.
    [PostgreSqlFact]
    public async Task ASecondPassOfTheSameWorkerReturnsAtOnce()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant, "Bir"));
        var (asked, answer) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        world.Apns.Answer = async (_, _) =>
        {
            asked.TrySetResult();
            await answer.Task;
            return FakeApns.Reply(200);
        };
        var first = world.PassAsync();
        await asked.Task;
        await world.WriteAsync(world.OrderNotice(tenant, "İki"));
        var second = world.PassAsync();
        var returned = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(5))) == second;
        answer.SetResult();
        Assert.True(returned, "The second pass waited for APNs too.");
        Assert.Equal(new PushPassResult(0, 0, 0, 0), await second);
        Assert.Equal(1, (await first).Sent);
        Assert.Equal(new PushPassResult(1, 1, 1, 0), await world.PassAsync());
    }

    [PostgreSqlFact]
    public async Task APushThatWaitedTwoHoursIsNotSent()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Always(403, "InvalidProviderToken");
        await world.PassAsync();
        world.Apns.Always(200);
        world.Clock.Now += TimeSpan.FromMinutes(121);
        Assert.Equal(new PushPassResult(0, 0, 0, 1), await world.PassAsync());
        Assert.Single(world.Apns.Calls);
        Assert.Equal("EXPIRED", Assert.Single(await world.DeliveriesAsync(tenant)).LastErrorCode);
    }

    [PostgreSqlFact]
    public async Task ACrashedSendIsNotRepeated()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        // Something no answer of APNs is: the pass ends while the request is out, as when the worker dies.
        world.Apns.Answer = (_, _) => throw new InvalidOperationException("crash");
        await world.PassAsync();
        Assert.Equal(PushDeliveryStates.Sending, Assert.Single(await world.DeliveriesAsync(tenant)).State);

        world.Apns.Always(200);
        world.Clock.Now += TimeSpan.FromMinutes(30);
        Assert.Equal(new PushPassResult(0, 0, 0, 0), await world.PassAsync());
        Assert.Single(world.Apns.Calls);
    }

    [PostgreSqlFact]
    public async Task ManyPhonesAreSentAtMostTenAtOnceAfterAWarmUp()
    {
        var tenant = await world.TenantAsync();
        for (var index = 0; index < 25; index++) await world.DeviceAsync(tenant, await world.MemberAsync(tenant));
        await world.WriteAsync(world.OrderNotice(tenant));
        var (open, most, warm) = (0, 0, false);
        world.Apns.Answer = async (_, _) =>
        {
            var now = Interlocked.Increment(ref open);
            if (!warm) Assert.Equal(1, now);
            lock (world) most = Math.Max(most, now);
            await Task.Delay(30);
            Interlocked.Decrement(ref open);
            warm = true;
            return FakeApns.Reply(200);
        };
        Assert.Equal(new PushPassResult(1, 25, 25, 0), await world.PassAsync());
        Assert.InRange(most, 2, 10);
    }
}
