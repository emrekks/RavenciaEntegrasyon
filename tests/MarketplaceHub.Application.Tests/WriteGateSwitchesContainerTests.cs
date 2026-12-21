using System.Reflection;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The write gates' switches for the paths without a configuration of their own (the outbox) live in the container, as the offer write
// model's do: each container holds its own WriteGateSwitches, a path reads it through its context, and nothing process-wide is left for
// one host or test to change for the next.
public sealed class WriteGateSwitchesContainerTests
{
    private const string Database = "Host=localhost;Database=model-only";

    private static ServiceProvider Container(string? changeEnqueue)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [WriteGateDecision.SwitchKey(WriteGateFamily.ChangeEnqueue)] = changeEnqueue }).Build();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(Database));
        services.AddSingleton(new WriteGateSwitches(configuration));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void A_context_reads_its_own_containers_switches_and_a_context_without_one_gets_the_code_defaults()
    {
        using var off = Container("false");
        using var unset = Container(null);
        using var offScope = off.CreateScope();
        using var unsetScope = unset.CreateScope();

        var offSwitches = WriteGateSwitches.Of(offScope.ServiceProvider.GetRequiredService<AppDbContext>());
        Assert.Same(off.GetRequiredService<WriteGateSwitches>().Configuration, offSwitches);
        Assert.False(WriteGateDecision.Bound(offSwitches, WriteGateFamily.ChangeEnqueue));
        Assert.True(WriteGateDecision.Bound(offSwitches, WriteGateFamily.PriceChangeEnqueue));
        Assert.True(WriteGateDecision.Bound(WriteGateSwitches.Of(unsetScope.ServiceProvider.GetRequiredService<AppDbContext>()), WriteGateFamily.ChangeEnqueue));

        // A context made with `new` (the migrator, the lease writes) has no container: every family at its code default (bound).
        using var plain = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Database).Options);
        Assert.Null(WriteGateSwitches.Of(plain));
        Assert.All(Enum.GetValues<WriteGateFamily>(), family => Assert.True(WriteGateDecision.Bound(WriteGateSwitches.Of(plain), family)));
        Assert.False(WriteGateDecision.GlobalWrites(WriteGateSwitches.Of(plain)));
    }

    // No static the process could change: every static field is readonly or a constant.
    [Fact]
    public void The_write_gate_decision_keeps_no_writable_static_field()
    {
        foreach (var type in new[] { typeof(WriteGateDecision), typeof(WriteGateSwitches) })
        {
            var writable = type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(field => !field.IsInitOnly && !field.IsLiteral)
                .Select(field => field.Name);
            Assert.Empty(writable);
        }
    }
}
