using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-011, F1: the shadow names the queries that lost their TenantId condition. These cases run against the model only
// (a query is compiled, never run), so they pin what the analyzer reads and what the shadow counts.
public sealed class TenantFilterShadowTests
{
    // One context options (so EF keeps one internal service provider for these tests) whose interceptor hands every compiled query to the
    // shadow of the test that is running; each test has its own shadow and its own counters. Shapes differ from test to test, so EF compiles each here.
    private sealed class Bridge : Microsoft.EntityFrameworkCore.Diagnostics.IQueryExpressionInterceptor
    {
        public TenantFilterShadow? Target { get; set; }

        public System.Linq.Expressions.Expression QueryCompilationStarting(System.Linq.Expressions.Expression queryExpression, Microsoft.EntityFrameworkCore.Diagnostics.QueryExpressionEventData eventData)
        {
            Target?.QueryCompilationStarting(queryExpression, eventData);
            return queryExpression;
        }
    }

    private static readonly Bridge Forward = new();
    private const string ModelOnly = "Host=localhost;Port=5432;Database=metadata-only;Username=metadata-only;Password=metadata-only";
    private static readonly DbContextOptions<AppDbContext> Observed = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ModelOnly).AddInterceptors(Forward).Options;

    private static (AppDbContext Db, TenantFilterShadow Shadow) Context()
    {
        var shadow = new TenantFilterShadow();
        Forward.Target = shadow;
        return (new AppDbContext(Observed), shadow);
    }

    private static (AppDbContext Db, TenantFilterShadow Shadow) Context(TenantFilterShadow shadow)
    {
        Forward.Target = shadow;
        return (new AppDbContext(Observed), shadow);
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    private static readonly Guid Tenant = Guid.NewGuid();

    private static void Compile<T>(IQueryable<T> query) => _ = query.ToQueryString();

    [Fact]
    public void A_query_with_its_tenant_condition_is_not_counted()
    {
        var (db, shadow) = Context();
        using (db)
        {
            Compile(db.Products.Where(x => x.TenantId == Tenant && x.Title != ""));
            Compile(db.Products.AsNoTracking().Where(x => x.Id == Guid.Empty).Where(x => x.TenantId == Tenant).Select(x => x.Id));
        }
        Assert.Equal((2L, 2L, 0L), (shadow.QueriesCompiled, shadow.TenantScopedQueries, shadow.UnfilteredQueries));
        Assert.Empty(shadow.Entries);
    }

    [Fact]
    public void A_query_without_it_is_counted_by_entity_and_by_the_method_that_asked()
    {
        var (db, shadow) = Context();
        using (db) Compile(db.Products.Where(x => x.Title != ""));
        var entry = Assert.Single(shadow.Entries);
        Assert.Equal(("Product", "Bridge.QueryCompilationStarting", "MarketplaceHub.Application.Tests", null, 1L), (entry.Entity, entry.Caller, entry.Origin, entry.AllTenantsReason, entry.Shapes));
        Assert.Equal(1L, shadow.UnfilteredQueries);
    }

    // Stands in for the database: the connection is never opened and no statement is sent, only its text is kept.
    private sealed class NoDatabase : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor, Microsoft.EntityFrameworkCore.Diagnostics.IDbConnectionInterceptor
    {
        public List<string> Sent { get; } = [];

        public ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> ConnectionOpeningAsync(System.Data.Common.DbConnection connection,
            Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult.Suppress());

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Sent.Add(command.CommandText);
            return ValueTask.FromResult(Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>.SuppressWithResult(0));
        }
    }

    [Fact]
    public async Task A_bulk_update_or_delete_is_judged_by_its_own_predicate()
    {
        var shadow = new TenantFilterShadow();
        Forward.Target = shadow;
        var database = new NoDatabase();
        using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(Observed).AddInterceptors(database).Options))
        {
            await db.Brands.Where(x => x.TenantId == Tenant && x.Name == "a").ExecuteUpdateAsync(set => set.SetProperty(x => x.Name, "b"));
            await db.Brands.Where(x => x.TenantId == Tenant).ExecuteDeleteAsync();
            await db.Brands.Where(x => x.Name == "a").ExecuteDeleteAsync();
        }
        // All three were translated into a statement, the first two with the tenant condition in it.
        Assert.Equal(["UPDATE", "DELETE", "DELETE"], database.Sent.Select(x => x.TrimStart()[..6]).ToArray());
        Assert.Equal([true, true, false], database.Sent.Select(x => x.Contains("\"TenantId\" = ", StringComparison.Ordinal)).ToArray());
        Assert.Equal((3L, 3L, 1L), (shadow.QueriesCompiled, shadow.TenantScopedQueries, shadow.UnfilteredQueries));
        Assert.Equal(["Brand"], shadow.Entries.Select(x => x.Entity).ToArray());
    }

    [Fact]
    public void An_entity_without_a_tenant_is_not_judged()
    {
        var (db, shadow) = Context();
        using (db) Compile(db.Tenants.Where(x => x.Code != ""));
        Assert.Equal((1L, 0L, 0L), (shadow.QueriesCompiled, shadow.TenantScopedQueries, shadow.UnfilteredQueries));
    }

    [Fact]
    public void A_nested_query_is_a_chain_of_its_own()
    {
        var (db, shadow) = Context();
        using (db)
        {
            // Outer filtered, inner not: the inner root is named.
            Compile(db.Products.Where(x => x.TenantId == Tenant && db.ProductVariants.Any(v => v.ProductId == x.Id)));
            // Inner filtered, outer not: the outer root is named (a TenantId read inside the inner query never filters the outer chain).
            Compile(db.Products.Where(x => db.ProductVariants.Any(v => v.TenantId == Tenant && v.ProductId == x.Id)));
            // Both filtered: nothing.
            Compile(db.Products.Where(x => x.TenantId == Tenant && db.ProductVariants.Any(v => v.TenantId == x.TenantId && v.ProductId == x.Id)));
        }
        Assert.Equal(["ProductVariant", "Product"], shadow.Entries.Select(x => x.Entity).OrderByDescending(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(2L, shadow.UnfilteredQueries);
    }

    [Fact]
    public void A_join_is_filtered_through_its_keys_only()
    {
        var (db, shadow) = Context();
        using (db)
        {
            Compile(from p in db.Products join v in db.ProductVariants on new { p.TenantId, p.Id } equals new { v.TenantId, Id = v.ProductId } select v.Id);
            Compile(from p in db.Products join v in db.ProductVariants on p.Id equals v.ProductId select v.Id);
        }
        Assert.Equal(["Product", "ProductVariant"], shadow.Entries.Select(x => x.Entity).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(1L, shadow.UnfilteredQueries);
    }

    [Fact]
    public void A_projection_or_an_ordering_does_not_filter()
    {
        var (db, shadow) = Context();
        using (db)
        {
            Compile(db.Products.Select(x => new { x.TenantId, x.Id }));
            Compile(db.Products.OrderBy(x => x.TenantId));
        }
        Assert.Equal(2L, shadow.UnfilteredQueries);
    }

    [Fact]
    public void A_named_all_tenants_read_is_counted_apart()
    {
        var (db, shadow) = Context();
        using (db)
        using (TenantScope.AllTenants("a sweep of every tenant"))
            Compile(db.Brands.Where(x => x.Name != ""));
        var entry = Assert.Single(shadow.Entries);
        Assert.Equal(("Brand", "a sweep of every tenant"), (entry.Entity, entry.AllTenantsReason));
        Assert.Equal((0L, 1L), (shadow.UnfilteredQueries, shadow.NamedAllTenantsQueries));
        Assert.Empty(shadow.UnnamedEntries);
        Assert.Null(TenantScope.AllTenantsReason);
        Assert.Throws<ArgumentException>(() => TenantScope.AllTenants(" "));
    }

    // The shadow's own decision: a known pair is counted but not warned about, an unknown pair is counted and warned once.
    [Fact]
    public void A_known_path_is_counted_without_a_warning_and_an_unknown_one_is_warned_once()
    {
        var logger = new CapturingLogger<TenantFilterShadow>();
        var shadow = new TenantFilterShadow(logger) { IsKnown = (entity, _) => entity == "Brand" };
        var (db, _) = Context(shadow);
        using (db)
        {
            Compile(db.Brands.Where(x => x.Name != "known-probe-1"));
            Compile(db.Brands.Where(x => x.Name != "known-probe-2"));
        }
        Assert.Equal((2L, 0L, 2L), (shadow.KnownUnfilteredQueries, shadow.UnknownUnfilteredQueries, shadow.UnfilteredQueries));
        Assert.Empty(shadow.UnknownEntries);
        Assert.True(Assert.Single(shadow.Entries).Known);
        Assert.DoesNotContain(logger.Lines, x => x.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);

        var (other, _) = Context(shadow);
        using (other)
        {
            Compile(other.Products.Where(x => x.Title != "known-probe-3"));
            Compile(other.Products.Where(x => x.Title != "known-probe-4"));
        }
        Assert.Equal((2L, 2L), (shadow.KnownUnfilteredQueries, shadow.UnknownUnfilteredQueries));
        Assert.Equal("Product", Assert.Single(shadow.UnknownEntries).Entity);
        var warning = Assert.Single(logger.Lines, x => x.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Contains("query on Product was compiled without a TenantId condition, asked by Bridge.QueryCompilationStarting", warning.Message);
        Assert.Equal(0L, shadow.Failures);
    }

    // A query with two unfiltered roots is unknown as soon as one of its pairs is.
    [Fact]
    public void A_query_with_one_unknown_root_is_an_unknown_query()
    {
        var shadow = new TenantFilterShadow { IsKnown = (entity, _) => entity == "Product" };
        var (db, _) = Context(shadow);
        using (db) Compile(from p in db.Products where p.Title != "known-probe-5" join v in db.ProductVariants on p.Id equals v.ProductId select v.Id);
        Assert.Equal((0L, 1L), (shadow.KnownUnfilteredQueries, shadow.UnknownUnfilteredQueries));
        Assert.Equal(["ProductVariant"], shadow.UnknownEntries.Select(x => x.Entity).ToArray());
        Assert.Equal(2, shadow.UnnamedEntries.Count);
    }

    [Fact]
    public void A_named_all_tenants_read_is_neither_known_nor_unknown()
    {
        var shadow = new TenantFilterShadow();
        var (db, _) = Context(shadow);
        using (db)
        using (TenantScope.AllTenants("a sweep of every tenant"))
            Compile(db.Brands.Where(x => x.Name != "known-probe-6"));
        Assert.Equal((0L, 0L, 1L), (shadow.KnownUnfilteredQueries, shadow.UnknownUnfilteredQueries, shadow.NamedAllTenantsQueries));
    }

    [Fact]
    public async Task The_summary_line_gives_known_and_unknown_apart_and_names_the_unknown_pairs()
    {
        var shadow = new TenantFilterShadow { IsKnown = (entity, _) => entity == "Brand" };
        var (db, _) = Context(shadow);
        var logger = new CapturingLogger<TenantFilterShadowStartup>();
        var startup = new TenantFilterShadowStartup(shadow, logger, TimeProvider.System);
        await startup.StopAsync(default);
        using (db)
        {
            Compile(db.Brands.Where(x => x.Name != "known-probe-7"));
            Compile(db.Products.Where(x => x.Title != "known-probe-8"));
        }
        await startup.StopAsync(default);

        var none = logger.Lines[0].Message;
        var line = logger.Lines[1].Message;
        Assert.Contains("0 without a TenantId condition (0 known, 0 unknown)", none);
        Assert.Contains("unknown pairs: none", none);
        Assert.Contains("Tenant filter shadow, at shutdown: 2 query shapes compiled, 2 without a TenantId condition (1 known, 1 unknown), 0 named all-tenants reads, 0 failed;", line);
        Assert.Contains("since start 2 unfiltered shapes (1 known, 1 unknown) in 2 (entity, caller) pairs, 1 of them unknown,", line);
        Assert.EndsWith("unknown pairs: Product@Bridge.QueryCompilationStarting 1", line);
    }

    // Silence must mean "not running", never "saw nothing": with no query compiled at all, the line still comes at least once a heartbeat.
    // Runs on a clock the test moves itself (ManualClock): the tick, the heartbeat and the count of lines no longer depend on how fast the
    // machine is (a loaded CI runner delayed the real 20 ms ticks past the 1.3 s the test used to wait, and it found no line).
    [Fact]
    public async Task The_summary_line_is_written_at_least_once_a_heartbeat_even_when_nothing_changed()
    {
        var clock = new ManualClock();
        var logger = new CapturingLogger<TenantFilterShadowStartup>();
        var startup = new TenantFilterShadowStartup(new TenantFilterShadow(), logger, clock)
        {
            Every = TimeSpan.FromMilliseconds(20),
            Heartbeat = TimeSpan.FromMilliseconds(400),
        };
        await startup.StartAsync(default);
        for (var elapsed = 20; elapsed <= 1300; elapsed += 20)
        {
            await clock.WaitForTimerAsync();   // the loop is asleep again: the tick before this one is fully handled
            clock.Advance(TimeSpan.FromMilliseconds(20));
        }
        await clock.WaitForTimerAsync();
        await startup.StopAsync(default);

        var ticks = logger.Lines.Where(x => x.Message.Contains("last 5 minutes", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, ticks.Count);   // 400, 800 and 1200 ms: one line a heartbeat, none for the 20 ms ticks between
        Assert.All(ticks, x => Assert.Contains("0 query shapes compiled", x.Message));
        Assert.Contains("unknown pairs: none", ticks[0].Message);
    }

    // A clock the test moves by hand: Task.Delay(span, clock) waits on a timer of this clock, and a timer fires only when Advance
    // takes the clock to its time (no package for it: Microsoft.Extensions.TimeProvider.Testing is not a dependency).
    private sealed class ManualClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset now = new(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        private TaskCompletionSource armed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>Waits until a timer is waiting for the clock (the code under test went back to sleep).</summary>
        public async Task WaitForTimerAsync()
        {
            while (true)
            {
                Task signal;
                lock (gate)
                {
                    if (timers.Any(timer => timer.Due is not null)) return;
                    signal = armed.Task;
                }
                await signal.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        public void Advance(TimeSpan by)
        {
            List<ManualTimer> due;
            lock (gate)
            {
                now += by;
                due = timers.Where(timer => timer.Due <= now).ToList();
                foreach (var timer in due) timer.Due = null;
            }
            foreach (var timer in due) timer.Fire();
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    if (!clock.timers.Contains(this)) clock.timers.Add(this);
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                    if (Due is not null) { clock.armed.TrySetResult(); clock.armed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
                }
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose() { lock (clock.gate) { Due = null; clock.timers.Remove(this); } }

            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    // Live 15-17 Dec 2026: the two unknown pairs of the shadow's exit count, IntegrationJob@StockDispatchOrigin.ReadAsync (the worker) and
    // Brand@InventoryService.PreviewStockResendAsync (the API). Both reads now carry the tenant condition themselves, not a known-path entry:
    // the production queries compile with no unfiltered root, while their old shapes (a job by id alone, a brand joined by id alone) still count.
    [Fact]
    public void The_stock_dispatch_job_read_and_the_resend_preview_brand_join_carry_their_tenant_condition()
    {
        var (db, shadow) = Context();
        using (db)
        {
            Compile(StockDispatchOrigin.Job(db, Tenant, Guid.NewGuid()).Select(x => new { x.Priority, x.CreatedAt }));
            Compile(StockResendCard.Query(db, Tenant, [Guid.NewGuid()]));
        }
        Assert.Equal((2L, 2L, 0L), (shadow.QueriesCompiled, shadow.TenantScopedQueries, shadow.UnfilteredQueries));
        Assert.Empty(shadow.Entries);

        var (before, old) = Context();
        using (before)
        {
            var id = Guid.NewGuid();
            Compile(before.IntegrationJobs.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.Priority, x.CreatedAt }));
            var cardIds = new[] { Guid.NewGuid() };
            Compile(from product in before.Products.AsNoTracking()
                    join brand in before.Brands.AsNoTracking() on product.BrandId equals (Guid?)brand.Id into brands
                    from brand in brands.DefaultIfEmpty()
                    where product.TenantId == Tenant && cardIds.Contains(product.Id)
                    select new { product.Id, BrandName = brand == null ? null : brand.Name });
        }
        Assert.Equal(["Brand", "IntegrationJob"], old.Entries.Select(x => x.Entity).Order(StringComparer.Ordinal).ToArray());
    }

    // Live 19 Dec 2026: the worker's unknown pair PlatformConnection@JobFailureAlerts.RaiseAsync, the alert pass's store read by id alone (it runs
    // only when a new alert names a store, so the shadow saw it rarely). The read now carries the alerts' tenants (JobFailureAlerts.Connections):
    // the production query compiles with no unfiltered root, while its old shape still counts.
    [Fact]
    public void The_job_failure_alerts_store_read_carries_its_tenant_condition()
    {
        var (db, shadow) = Context();
        using (db) Compile(JobFailureAlerts.Connections(db, [Tenant], [Guid.NewGuid()]).Select(x => new { x.Id, x.TenantId, x.PlatformCode, x.DisplayName }));
        Assert.Equal((1L, 1L, 0L), (shadow.QueriesCompiled, shadow.TenantScopedQueries, shadow.UnfilteredQueries));
        Assert.Empty(shadow.Entries);

        var (before, old) = Context();
        using (before)
        {
            var connectionIds = new[] { Guid.NewGuid() };
            Compile(before.PlatformConnections.AsNoTracking().Where(x => connectionIds.Contains(x.Id)).Select(x => new { x.Id, x.TenantId, x.PlatformCode, x.DisplayName }));
        }
        Assert.Equal("PlatformConnection", Assert.Single(old.Entries).Entity);
        // Fixed by the condition, not by a known-path entry.
        Assert.False(TenantFilterShadowKnownPaths.Contains("PlatformConnection", "JobFailureAlerts.RaiseAsync"));
    }

    // ARC-011 (20 Dec 2026): the rarely run reads and writes a scan found without a tenant condition (each would have restarted the shadow's
    // clean window the day it ran, and read empty with the tenant filter on). Each now names its tenant through the query below, which is the
    // one its path runs: compiled, it has no root without a TenantId condition. One case per path, so dropping one condition turns its case red.
    private static readonly Guid Id = Guid.NewGuid();

    private static readonly Dictionary<string, Func<AppDbContext, string>> TenantConditionPaths = new(StringComparer.Ordinal)
    {
        // JobLeaseService.HeartbeatAsync / ReleaseAsync / ParkForQuotaAsync / MarkShutdownHandoverAsync and InlineJobRunner.CancelQueuedAsync.
        ["lease-job"] = db => MarketplaceHub.Infrastructure.Jobs.JobStateMachine.JobOf(db, Tenant, Id).ToQueryString(),
        ["lease-attempt"] = db => JobLeaseService.AttemptOf(db, Tenant, Id, 1).AsNoTracking().ToQueryString(),
        // IdempotencyMiddleware.SettleExpiredRecordAsync (the expired record's delete and its recovery state).
        ["idempotency-record"] = db => MarketplaceHub.Api.Catalog.IdempotencyMiddleware.RecordOf(db.ApiIdempotencyRecords, Tenant, Id).Where(x => x.State == "COMPLETED").ToQueryString(),
        // ClaudeService.MarkFailedAsync.
        ["ai-usage-log"] = db => MarketplaceHub.Infrastructure.Ai.ClaudeService.UsageLogOf(db, Tenant, Id).ToQueryString(),
        // JobDetailReader.WithSentItemsAsync: the delivery states' packages, the inner side of a left join.
        ["job-detail-packages"] = db => (from state in db.MarketplaceDeliveryStates.AsNoTracking()
                                         join package in JobDetailReader.PackagesOf(db, Tenant) on state.PackageId equals package.Id into packages
                                         from package in packages.DefaultIfEmpty()
                                         where state.TenantId == Tenant
                                         select new { state.Id, Package = package == null ? null : package.ExternalPackageId }).ToQueryString(),
        // ProductTransferService's apply (ProductTransferApplyRun.CheckModelFieldsAsync and CheckDesiAsync): the cards' models.
        ["transfer-models"] = db => (from product in db.Products.AsNoTracking()
                                     join model in TenantOwnedRows.Models(db, Tenant) on product.FamilyId equals model.Id into models
                                     from model in models.DefaultIfEmpty()
                                     where product.TenantId == Tenant
                                     select new { product.Id, Code = model == null ? null : model.ModelCode }).ToQueryString(),
        // ImportService.DecideAsync: the session's decisions and, inside, its candidates.
        ["import-decisions"] = db => MarketplaceHub.Infrastructure.Imports.ImportService.SessionDecisions(db, Tenant, Id).ToQueryString(),
        // ProductJobService.ReplacePlaceholderProductLink.
        ["placeholder-product-link"] = db => TenantOwnedRows.ProductLink(db, Tenant, Id).ToQueryString(),
        // SeenMarks (JobAcknowledgements.StreakSeenAsync and every open-failure count): the job's mark, correlated by its tenant too.
        ["seen-mark"] = db => db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == Tenant)
            .Select(SeenMarks.Expand((IntegrationJob job) => new { job.Status, Seen = SeenMarks.JobSeen(db, job) })).ToQueryString(),
        ["seen-mark-at"] = db => db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == Tenant)
            .Select(SeenMarks.Expand((IntegrationJob job) => new { job.Id, Seen = SeenMarks.JobSeenAt(db, job) })).ToQueryString(),
        ["unseen-jobs"] = db => db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == Tenant).Where(SeenMarks.JobUnseen(db)).Select(x => x.Id).ToQueryString(),
    };

    public static TheoryData<string> TenantConditionPathNames => [.. TenantConditionPaths.Keys];

    [Theory]
    [MemberData(nameof(TenantConditionPathNames))]
    public void A_rarely_run_path_carries_its_tenant_condition(string path)
    {
        var (db, shadow) = Context();
        using (db) _ = TenantConditionPaths[path](db);
        Assert.Equal((1L, 1L), (shadow.QueriesCompiled, shadow.TenantScopedQueries));
        Assert.Empty(shadow.Entries);
        Assert.Equal(0L, shadow.Failures);
    }

    // The same scan's reads that come before any tenant (no condition to give): each is a named path of the list and marks its query
    // (TenantQueryFilterArchitectureTests holds the marks), so the shadow counts it as known and the filter lets it through.
    [Fact]
    public void The_reads_before_any_tenant_are_named_paths()
    {
        foreach (var (entity, caller) in new[] { ("AuditLog", "AuthEndpoints.ChangePasswordAsync"), ("AuditLog", "AuthEndpoints.MfaChallengeAsync"),
                     ("BootstrapState", "BootstrapService.RunAsync"), ("PlatformConnection", "EfaturamConnectionTest.FindAsync") })
            Assert.Equal(TenantFilterShadowKnownPaths.BeforeTenant, TenantFilterShadowKnownPaths.Paths[TenantFilterShadowKnownPaths.Key(entity, caller)].Category);
    }

    [Fact]
    public void The_production_list_names_the_paths_the_live_log_showed_and_is_one_frozen_table()
    {
        Assert.IsAssignableFrom<System.Collections.Frozen.FrozenDictionary<string, (string Category, string Reason)>>(TenantFilterShadowKnownPaths.Paths);
        Assert.True(TenantFilterShadowKnownPaths.Contains("Product", "ProductModelLinks.DeleteModelsWithoutCardsAsync"));
        Assert.True(TenantFilterShadowKnownPaths.Contains("IntegrationJob", "MarketplaceJobProcessor.ProcessAsync"));
        Assert.True(TenantFilterShadowKnownPaths.Contains("IntegrationJobAcknowledgement", "DashboardReadService.OpenFailureCountsAsync"));
        Assert.False(TenantFilterShadowKnownPaths.Contains("Product", "ProductModelLinks.SomethingNew"));
        Assert.False(TenantFilterShadowKnownPaths.Contains("Order", "ProductModelLinks.DeleteModelsWithoutCardsAsync"));
    }

    [Fact]
    public void The_shadow_never_changes_a_query_and_never_throws()
    {
        var (db, shadow) = Context();
        using (db)
        {
            var plain = db.Products.Where(x => x.TenantId == Tenant).ToQueryString();
            using var other = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ModelOnly).Options);
            Assert.Equal(other.Products.Where(x => x.TenantId == Tenant).ToQueryString(), plain);
        }
        Assert.Equal(0L, shadow.Failures);
    }

    private static class Probe
    {
        public static async Task<int> RunAsync()
        {
            await Task.Yield();
            Func<int> lambda = () => 1;
            return lambda();
        }

        // An async lambda inside an async method, capturing (a closure class) and not (the shared "<>c" class), as
        // SerializableWriteRetry.RunAsync(db, async token => …) is written.
        public static async Task<int> RunNestedAsync(int seed)
        {
            Func<Task<int>> capturing = async () => { await Task.Yield(); return seed; };
            Func<Task<int>> plain = async () => { await Task.Yield(); return 1; };
            return await capturing() + await plain();
        }
    }

    [Fact]
    public void The_calling_method_is_named_by_its_own_name_not_the_compilers()
    {
        const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly;
        var stateMachine = typeof(Probe).GetNestedTypes(System.Reflection.BindingFlags.NonPublic).Single(x => x.Name.StartsWith("<RunAsync>", StringComparison.Ordinal));
        Assert.Equal("Probe.RunAsync", TenantFilterShadow.Label(stateMachine.GetMethod("MoveNext", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!));
        Assert.Equal("Probe.RunAsync", TenantFilterShadow.Label(typeof(Probe).GetMethod(nameof(Probe.RunAsync))!));

        // 11 Dec 2026: the state machine of an async lambda ("<<RunNestedAsync>b__0>d") was named "Probe.<RunNestedAsync".
        static IEnumerable<Type> Nested(Type type) => type.GetNestedTypes(System.Reflection.BindingFlags.NonPublic).SelectMany(x => Nested(x).Prepend(x));
        var lambdaMoves = Nested(typeof(Probe)).Where(x => x.Name.Contains("<RunNestedAsync>b__", StringComparison.Ordinal))
            .Select(x => x.GetMethod("MoveNext", All)).OfType<System.Reflection.MethodInfo>().ToList();
        Assert.Equal(2, lambdaMoves.Count);
        Assert.All(lambdaMoves, move => Assert.Equal("Probe.RunNestedAsync", TenantFilterShadow.Label(move)));
    }

    [Fact]
    public void The_shadow_is_registered_by_default_and_not_at_all_when_switched_off()
    {
        static int Interceptors(string? enabled)
        {
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:AppDb"] = "Host=localhost;Port=5432;Database=x;Username=x;Password=x",
                ["Security:CredentialKey"] = Convert.ToBase64String(new byte[32]),
                ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            };
            if (enabled is not null) settings[TenantFilterShadow.SwitchKey] = enabled;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            MarketplaceHub.Infrastructure.DependencyInjection.AddMarketplaceInfrastructure(services, configuration);
            using var provider = services.BuildServiceProvider();
            var options = provider.GetRequiredService<DbContextOptions<AppDbContext>>();
            return options.Extensions.OfType<CoreOptionsExtension>().Sum(x => x.Interceptors?.Count(i => i is TenantFilterShadow) ?? 0);
        }

        Assert.Equal(1, Interceptors(null));
        Assert.Equal(1, Interceptors("true"));
        Assert.Equal(0, Interceptors("false"));
    }

    // The class-end check: an unknown path fails once, names the test that was running when it was first seen, and does not fail the
    // classes that end after it (the old check looked at the cumulative shadow and failed every later class for one path).
    [Fact]
    public void An_unknown_path_is_reported_once_with_the_test_that_first_saw_it()
    {
        var (db, shadow) = Context();
        // The test assembly's own queries are not judged by the real list, so this audit judges every unnamed entry.
        var audit = new TenantFilterShadowAudit(shadow, s => s.UnnamedEntries);
        // The two queries carry shapes no other test here compiles: EF keeps one query cache for these tests, and a shape another test
        // compiled first is a cache hit that never reaches the shadow (the result would depend on the order the tests run in).
        using (db)
        {
            audit.AssertNoNewUnknownPaths();
            Compile(db.Products.Where(x => x.Title != "audit-probe-1"));
            audit.NoteSeenDuring("Some.Class.The_test_that_ran");
            Compile(db.Brands.Where(x => x.Name != "audit-probe-2"));
            audit.NoteSeenDuring("Some.Class.A_later_test");
        }

        var failure = Assert.ThrowsAny<Exception>(audit.AssertNoNewUnknownPaths);
        Assert.Contains("Product@Bridge.QueryCompilationStarting", failure.Message);
        Assert.Contains("first seen while this test ran: Some.Class.The_test_that_ran", failure.Message);
        Assert.Contains("Brand@Bridge.QueryCompilationStarting", failure.Message);
        Assert.Contains("first seen while this test ran: Some.Class.A_later_test", failure.Message);

        audit.AssertNoNewUnknownPaths();   // the second class to end sees nothing new: one clear error per new path
    }
}
