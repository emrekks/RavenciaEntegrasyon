using System.Net;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-011, F1: the shadow in the real host, on real data of two tenants. (The API and tenant isolation test classes also run with the
// shadow on and fail at their end when it saw a query of our own code that no TenantFilterShadowKnownPaths entry names.)
[Collection("postgres-integration")]
public sealed class TenantFilterShadowHostPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private async Task<(Guid First, Guid Second)> TwoTenantsWithABrandEachAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenants = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var id in tenants)
        {
            db.Tenants.Add(new Tenant { Id = id, Code = $"shadow-{id:N}", DisplayName = "Shadow", CreatedAt = now, UpdatedAt = now });
            db.Brands.Add(new Brand { Id = Guid.CreateVersion7(), TenantId = id, Name = $"Marka{id:N}"[..12], NormalizedName = $"MARKA{id:N}"[..12].ToUpperInvariant(), CreatedAt = now, UpdatedAt = now });
        }
        await db.SaveChangesAsync();
        return (tenants[0], tenants[1]);
    }

    [PostgreSqlFact]
    public async Task A_query_that_lost_its_tenant_condition_is_counted_and_still_returns_what_it_returned()
    {
        var (first, second) = await TwoTenantsWithABrandEachAsync();
        var shadow = fixture.Host!.Services.GetRequiredService<TenantFilterShadow>();
        var before = shadow.UnfilteredQueries;
        await using var scope = fixture.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // The filtered query sees one tenant; the one written without the condition sees both: the shadow counts it, changes nothing.
        var filtered = await db.Brands.AsNoTracking().Where(x => x.TenantId == first && x.Name != "unused-name-a").Select(x => x.TenantId).ToListAsync();
        var unfiltered = await db.Brands.AsNoTracking().Where(x => x.Name != "unused-name-b").Select(x => x.TenantId).ToListAsync();

        Assert.Equal([first], filtered);
        Assert.Contains(first, unfiltered);
        Assert.Contains(second, unfiltered);
        Assert.Equal(before + 1, shadow.UnfilteredQueries);
        var entry = Assert.Single(shadow.Entries, x => x.Caller.Contains(nameof(A_query_that_lost_its_tenant_condition_is_counted_and_still_returns_what_it_returned), StringComparison.Ordinal));
        Assert.Equal(("Brand", "MarketplaceHub.Application.Tests", null), (entry.Entity, entry.Origin, entry.AllTenantsReason));
        Assert.Equal(0L, shadow.Failures);
        // Our own tests' queries are not judged by the known-paths list.
        Assert.DoesNotContain(TenantFilterShadowKnownPaths.Unknown(shadow), x => x.StartsWith("Brand@", StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task Switched_off_the_host_has_no_shadow_and_answers_the_same()
    {
        using var off = fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting(TenantFilterShadow.SwitchKey, "false"));
        Assert.Null(off.Services.GetService<TenantFilterShadow>());
        Assert.Null(off.Services.GetService<IEnumerable<Microsoft.Extensions.Hosting.IHostedService>>()?.FirstOrDefault(x => x.GetType().Name == "TenantFilterShadowStartup"));

        var (clientOff, _, signInOff) = await SignInAsync(off);
        var (clientOn, _, signInOn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (clientOff)
        using (signInOff)
        using (clientOn)
        using (signInOn)
        {
            using var withoutShadow = await clientOff.GetAsync("/api/v1/dashboard/integration-matrix");
            using var withShadow = await clientOn.GetAsync("/api/v1/dashboard/integration-matrix");
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (withoutShadow.StatusCode, withShadow.StatusCode));
            Assert.Equal(await withShadow.Content.ReadAsStringAsync(), await withoutShadow.Content.ReadAsStringAsync());
        }
    }

    private async Task<(HttpClient Client, string Csrf, HttpResponseMessage SignIn)> SignInAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<MarketplaceHub.Api.Security.SessionAuthMiddleware> host)
    {
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(MembershipRole.Administrator), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf, signIn);
    }
}
