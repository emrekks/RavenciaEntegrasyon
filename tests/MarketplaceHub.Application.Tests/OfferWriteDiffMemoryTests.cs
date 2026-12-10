using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class OfferWriteDiffMemoryTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private static OfferWriteShadowDiff Diff(Guid offer, string fingerprint, string kind = OfferWriteShadowDiffKinds.IdleOnLegacy, Guid? tenant = null) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenant ?? Tenant, ConnectionId = Guid.Empty, OfferId = offer, Kind = kind, Fingerprint = fingerprint, CreatedAt = DateTimeOffset.UtcNow };

    [Fact]
    public void A_remembered_row_is_left_out_and_any_other_row_is_not()
    {
        var offer = Guid.NewGuid();
        var memory = new OfferWriteDiffMemory();
        var seen = Diff(offer, "STOCK:LEGACY_EQUALS_DESIRED:v1:LEGACY");
        Assert.Single(memory.Unwritten([seen]));
        memory.Remember([seen]);
        Assert.Empty(memory.Unwritten([Diff(offer, "STOCK:LEGACY_EQUALS_DESIRED:v1:LEGACY")]));
        Assert.Equal(1L, memory.Skipped);
        // Another version, another lane, another kind, another offer and another tenant are other rows.
        Assert.Equal(5, memory.Unwritten([
            Diff(offer, "STOCK:LEGACY_EQUALS_DESIRED:v2:LEGACY"),
            Diff(offer, "PRICE:LEGACY_EQUALS_DESIRED:v1:LEGACY"),
            Diff(offer, "STOCK:LEGACY_EQUALS_DESIRED:v1:LEGACY", OfferWriteShadowDiffKinds.LegacySentShadowIdle),
            Diff(Guid.NewGuid(), "STOCK:LEGACY_EQUALS_DESIRED:v1:LEGACY"),
            Diff(offer, "STOCK:LEGACY_EQUALS_DESIRED:v1:LEGACY", tenant: Guid.NewGuid())]).Count);
    }

    [Fact]
    public void A_row_is_asked_of_the_database_again_once_its_lifetime_has_passed()
    {
        var clock = 1_000L;
        var memory = new OfferWriteDiffMemory(TimeSpan.FromHours(12), clock: () => clock);
        var row = Diff(Guid.NewGuid(), "STOCK:LEGACY_EQUALS_DESIRED:v1:LEGACY");
        memory.Remember([row]);
        clock += (long)TimeSpan.FromHours(11.9).TotalMilliseconds;
        Assert.Empty(memory.Unwritten([row]));
        clock += (long)TimeSpan.FromMinutes(7).TotalMilliseconds;
        Assert.Single(memory.Unwritten([row]));
        // The lifetime is far inside the 14 days the table keeps its rows.
        Assert.True(OfferWriteDiffMemory.DefaultLifetime < JobRetentionService.OfferWriteShadowDiffRetention / 8);
    }

    [Fact]
    public void The_memory_is_bounded_expired_rows_go_first_then_everything_is_tried_once_more()
    {
        var clock = 0L;
        var memory = new OfferWriteDiffMemory(TimeSpan.FromMinutes(10), capacity: 4, clock: () => clock);
        var old = Enumerable.Range(0, 3).Select(i => Diff(Guid.NewGuid(), $"a{i}")).ToList();
        memory.Remember(old);
        clock += (long)TimeSpan.FromMinutes(11).TotalMilliseconds;
        var fresh = Enumerable.Range(0, 3).Select(i => Diff(Guid.NewGuid(), $"b{i}")).ToList();
        memory.Remember(fresh);
        Assert.Equal(3, memory.Count);
        Assert.Equal(3, memory.Unwritten(old).Count);
        Assert.Empty(memory.Unwritten(fresh));
        // Nothing expired and no room: the memory starts over (the rows are asked of the database once more, never lost).
        memory.Remember(Enumerable.Range(0, 3).Select(i => Diff(Guid.NewGuid(), $"c{i}")).ToList());
        Assert.Equal(3, memory.Count);
        Assert.Equal(3, memory.Unwritten(fresh).Count);
    }
}
