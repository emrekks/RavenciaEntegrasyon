using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Push;
using MarketplaceHub.Infrastructure.Security;
using MarketplaceHub.Infrastructure.Telemetry;
using MarketplaceHub.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests;

// ARC-011 F5, before Database:TenantScopeRequired=enforce: one pass of every loop of the worker, in the worker's own container, over two
// tenants that have a row of every kind (TenantWorld), with a store of every marketplace each. No query of a pass may run without a tenant
// or a registered all-tenants path, and no save may touch a row of another tenant than the one being served. No request leaves the
// process: every client's transport answers 503.
[Collection("postgres-integration")]
public sealed class TenantScopeLoopsPostgreSqlTests(ITestOutputHelper output)
{
    // "enforce": the same passes end without an error when a finding is refused instead of counted.
    [PostgreSqlTheory]
    [InlineData("shadow")]
    [InlineData("enforce")]
    public async Task Every_pass_of_the_worker_names_its_tenant(string mode)
    {
        await using var world = await WorkerWorld.CreateAsync(mode);
        var checks = world.Host.Services.GetRequiredService<TenantIsolationChecks>();

        foreach (var (name, pass) in world.Passes())
        {
            var before = checks.Entries.ToDictionary(x => (x.Finding, x.Path), x => x.Count);
            await pass();
            foreach (var entry in checks.Entries.Where(x => !before.ContainsKey((x.Finding, x.Path)))) output.WriteLine($"{name}: {entry.Finding} {entry.Path}");
        }

        Assert.Equal([], checks.Entries.Select(x => $"{x.Finding} {x.Path}").Order(StringComparer.Ordinal));
        Assert.Equal([], world.Errors);
        Assert.Equal(0L, checks.Failures);
        Assert.True(checks.ScopedReads > 0);
        // Every tenant had its part: what the sweeps look for is dealt with for both.
        Assert.Equal([], await world.UnfinishedAsync());
    }

    private sealed class WorkerWorld(IHost host, string admin, string database, ConcurrentQueue<string> errors) : IAsyncDisposable
    {
        private readonly List<Guid> tenants = [];
        private DbContextOptions<AppDbContext> options = null!;
        public IHost Host { get; } = host;
        public IReadOnlyCollection<string> Errors => errors;

        public static async Task<WorkerWorld> CreateAsync(string mode)
        {
            var database = $"mh_tenant_loops_{Guid.NewGuid():N}"[..40];
            var own = new NpgsqlConnectionStringBuilder(PostgreSqlTenantIsolationFixture.ConnectionString());
            var admin = new NpgsqlConnectionStringBuilder(own.ConnectionString) { Database = "postgres", Pooling = false }.ConnectionString;
            own.Database = database;
            await ExecuteAsync(admin, $"CREATE DATABASE \"{database}\"");
            var errors = new ConcurrentQueue<string>();
            var host = Build(own.ConnectionString, mode, errors);
            var world = new WorkerWorld(host, admin, database, errors);
            try
            {
                world.options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(own.ConnectionString).Options;
                await using var db = TestDb.New(world.options);
                await db.Database.MigrateAsync();
                for (var tenant = 0; tenant < 2; tenant++)
                {
                    world.tenants.Add(await TenantWorld.SeedAsync(db, DateTimeOffset.UtcNow));
                    await TenantSweepRows.SeedAsync(db, world.tenants[^1], DateTimeOffset.UtcNow);
                }
                // The server's own tenant, whose Drive settings the copies read.
                await db.Database.ExecuteSqlAsync($"""UPDATE iam.bootstrap_state SET "Key" = {OffsiteBackupSettingsService.HostBootstrapKey} WHERE "TenantId" = (SELECT min("TenantId"::text)::uuid FROM iam.bootstrap_state)""");
                return world;
            }
            catch
            {
                await world.DisposeAsync();
                throw;
            }
        }

        public async Task<IReadOnlyList<string>> UnfinishedAsync()
        {
            var left = new List<string>();
            foreach (var tenant in tenants)
            {
                await using var db = TestDb.NewFor(tenant, options);
                left.AddRange((await TenantSweepRows.UnfinishedAsync(db, tenant)).Select(what => $"tenant {tenants.IndexOf(tenant) + 1}: {what}"));
            }
            return left;
        }

        private static IHost Build(string connectionString, string mode, ConcurrentQueue<string> errors)
        {
            var root = Path.Combine(Path.GetTempPath(), "mh-tenant-loops", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "backups"));
            var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AppDb"] = connectionString,
                [TenantIsolationChecks.WriteGuardKey] = mode,
                [TenantIsolationChecks.ScopeRequiredKey] = mode,
                ["Security:CredentialKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
                ["Storage:Root"] = Path.Combine(root, "files"),
                ["DataProtection:KeysRoot"] = Path.Combine(root, "keys"),
                ["FeatureFlags:ExternalWrites"] = "true",
                ["Worker:HealthFile"] = Path.Combine(root, "health"),
                ["Worker:Leadership:Enabled"] = "false",
            });
            builder.Logging.ClearProviders().AddProvider(new ErrorLog(errors));
            builder.Services.AddMarketplaceInfrastructure(builder.Configuration);
            builder.Services.AddLeaseControlDatabase(builder.Configuration);
            builder.Services.AddWorkerService();
            builder.Services.AddHostedService<DashboardSnapshotRefresher>();
            builder.Services.AddScoped<AlertEmailSettingsService>();
            builder.Services.AddSingleton<IAlertEmailSender, GmailSmtpAlertSender>();
            builder.Services.AddSingleton<IBackupEncryptor>(_ => new AgeCommandEncryptor());
            builder.Services.AddSingleton<IBackupSetSource>(_ => new BackupSetDirectory(Path.Combine(root, "backups")));
            builder.Services.AddScoped<OffsiteBackupCopier>();
            builder.Services.AddScoped<OffsiteWalDeltaCopier>();
            builder.Services.AddPushSender(builder.Configuration);
            builder.Services.PostConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new Unavailable()));
            return builder.Build();
        }

        // Every pass by name, in the order a worker's start runs them.
        public IEnumerable<(string Name, Func<Task> Pass)> Passes()
        {
            var worker = Host.Services.GetServices<IHostedService>().OfType<Worker.Worker>().Single();
            var loops = worker.SchedulerLoops();
            // First, while the records they judge are as they were seeded: a later pass closes them for its own reason.
            yield return ("problem alerts", () => Scoped<AppDbContext>(db => OperationalIssueAlerts.RaiseAsync(db, DateTimeOffset.UtcNow, CancellationToken.None)));
            yield return ("package refusals", () => Scoped<IServiceProvider>(services =>
                ActivatorUtilities.CreateInstance<OperationalIssueRetentionService>(services).ResolveSupersededPackageQuantityIssuesAsync(TimeSpan.FromDays(3), CancellationToken.None)));
            yield return ("start: policies", () => Scoped<IScheduledJobProducer>(x => ((ScheduledJobProducer)x).MaintainPoliciesAsync(includeDefaults: true, CancellationToken.None)));
            yield return ("start: schedule", () => Scoped<IScheduledJobProducer>(x => ((ScheduledJobProducer)x).EnqueueDueAsync(atStartup: true, CancellationToken.None)));
            yield return ("schedule again", () => Scoped<IScheduledJobProducer>(x => x.EnqueueDueAsync(CancellationToken.None)));
            yield return ("start: models", () => Scoped<AppDbContext>(db => ProductModelValues.AlignStaleAsync(db, DateTimeOffset.UtcNow, CancellationToken.None)));
            yield return ("dashboard", () => Host.Services.GetServices<IHostedService>().OfType<DashboardSnapshotRefresher>().Single().RefreshDueTenantsAsync(CancellationToken.None));
            foreach (var (name, run) in loops.Where(loop => loop.Name != "RunSchedulerAsync")) yield return (name, () => OnePassAsync(run));
            // The two whose turn depends on the hour or on a disk that refuses.
            yield return ("price check digest", () => Scoped<AppDbContext>(async db =>
            {
                var morning = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero).AddHours(6);
                Assert.NotNull(ReconcileDigestPolicy.DayDue(morning));
                await ReconcileDigestNotices.RaiseAsync(db, morning, CancellationToken.None);
            }));
            yield return ("files the disk keeps", () => Scoped<AppDbContext>(async db =>
            {
                var now = DateTimeOffset.UtcNow;
                await StuckFileIssue.ReviewAsync(db, tenants.ToDictionary(tenant => tenant, _ => now.AddDays(-9)), now, CancellationToken.None);
                await StuckFileIssue.ReviewAsync(db, new Dictionary<Guid, DateTimeOffset>(), now, CancellationToken.None);
            }));
            yield return ("pictures", () => Scoped<AppDbContext>(db => ProductMediaRenditionBackfill.RunAsync(db, Host.Services.GetRequiredService<IPrivateFileStorage>(), Host.Services.GetRequiredService<ProductMediaRenditions>(), TimeSpan.Zero, TimeProvider.System, CancellationToken.None)));
            yield return ("offer write seed", () => Scoped<AppDbContext>(db => OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None)));
            yield return ("offer write codes", () => Scoped<AppDbContext>(db => OfferWriteCodeScan.ScanAsync(db, CancellationToken.None)));
            yield return ("shared references", () => Scoped<AppDbContext>(db => SharedReferenceBackfill.RunAsync(db, TimeProvider.System, null, SchedulerTimingSettings.From(Host.Services.GetRequiredService<IConfiguration>()), CancellationToken.None)));
            // What the lanes ask between their jobs (LaneRuntime): what waits, the next lease, expired leases, the lane alerts.
            yield return ("lanes: job kinds", () => Scoped<AppDbContext>(db => QueueHealthService.RunnableJobKindsAsync(db, DateTimeOffset.UtcNow, CancellationToken.None)));
            yield return ("lanes: alerts", () => Scoped<IServiceProvider>(services => ActivatorUtilities.CreateInstance<LaneWaitMonitor>(services).EvaluateAsync(new LaneWaitAlarm(TimeSpan.Zero, TimeSpan.Zero), LaneWaitMonitor.DefaultWindow, CancellationToken.None)));
            yield return ("lanes: lease", () => Scoped<IJobLeaseService>(jobs => jobs.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None)));
            yield return ("lanes: expired leases", () => Scoped<IJobLeaseService>(jobs => jobs.ReapExpiredAsync(CancellationToken.None)));
            yield return ("lanes: alerts off", () => Scoped<IServiceProvider>(services => ActivatorUtilities.CreateInstance<LaneWaitMonitor>(services).ResolveAllAsync(CancellationToken.None)));
            // The API's own hourly and per-second loops, over the same rows.
            yield return ("leftovers", () => Scoped<LeftoverSweep>(async sweep =>
            {
                var later = DateTimeOffset.UtcNow.AddYears(1);
                await sweep.MarkOrphanFilesAsync(later, CancellationToken.None);
                await sweep.PurgeFilesAsync(later, NullLogger.Instance, CancellationToken.None);
                await sweep.RemoveReplacedKeysAsync(CancellationToken.None);
                await sweep.RemoveDeletedConnectionsAsync(CancellationToken.None);
                await sweep.SweepStagedAsync(later, NullLogger.Instance, CancellationToken.None);
                await sweep.RemoveArchiveOrphansAsync(later, NullLogger.Instance, CancellationToken.None);
            }));
            yield return ("live screen events", () => Scoped<OperationsRealtimeOutbox>(async outbox =>
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var events in (await outbox.ReadDueEventsAsync(now, CancellationToken.None)).GroupBy(x => x.TenantId))
                {
                    await outbox.RecordFailureAsync(events.Key, [.. events.Select(x => x.Id)], now, new InvalidOperationException("test"), CancellationToken.None);
                    await outbox.MarkPublishedAsync(events.Key, [.. events.Select(x => x.Id)], now, CancellationToken.None);
                }
            }));
            yield return ("phones", () => Scoped<AppDbContext>(async db =>
            {
                using var clients = new ApnsClients(ApnsInstallation.Installed(TimeProvider.System), Options.Create(new ApnsOptions()), TimeProvider.System, () => new Unavailable());
                await new PushSender(db, clients, TimeProvider.System, NullLogger<PushSender>.Instance).RunPassAsync(CancellationToken.None);
            }));
            yield return ("drive copy", () => OffsiteBackupWorkerService.TickAsync(Host.Services.GetRequiredService<IServiceScopeFactory>(), CancellationToken.None));
            yield return ("drive deltas", () => OffsiteWalDeltaWorkerService.TickAsync(Host.Services.GetRequiredService<IServiceScopeFactory>(), TimeSpan.Zero, CancellationToken.None));
            yield return ("drive freshness", () => Scoped<OffsiteWalDeltaCopier>(x => x.CheckFreshnessAsync(DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None)));
        }

        private async Task Scoped<T>(Func<T, Task> pass) where T : notnull
        {
            await using var scope = Host.Services.CreateAsyncScope();
            await pass(scope.ServiceProvider.GetRequiredService<T>());
        }

        // The loop as the leader starts it, with a memory in which every loop is long due, until its first pass has ended.
        private static async Task OnePassAsync(Func<CancellationToken, Task> run)
        {
            var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new MeterListener { InstrumentPublished = (instrument, on) => { if (instrument == MarketplaceHubTelemetry.MaintenancePassDuration) on.EnableMeasurementEvents(instrument); } };
            listener.SetMeasurementEventCallback<double>((_, _, tags, _) => ended.TrySetResult(tags.ToArray().Single(tag => tag.Key == "outcome").Value!.ToString()!));
            listener.Start();
            using var stopping = new CancellationTokenSource();
            var memory = new PeriodicMemory();
            foreach (var loop in LoopNames()) memory.Record(loop, DateTimeOffset.UnixEpoch);
            var running = Task.Run(() => { memory.Use(); return run(stopping.Token); });
            try { await ended.Task.WaitAsync(TimeSpan.FromMinutes(2)); }
            finally
            {
                await stopping.CancelAsync();
                await running;
            }
        }

        // The names the loops give themselves (WorkerPeriodic.RunPeriodicAsync's last argument).
        private static IEnumerable<string> LoopNames() =>
            Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "MarketplaceHub.Worker"), "*.cs")
                .SelectMany(file => Regex.Matches(File.ReadAllText(file), "stoppingToken, \"([a-z-]+)\"\\)").Select(match => match.Groups[1].Value));

        private static string RepositoryRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
            throw new InvalidOperationException("Repository root not found.");
        }

        private static async Task ExecuteAsync(string connectionString, string sql)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Host.Dispose();
            NpgsqlConnection.ClearAllPools();
            await ExecuteAsync(admin, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
        }
    }

    private sealed class Unavailable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request });
    }

    // What a pass logs as an error: a pass or a step of one that failed.
    private sealed class ErrorLog(ConcurrentQueue<string> errors) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) errors.Enqueue($"{formatter(state, exception)} {exception}");
        }
        public void Dispose() { }
    }
}
