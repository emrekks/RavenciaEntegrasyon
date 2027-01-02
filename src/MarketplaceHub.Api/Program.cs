using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Dashboard;
using MarketplaceHub.Api.Invoicing;
using MarketplaceHub.Api.Marketplace;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Api.Realtime;
using MarketplaceHub.Api.Reports;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Api.Settings;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Bootstrap;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

if (MarketplaceHub.Api.Common.CommandLine.Refusal(args) is { } refusal)
{
    Console.Error.WriteLine(refusal);
    Environment.ExitCode = MarketplaceHub.Api.Common.CommandLine.UsageExitCode;
    return;
}

if (args is ["healthcheck"])
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    try
    {
        using var response = await client.GetAsync("http://127.0.0.1:8080/health/ready");
        Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException)
    {
        Environment.ExitCode = 1;
    }
    catch (TaskCanceledException)
    {
        Environment.ExitCode = 1;
    }

    return;
}

var builder = WebApplication.CreateBuilder(args);
DependencyInjection.ApplyFileBackedSecrets(builder.Configuration);
builder.Host.UseSerilog((_, configuration) => configuration
    // Every request wrote "Executing endpoint" and "Setting HTTP status code" lines (~240 a minute on live, 10 Nov 2026).
    // Warning keeps unhandled request failures (ExceptionHandlerMiddleware, Kestrel, SignalR errors) visible.
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
    // The HttpClient factory logs four Information lines per outbound call; the adapters log their own failures.
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.With<SecretPathEnricher>()
    .WriteTo.Console(new RenderedCompactJsonFormatter()));
builder.Services.AddMarketplaceInfrastructure(builder.Configuration);
// A deploy stops the API with SIGTERM; requests still running get up to 40 s to finish (as the worker does) so
// fewer of them are cut off and left as an unknown outcome. The container's stop_grace_period must exceed it.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(40));
builder.Services.AddScoped<BreakGlassService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantContextAccessor, HttpTenantContextAccessor>();
builder.Services.AddProblemDetails();
// Unreadable bodies and parameters are thrown (also outside Development) so ApiExceptionHandler can
// answer them with 400 in the panel's error shape.
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddSignalR(options => options.AddFilter<HubOriginFilter>());
builder.Services.AddHostedService<OperationsRealtimeBroadcaster>();
builder.Services.AddSingleton<OperationsHubConnections>();
builder.Services.AddHostedService<OperationsHubSessionWatcher>();
builder.Services.AddHostedService<ApiIdempotencyRetentionService>();
// Audit SEC-001: logs once at start which database role the API uses, a warning while it is a superuser.
builder.Services.AddHostedService<MarketplaceHub.Infrastructure.Persistence.DatabaseRoleCheck>();
builder.Services.AddHostedService<PurgedFileRetentionService>();
builder.Services.AddHostedService<CategoryRequirementsChangeListener>();
// The most polled reads, run once after start so the first user after a deploy is served compiled queries.
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Persistence.ReadWarmupTenants>();
builder.Services.AddHostedService<ReadPathWarmup>();
builder.Services.AddSingleton<SignInThrottle>();
builder.Services.AddSingleton<ISignInBlocks>(services => services.GetRequiredService<SignInThrottle>());
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("172.30.10.0/24"));
});
builder.Services.AddSingleton<PostgresHealthCheck>();
builder.Services.AddSingleton<JobQueueHealthCheck>();
builder.Services.AddSingleton<OrderReadHealthCheck>();
builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"])
    .AddCheck<JobQueueHealthCheck>("job-queue", tags: ["ready", "queues"])
    .AddCheck<OrderReadHealthCheck>("order-reads", tags: ["order-reads"]);
builder.Services.AddHttpClient(PublicNetwork.ClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(12);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; RavenciaMediaProxy/1.0)");
}).ConfigurePrimaryHttpMessageHandler(PublicNetwork.Handler);
// While the platform administrator looks at a firm's panel no request goes out with its keys; a product's picture is still fetched.
builder.Services.AddSingleton<Microsoft.Extensions.Http.IHttpMessageHandlerBuilderFilter>(new SupportView.NoOutgoingRequests(PublicNetwork.ClientName));
// Sign-in, the steps after it, a per-network ceiling and the webhook limits (see RateLimitPolicies).
builder.Services.AddRateLimiter(options => RateLimitPolicies.Configure(options, builder.Configuration));
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Alerts.AlertEmailSettingsService>();
// Admin Paneli › Sunucu › Yedek: tells the owner when the copy's age key or Google account changes.
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Backups.OffsiteBackupChangeAlert>();
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Alerts.AlertRecipientNotice>();
// A completed sign-in from a device the account has not used: the notification center, and the alert e-mail for owners and administrators.
builder.Services.AddSingleton<NewSignInNotice>();
// Ayarlar › Yapay Zekâ and its consumers (the size chart). The SDK applies its own per-call timeouts.
builder.Services.AddHttpClient(MarketplaceHub.Infrastructure.Ai.ClaudeClient.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<MarketplaceHub.Infrastructure.Ai.IClaudeClient, MarketplaceHub.Infrastructure.Ai.ClaudeClient>();
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Ai.AiSettingsService>();
// Phone notifications: whether the installation has an APNs key (the worker's push sender signs with it), and each person's settings.
builder.Services.AddApnsKey(builder.Configuration);
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Persistence.PushSettingsService>();
// One size chart per product and two Claude runs per tenant at once; a 24-hour spend ceiling (Ai:DailySpendLimitUsd).
builder.Services.AddSingleton<MarketplaceHub.Infrastructure.Ai.AiRunGate>();
builder.Services.AddSingleton<MarketplaceHub.Api.Common.ExportGate>();
builder.Services.AddSingleton(MarketplaceHub.Infrastructure.Ai.AiSpendLimit.From(builder.Configuration));
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Ai.ClaudeService>();
builder.Services.AddScoped<MarketplaceHub.Infrastructure.SizeCharts.SizeChartService>();
builder.Services.AddSingleton<MarketplaceHub.Infrastructure.Alerts.IAlertEmailSender, MarketplaceHub.Infrastructure.Alerts.GmailSmtpAlertSender>();
builder.Services.AddScoped<IWebhookRouteGate, WebhookRouteGate>();
builder.Services.AddSingleton<WebhookConnectionQuota>();
// The OpenAPI description of the panel's API (API-GUVENLIK-8). Only the document service is registered: no route
// serves it in any environment; ApiOpenApiDocumentTests writes it to the contract file the web is generated from.
builder.Services.AddOpenApi("v1", options => options
    .AddOperationTransformer<MarketplaceHub.Api.Common.OpenApiOperationContract>()
    .AddDocumentTransformer<MarketplaceHub.Api.Common.OpenApiContract>());

// The check only reads: an empty or damaged key ring must stay as it is, not get a fresh key that hides the loss.
if (args is ["secrets", "check"]) builder.Services.Configure<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>(options => options.AutoGenerateKeys = false);

var app = builder.Build();
var isAdministrativeCommand = args.Any(argument => argument is "migrate" or "bootstrap" or "healthcheck" or "secrets");
if (!isAdministrativeCommand && builder.Environment.IsDevelopment() && string.Equals(builder.Configuration["MARKETPLACEHUB_ENVIRONMENT"], "PILOT_LOCAL", StringComparison.OrdinalIgnoreCase))
{
    await using var seedScope = app.Services.CreateAsyncScope();
    await seedScope.ServiceProvider.GetRequiredService<LocalDevelopmentSeedService>().EnsureAsync(CancellationToken.None);
}
// The migration session runs with its own lock_timeout and statement_timeout (DatabaseMigrator).
if (args is ["migrate"]) { await using var scope = app.Services.CreateAsyncScope(); await DatabaseMigrator.MigrateAsync(scope.ServiceProvider, app.Logger, CancellationToken.None); return; }
if (args is ["bootstrap"]) { await using var scope = app.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<BootstrapService>().RunAsync(CancellationToken.None); return; }
if (args is ["identity", "reset-mfa", var email, var reason]) { await using var scope = app.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<BreakGlassService>().ResetMfaAsync(email, reason, CancellationToken.None); return; }
// Prints the one-time password once; the owner must change it at the next sign-in.
if (args is ["identity", "reset-password", var resetEmail, var resetReason])
{
    await using var scope = app.Services.CreateAsyncScope();
    var temporary = await scope.ServiceProvider.GetRequiredService<BreakGlassService>().ResetPasswordAsync(resetEmail, resetReason, CancellationToken.None);
    Console.Out.WriteLine($"Temporary password (change it at the next sign-in): {temporary}");
    return;
}
if (await PlatformTenantCommands.RunAsync(args, app.Services, Console.Out, CancellationToken.None)) return;
if (await StoredSecretsCheck.RunAsync(args, app.Services, Console.Out, CancellationToken.None)) return;

app.UseForwardedHeaders();
// Queue monitoring is for the server's own network (see FetchMetadata.IsFromServerNetwork). At the edge,
// Caddy answers every /health/* path except /health/live with 404 for public sources; the deploy scripts
// probe /health/ready from the host itself.
app.Use(async (context, next) =>
{
    if ((context.Request.Path.StartsWithSegments("/health/queues") || context.Request.Path.StartsWithSegments("/health/order-reads")) && !FetchMetadata.IsFromServerNetwork(context))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});
app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    var correlation = CorrelationId.FromRequest(context.Request.Headers["X-Correlation-ID"].FirstOrDefault());
    context.TraceIdentifier = correlation; context.Response.Headers["X-Correlation-ID"] = correlation;
    // A person waits for this answer on screen: an invoice the request (or its dialog's inline run) could not create is
    // shown to them and not announced in the bell again (InvoiceProblemNoticePolicy). Every other invoice problem still is, and
    // so is a refusal after the tab was closed (the client's own token, taken before WithServerBudget replaces it).
    using (Serilog.Context.LogContext.PushProperty("CorrelationId", correlation))
    using (MarketplaceHub.Infrastructure.Persistence.InvoiceProblemNoticeScope.UserWatching(context.RequestAborted)) await next();
});
app.UseMiddleware<RequestSecurityMiddleware>();
// Before the session lookup and the idempotency body buffering: a refused request costs neither.
app.UseRateLimiter();
app.UseMiddleware<SessionAuthMiddleware>();
app.UseMiddleware<SessionStateBoundaryMiddleware>();
app.UseMiddleware<SupportSessionMiddleware>();
app.UseMiddleware<RoleAuthorizationMiddleware>();
app.UseMiddleware<ElevatedRoleMfaMiddleware>();
// Before the idempotency record is opened: a request that waits for its workspace's place holds nothing meanwhile.
app.UseMiddleware<PanelRequestShareMiddleware>();
app.UseMiddleware<IdempotencyMiddleware>();
// API-GUVENLIK-8: the old query parameters, accepted (counted and logged) or refused by Api:AcceptDeprecatedParameters.
app.UseMiddleware<MarketplaceHub.Api.Common.DeprecatedParameterMiddleware>();
app.MapAuthEndpoints();
app.MapReleaseNotesEndpoints();
app.MapCatalogEndpoints();
app.MapDashboardEndpoints();
app.MapReportsEndpoints();
app.MapJobEndpoints();
app.MapOrderQuarantineEndpoints();
app.MapReturnQuarantineEndpoints();
app.MapPriceStockSendLogEndpoints();
app.MapMarketplaceComparisonEndpoints();
app.MapNotificationEndpoints();
app.MapPushEndpoints();
app.MapProductActivityEndpoints();
app.MapMarketplaceEndpoints();
app.MapReturnBulkEndpoints();
app.MapQuestionEndpoints();
app.MapInvoicingEndpoints();
app.MapSettingsEndpoints();
app.MapAlertEmailEndpoints();
app.MapOffsiteBackupEndpoints();
app.MapAiEndpoints();
app.MapUserManagementEndpoints();
app.MapSecurityPolicyEndpoints();
app.MapWorkspaceInvitationEndpoints();
app.MapPlatformTenantEndpoints();
app.MapPlatformTenantOwnerEndpoints();
app.MapPlatformTenantProblemEndpoints();
app.MapSupportSessionEndpoints();
app.MapPlatformTenantDeletionEndpoints();
app.MapPlatformNotificationEndpoints();
app.MapPlatformQueueEndpoints();
app.MapWorkspacePackageEndpoints();
app.MapPlatformContactEndpoints();
app.MapHub<OperationsHub>("/hubs/operations");
app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
// Monitoring endpoint: a stuck queue (Degraded) is reported as 503 here, while /health/ready stays 200.
app.MapHealthChecks("/health/queues", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("queues"),
    ResultStatusCodes =
    {
        [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy] = StatusCodes.Status200OK,
        [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable,
        [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
    }
});
// Monitoring endpoint (OPS-010): a stalled new-order read is 503 here, on its own, so /health/queues stays a pure queue signal.
app.MapHealthChecks("/health/order-reads", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("order-reads"),
    ResultStatusCodes =
    {
        [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy] = StatusCodes.Status200OK,
        [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable,
        [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
    }
});
app.Run();

public partial class Program;
