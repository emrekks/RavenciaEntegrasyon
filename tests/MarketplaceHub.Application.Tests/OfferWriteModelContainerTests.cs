using System.Reflection;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The offer write model's configuration lives in the container (audit 20 Dec 2026, item 7): each container holds its own model,
// a path reads it through its context, and nothing process-wide is left for one host or test to change for the next.
public sealed class OfferWriteModelContainerTests
{
    private static ServiceProvider Container(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql("Host=localhost;Database=model-only"));
        services.AddSingleton(_ => OfferWriteModel.ForConfiguration(configuration, null));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void A_context_reads_its_own_containers_model_and_a_context_without_one_gets_a_fixed_model_of_its_own()
    {
        using var mirrorOn = Container(new() { [OfferWriteModel.MirrorKey] = "true" });
        using var mirrorOff = Container(new() { [OfferWriteModel.MirrorKey] = "false" });
        using var first = mirrorOn.CreateScope();
        using var second = mirrorOff.CreateScope();
        var on = OfferWriteModel.Of(first.ServiceProvider.GetRequiredService<AppDbContext>());
        var off = OfferWriteModel.Of(second.ServiceProvider.GetRequiredService<AppDbContext>());

        Assert.Same(mirrorOn.GetRequiredService<OfferWriteModel>(), on);
        Assert.Same(on, OfferWriteModel.From(first.ServiceProvider));
        Assert.True(on.MirrorEnabled);
        Assert.True(on.Background);
        Assert.False(off.MirrorEnabled);

        using var plain = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);
        var fixedModel = OfferWriteModel.Of(plain);
        Assert.True(fixedModel.Enabled);
        Assert.False(fixedModel.MirrorEnabled);
        Assert.False(fixedModel.Background);
        Assert.NotSame(fixedModel, OfferWriteModel.Of(plain));
    }

    // No static the process could change and no test seam: every static field is readonly or a constant, none is an AsyncLocal (a
    // flow-scoped override), and the model has no Use method nor a nested disposable that restores one. A test puts its model into the
    // container its contexts carry (PostgreSqlTenantIsolationFixture.UseService).
    [Fact]
    public void The_model_keeps_no_writable_static_field_and_no_flow_override()
    {
        var statics = typeof(OfferWriteModel).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        Assert.Empty(statics.Where(field => !field.IsInitOnly && !field.IsLiteral).Select(field => field.Name));
        Assert.Empty(statics.Where(field => field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(AsyncLocal<>)).Select(field => field.Name));
        Assert.Empty(typeof(OfferWriteModel).GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(method => method.Name == "Use" || method.ReturnType == typeof(IDisposable) && method.IsStatic).Select(method => method.Name));
        Assert.Empty(typeof(OfferWriteModel).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .Where(type => typeof(IDisposable).IsAssignableFrom(type)).Select(type => type.Name));
    }
}
