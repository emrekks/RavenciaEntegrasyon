using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Worker;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

var builder = Host.CreateApplicationBuilder(args);
AddWorkerAppSettings(builder);
DependencyInjection.ApplyFileBackedSecrets(builder.Configuration);
// Second worker (A7): with Worker:Replicas above 1 this copy takes its share of the pool and the dispatcher slots, as the last
// configuration source; with one copy (the default) there is nothing to add.
if (WorkerReplicas.Overrides(builder.Configuration) is { Count: > 0 } replicaShare) builder.Configuration.AddInMemoryCollection(replicaShare);
// Every SQL statement logged at Information filled the container's 50 MB log budget in ~20 minutes,
// so incident logs were gone before anyone could read them. Failed commands are still logged as errors.
builder.Services.AddSerilog(configuration => configuration
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
    // The HttpClient factory logged four Information lines per marketplace call (~77% of all worker lines). The
    // adapters log their own failures under their own categories, and these categories still log warnings.
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    // Log scopes (the job, its type, connection and correlation id) become properties of every line.
    .Enrich.FromLogContext()
    // Second worker (A8): every line names the copy that wrote it, so the five-minute shadow summaries (offer write model, write
    // gates, tenant filter, shared references), whose counters are per process, are read per copy and summed across copies.
    .Enrich.WithProperty(WorkerReplicas.LogProperty, WorkerReplicas.Name)
    .WriteTo.Console(new RenderedCompactJsonFormatter()));
builder.Services.AddMarketplaceInfrastructure(builder.Configuration);
// Queue phase 4: heartbeats, completions and releases on a small pool of their own (Worker:Resilience:LeaseControlPool).
builder.Services.AddLeaseControlDatabase(builder.Configuration);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(40));
builder.Services.AddWorkerService();
// Audit SEC-001: logs once at start which database role the worker uses, a warning while it is a superuser.
builder.Services.AddHostedService<DatabaseRoleCheck>();
// The dashboard snapshot is rebuilt here, debounced per tenant, instead of in the API's realtime dispatcher.
builder.Services.AddHostedService<DashboardSnapshotRefresher>();
// One pass a start: the small copies of product photos stored before thumbnails existed (idempotent).
builder.Services.AddHostedService<MarketplaceHub.Infrastructure.Files.ProductMediaRenditionBackfill>();
// Offer write model, phase F0: seeds the shadow rows of offers that have none, once per start (resumable, idempotent).
builder.Services.AddHostedService<MarketplaceHub.Infrastructure.Persistence.OfferWriteStateSeeder>();
// Offer write model: once an hour, the ACTIVE offers the model never sends because they have no marketplace code (a log line).
builder.Services.AddHostedService<MarketplaceHub.Infrastructure.Persistence.OfferWriteCodeScanner>();
// ARC-010: once a start, the lists the connections already hold copied into the shared reference store (idempotent, off with
// References:SharedStore:Writes; outside the reference read window).
builder.Services.AddHostedService<MarketplaceHub.Infrastructure.Persistence.SharedReferenceBackfillService>();
// Sistem Ayarları › Google Drive Yedeği: the age-encrypted copy of the newest verified backup set to the owner's Drive
// (the backup volume is mounted read-only at OffsiteBackup:BackupRoot), and its alert e-mails.
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Alerts.AlertEmailSettingsService>();
builder.Services.AddSingleton<MarketplaceHub.Infrastructure.Alerts.IAlertEmailSender, MarketplaceHub.Infrastructure.Alerts.GmailSmtpAlertSender>();
builder.Services.AddSingleton<MarketplaceHub.Infrastructure.Backups.IBackupEncryptor>(_ => new MarketplaceHub.Infrastructure.Backups.AgeCommandEncryptor());
builder.Services.AddSingleton<MarketplaceHub.Infrastructure.Backups.IBackupSetSource>(_ => new MarketplaceHub.Infrastructure.Backups.BackupSetDirectory(builder.Configuration["OffsiteBackup:BackupRoot"] ?? "/var/lib/marketplacehub/backups"));
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Backups.OffsiteBackupCopier>();
builder.Services.AddHostedService<MarketplaceHub.Infrastructure.Backups.OffsiteBackupWorkerService>();
// The host's 15-minute WAL deltas to the same Drive folder (off unless OffsiteBackup:WalDelta:Enabled; RUNBOOK-GERI-ALMA 9a).
builder.Services.AddScoped<MarketplaceHub.Infrastructure.Backups.OffsiteWalDeltaCopier>();
builder.Services.AddHostedService<MarketplaceHub.Infrastructure.Backups.OffsiteWalDeltaWorkerService>();
// Phone notifications: the tenant's APNs key, entered by the owner in the panel.
builder.Services.AddSingleton<MarketplaceHub.Infrastructure.Persistence.PushApnsStore>();
builder.Services.AddPushSender(builder.Configuration);
var host = builder.Build();

if (args is [EfaturamConnectionTest.Command, var publicIdText]
    && Guid.TryParse(publicIdText, out var publicId))
{
    await EfaturamConnectionTest.RunAsync(host.Services, publicId, Console.Out, CancellationToken.None);
    return;
}

await host.RunAsync();

// In containers the content root is /app (shared with the API) while the worker binaries,
// including its own appsettings.json, live in /app/worker. Load that file right after the
// content-root JSON files so worker settings apply but environment variables still win.
static void AddWorkerAppSettings(HostApplicationBuilder builder)
{
    var workerDirectory = AppContext.BaseDirectory;
    var contentRoot = Path.GetFullPath(builder.Environment.ContentRootPath);
    if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workerDirectory)), Path.TrimEndingDirectorySeparator(contentRoot), StringComparison.OrdinalIgnoreCase)) return;
    var sources = builder.Configuration.Sources;
    var insertAt = 0;
    for (var index = 0; index < sources.Count; index++)
        if (sources[index] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource) insertAt = index + 1;
    var fileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(workerDirectory);
    foreach (var fileName in new[] { "appsettings.json", $"appsettings.{builder.Environment.EnvironmentName}.json" })
    {
        if (!File.Exists(Path.Combine(workerDirectory, fileName))) continue;
        sources.Insert(insertAt++, new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource { FileProvider = fileProvider, Path = fileName, Optional = true, ReloadOnChange = false });
    }
}
