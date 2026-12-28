using System.Collections.Concurrent;
using System.Net;
using MarketplaceHub.Api.Marketplace;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What one workspace's screens, summaries and deliveries take beside another's (tenant plan 5.1). The limits a workspace has are asked in
// TenantQuotaPostgreSqlTests.
public sealed class PanelRequestShareTests
{
    [Fact]
    public async Task AFullWorkspaceWaitsForItsOwnPlace_AndAnotherDoesNot()
    {
        using var places = new PanelRequestPlaces();
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        var first = places.Try(one, 1);
        Assert.True(first.IsAcquired);
        Assert.False(places.Try(one, 1).IsAcquired);
        Assert.True(places.Try(two, 1).IsAcquired);

        // The line moves when a request ends; one that waited too long gets nothing, and a person who left ends its wait.
        Assert.Null(await places.WaitAsync(one, 1, TimeSpan.FromMilliseconds(50), CancellationToken.None));
        using var left = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await places.WaitAsync(one, 1, TimeSpan.FromMinutes(1), left.Token));
        var next = places.WaitAsync(one, 1, TimeSpan.FromMinutes(1), CancellationToken.None).AsTask();
        Assert.False(next.IsCompleted);
        first.Dispose();
        Assert.True((await next)!.IsAcquired);
    }

    [Fact]
    public void WhatTakesAPlace_AndWhoseQueriesAreCut()
    {
        Assert.True(PanelRequestShareMiddleware.Counts(Request("/api/v1/orders")));
        Assert.False(PanelRequestShareMiddleware.Counts(Request("/hubs/operations")));
        Assert.False(PanelRequestShareMiddleware.Counts(Request($"/api/v1/files/product-media/{Guid.NewGuid():D}/content")));
        Assert.False(PanelRequestShareMiddleware.Counts(Request("/api/v1/invoice-workspace/confirm", new ServerBudget())));

        Assert.True(PanelRequestShareMiddleware.AnswersAScreen(Request("/api/v1/orders", new Answer("application/json"))));
        Assert.False(PanelRequestShareMiddleware.AnswersAScreen(Request("/api/v1/products/transfer/export.xlsx", new Answer("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"))));
        var post = Request("/api/v1/orders");
        post.Request.Method = "POST";
        Assert.False(PanelRequestShareMiddleware.AnswersAScreen(post));
    }

    [Fact]
    public void AFullMemoryDropsOnlyTheAnswersOfTheWorkspaceThatFillsIt()
    {
        var (busy, quiet) = (Guid.NewGuid(), Guid.NewGuid());
        var memory = new ConcurrentDictionary<string, int>();
        for (var i = 0; i < 5; i++) memory[$"{quiet:N}|{i}"] = i;
        for (var i = 0; i < TenantMemory.Kept - 1; i++) memory[$"{busy:N}|{i}"] = i;
        TenantMemory.MakeRoom(memory, quiet, _ => false);
        TenantMemory.MakeRoom(memory, busy, _ => false);
        Assert.Equal(TenantMemory.Kept + 4, memory.Count);
        memory[$"{busy:N}|last"] = 0;
        TenantMemory.MakeRoom(memory, busy, _ => false);
        Assert.Equal(5, memory.Count);
        Assert.All(memory.Keys, key => Assert.StartsWith($"{quiet:N}|", key, StringComparison.Ordinal));
        for (var i = 0; i < TenantMemory.Kept; i++) memory[$"{busy:N}|{i}"] = i;
        TenantMemory.MakeRoom(memory, quiet, answer => answer > 1);
        Assert.Equal(4, memory.Count);
    }

    [Fact]
    public async Task OneWorkspacesReportsDoNotDropAnothers()
    {
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        var cache = new ReportCache();
        cache.Set(one, "one", Open());
        for (var i = 0; i < 3 * ReportCache.Entries; i++) cache.Set(two, $"two-{i}", Open(), ReportCache.LimitedEntries);
        Assert.NotNull(await cache.GetAsync(null!, one, "one", CancellationToken.None));
        Assert.Null(await cache.GetAsync(null!, two, "one", CancellationToken.None));
        cache.Forget(two);
        Assert.NotNull(await cache.GetAsync(null!, one, "one", CancellationToken.None));

        // However many workspaces with a package there are, they keep a bounded number together, each at least its newest.
        var many = Enumerable.Range(0, 60).Select(_ => Guid.NewGuid()).ToList();
        foreach (var workspace in many) for (var i = 0; i < ReportCache.LimitedEntries; i++) cache.Set(workspace, $"{i}", Open(), ReportCache.LimitedEntries);
        var kept = 0;
        foreach (var workspace in many) for (var i = 0; i < ReportCache.LimitedEntries; i++) if (await cache.GetAsync(null!, workspace, $"{i}", CancellationToken.None) is not null) kept++;
        Assert.InRange(kept, many.Count, ReportCache.AllLimitedEntries);
        Assert.NotNull(await cache.GetAsync(null!, many[^1], $"{ReportCache.LimitedEntries - 1}", CancellationToken.None));
        Assert.NotNull(await cache.GetAsync(null!, one, "one", CancellationToken.None));

        static ReportCache.Entry Open() => new((ReportSalesView)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ReportSalesView)), default, default, default, Closed: false);
    }

    // Until the installation's own addresses are known (the limits only counted, or no other workspace open), every delivery shares its allowance.
    [Fact]
    public void WithoutAnotherWorkspace_EveryDeliverySharesTheInstallationsAllowance()
    {
        using var limiter = WebhookRateLimits.Concurrency();
        var services = new ServiceCollection().AddSingleton(new OwnWebhookAddresses(new TenantQuotas(enforces: true, TimeProvider.System), TimeProvider.System, null!))
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()).BuildServiceProvider();
        var leases = Enumerable.Range(0, WebhookRateLimits.ConcurrentDeliveries).Select(_ => limiter.AttemptAcquire(Delivery(services, Guid.NewGuid()))).ToList();
        Assert.All(leases, lease => Assert.True(lease.IsAcquired));
        Assert.False(limiter.AttemptAcquire(Delivery(services, Guid.NewGuid())).IsAcquired);
        leases.ForEach(lease => lease.Dispose());
    }

    internal static HttpContext Delivery(IServiceProvider services, Guid address)
    {
        var context = Request($"/api/v1/hooks/{address:D}/t");
        context.RequestServices = services;
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.1");
        return context;
    }

    private static DefaultHttpContext Request(string path, object? metadata = null)
    {
        var context = new DefaultHttpContext();
        (context.Request.Method, context.Request.Path) = ("GET", path);
        context.SetEndpoint(new Endpoint(null, metadata is null ? [] : new EndpointMetadataCollection(metadata), path));
        return context;
    }

    private sealed record Answer(string Type) : IProducesResponseTypeMetadata
    {
        Type? IProducesResponseTypeMetadata.Type => typeof(object);
        public int StatusCode => StatusCodes.Status200OK;
        public IEnumerable<string> ContentTypes => [Type];
    }
}
