using System.Data.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Counts the SQL commands an API host's requests send, so a test can compare the work of two save paths without a clock. What the
// host's background writers send at their own pace (the offer write shadow) is not counted.
internal sealed class SqlCommandCounter : DbCommandInterceptor
{
    private readonly AsyncLocal<bool> inRequest = new();
    private int count;

    // The commands sent since the last call.
    public int Take() => Interlocked.Exchange(ref count, 0);

    // The fixture's host with every context counted here, and a client signed in on it.
    public async Task<(WebApplicationFactory<SessionAuthMiddleware> Host, HttpClient Client, string Csrf)> SignInAsync(ApiEndToEndFixture fixture, MembershipRole role)
    {
        var host = fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(this));
            services.AddSingleton<IStartupFilter>(new RequestMark(inRequest));
        }));
        var client = host.CreateClient();
        var csrf = await fixture.Host.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.True(signIn.IsSuccessStatusCode, await signIn.Content.ReadAsStringAsync());
        return (host, client, csrf);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) => Counted(result);
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) => Counted(result);
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) => Counted(result);

    private ValueTask<T> Counted<T>(T result)
    {
        if (inRequest.Value) Interlocked.Increment(ref count);
        return ValueTask.FromResult(result);
    }

    private sealed class RequestMark(AsyncLocal<bool> inRequest) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, call) =>
            {
                inRequest.Value = true;
                await call();
            });
            next(app);
        };
    }
}
