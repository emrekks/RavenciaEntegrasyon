using System.Data.Common;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using static MarketplaceHub.Application.Tests.IdempotencyTargetKit;

namespace MarketplaceHub.Application.Tests;

// A key belongs to what it was issued for, and a finished request keeps its result whatever became of its answer (B01, B02, B23,
// B25 of the review of 22 Dec 2026): the services that keep a key of their own, and the middleware, on the real schema.
[Collection("postgres-integration")]
public sealed class IdempotencyTargetPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Reused = "IDEMPOTENCY_KEY_REUSED";
    private const string Conflict = "IDEMPOTENCY_KEY_CONFLICT";
    private const string Unknown = "IDEMPOTENCY_RESULT_UNKNOWN";

    private async Task<Tenant> SeedAsync(string code, Action<AppDbContext, Tenant>? rows = null)
    {
        var tenant = Tenant(code);
        await using var db = fixture.CreateContext();
        db.Add(tenant);
        rows?.Invoke(db, tenant);
        await db.SaveChangesAsync();
        return tenant;
    }

    private async Task<(Tenant Tenant, ProductVariant Variant, InventoryItem Item, ProductVariant OtherVariant, InventoryItem OtherItem)> SeedCardsAsync(string code, decimal onHand, decimal otherOnHand)
    {
        var tenant = Tenant(code);
        var (a, b) = (Card(tenant.Id, onHand), Card(tenant.Id, otherOnHand));
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, a.Product, a.Variant, a.Item, b.Product, b.Variant, b.Item);
        await db.SaveChangesAsync();
        return (tenant, a.Variant, a.Item, b.Variant, b.Item);
    }

    private static CursorCodec Codec() => new(new EphemeralDataProtectionProvider(), TimeProvider.System);

    // ---- the manual stock write (B23)

    private static async Task<string> SetStockAsync(AppDbContext db, Guid tenantId, Guid variantId, decimal to, decimal from, string key, string reason = "sayım")
    {
        var service = new InventoryService(db, Codec(), TimeProvider.System, new ConfigurationBuilder().Build());
        var result = await service.SetOnHandAsync(tenantId, UserId, variantId, new StockSetCommand(to, from, reason, "ekran"), key, "b23", CancellationToken.None);
        return result.Error is { } error ? $"{error.Status} {error.Code}" : $"OK {result.Value!.VariantId:N} {result.Value.OnHand:0.##}";
    }

    private static async Task<(decimal OnHand, int Movements)> StockAsync(Guid itemId)
    {
        await using var db = Db();
        return ((await db.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == itemId)).OnHand, await db.StockLedgerEntries.CountAsync(x => x.InventoryItemId == itemId));
    }

    [PostgreSqlFact]
    public async Task AStockKeyAnswersOnlyForItsOwnWrite()
    {
        var (tenant, a, itemA, b, itemB) = await SeedCardsAsync("b23", 5m, 3m);
        async Task<string> Set(ProductVariant variant, decimal to, decimal from, string reason = "sayım") { await using var db = Db(); return await SetStockAsync(db, tenant.Id, variant.Id, to, from, "K1", reason); }

        Assert.Equal($"OK {a.Id:N} 9", await Set(a, 9m, 5m));
        Assert.Equal($"OK {a.Id:N} 9", await Set(a, 9m, 5m));
        Assert.Equal($"409 {Reused}", await Set(b, 7m, 3m));
        Assert.Equal($"409 {Reused}", await Set(b, 9m, 5m));
        Assert.Equal($"409 {Reused}", await Set(a, 12m, 9m));
        Assert.Equal($"409 {Reused}", await Set(a, 9m, 5m, "başka neden"));
        Assert.Equal((9m, 1), await StockAsync(itemA.Id));
        Assert.Equal((3m, 0), await StockAsync(itemB.Id));
    }

    // Both past the key's lookup before either saved: one write, and a clean answer for the other (before: an exception, HTTP 500).
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoStockWritesWithOneKeyAtTheSameMomentWriteOnce(bool sameRequest)
    {
        var (tenant, a, _, b, _) = await SeedCardsAsync("b23c", 5m, 5m);
        var both = new SaveBarrier(context => context.ChangeTracker.Entries<StockLedgerEntry>().Any(x => x.State == EntityState.Added));
        var leftovers = 0;
        var answers = await Task.WhenAll(new[] { a, sameRequest ? a : b }.Select(variant => Task.Run(async () =>
        {
            await using var db = Db(both);
            var answer = await SetStockAsync(db, tenant.Id, variant.Id, 9m, 5m, "K1");
            // A success answers with what the ledger holds: nothing half-written is left for the request's last save.
            if (db.ChangeTracker.HasChanges()) Interlocked.Increment(ref leftovers);
            return answer;
        })));

        Assert.True(both.Met);
        Assert.Equal(0, leftovers);
        if (sameRequest) Assert.All(answers, answer => Assert.Equal($"OK {a.Id:N} 9", answer));
        else Assert.Equal([$"409 {Reused}"], answers.Where(answer => !answer.StartsWith("OK", StringComparison.Ordinal)));
        await using var read = Db();
        Assert.Equal(1, await read.StockLedgerEntries.CountAsync(x => x.TenantId == tenant.Id));
        Assert.Equal(14m, await read.InventoryItems.Where(x => x.TenantId == tenant.Id).SumAsync(x => x.OnHand));
    }

    // ---- a returned line's goods (B25)

    private static MarketplaceSalesService Sales(AppDbContext db) =>
        new(db, Codec(), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), null!, null!, null!, null!, TimeProvider.System);

    private static async Task<string> DisposeAsync(AppDbContext db, Guid tenantId, ReturnRows of, string disposition, string key, decimal quantity = 1m, string reason = "kontrol")
    {
        var result = await Sales(db).ApplyDispositionAsync(tenantId, UserId, of.ClaimId, new(of.LineId, disposition, quantity, reason), key, "b25", CancellationToken.None);
        return result.Error is { } error ? $"{error.Status} {error.Code}" : $"OK {result.Value!.Id:N}";
    }

    private static async Task<(decimal Stock, string Decisions)> GoodsAsync(ReturnRows of)
    {
        await using var db = Db();
        var decisions = await db.ReturnStockDispositions.Where(x => x.ReturnLineId == of.LineId).OrderBy(x => x.CreatedAt).Select(x => x.Disposition).ToListAsync();
        return ((await db.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == of.ItemId)).OnHand, string.Join("+", decisions));
    }

    [PostgreSqlFact]
    public async Task AReturnStockKeyAnswersOnlyForItsOwnDecision()
    {
        ReturnRows a = null!, b = null!, c = null!;
        ProductVariant counted = null!;
        var tenant = await SeedAsync("b25", (db, t) =>
        {
            var connection = Connection(t.Id, "TRENDYOL");
            var card = Card(t.Id, 5m);
            counted = card.Variant;
            db.AddRange(connection, card.Product, card.Variant, card.Item);
            (a, b, c) = (AddReturn(db, t.Id, connection.Id, "A", 1m), AddReturn(db, t.Id, connection.Id, "B", 1m), AddReturn(db, t.Id, connection.Id, "C", 3m));
        });
        async Task<string> Apply(ReturnRows of, string disposition, string key, decimal quantity = 1m, string reason = "kontrol") { await using var db = Db(); return await DisposeAsync(db, tenant.Id, of, disposition, key, quantity, reason); }

        Assert.Equal($"OK {a.ClaimId:N}", await Apply(a, "PASS", "K1"));
        Assert.Equal($"OK {a.ClaimId:N}", await Apply(a, "PASS", "K1"));
        Assert.Equal((1m, "Pass"), await GoodsAsync(a));
        // Another return under A's key: refused, its goods wait for a decision of its own.
        Assert.Equal($"409 {Conflict}", await Apply(b, "PASS", "K1"));
        Assert.Equal((0m, ""), await GoodsAsync(b));
        Assert.Equal($"OK {b.ClaimId:N}", await Apply(b, "PASS", "K2"));
        Assert.Equal((1m, "Pass"), await GoodsAsync(b));
        // Karantina after Stoğa Ekle on one line under one key: refused, never dropped without a word.
        Assert.Equal($"OK {c.ClaimId:N}", await Apply(c, "PASS", "K3"));
        Assert.Equal($"409 {Conflict}", await Apply(c, "QUARANTINE", "K3"));
        Assert.Equal($"409 {Conflict}", await Apply(c, "PASS", "K3", quantity: 2m));
        Assert.Equal($"409 {Conflict}", await Apply(c, "PASS", "K3", reason: "başka neden"));
        Assert.Equal((1m, "Pass"), await GoodsAsync(c));
        Assert.Equal($"OK {c.ClaimId:N}", await Apply(c, "QUARANTINE", "K4"));
        Assert.Equal((1m, "Pass+Quarantine"), await GoodsAsync(c));
        // The restock's ledger row carries the same key: one a manual stock write holds is refused too, not an exception.
        await using (var db = Db()) Assert.StartsWith("OK", await SetStockAsync(db, tenant.Id, counted.Id, 9m, 5m, "K5"), StringComparison.Ordinal);
        Assert.Equal($"409 {Conflict}", await Apply(c, "PASS", "K5"));
        Assert.Equal((1m, "Pass+Quarantine"), await GoodsAsync(c));
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoReturnStockDecisionsWithOneKeyAtTheSameMomentApplyOnce(bool sameRequest)
    {
        ReturnRows a = null!, b = null!;
        var tenant = await SeedAsync("b25c", (db, t) =>
        {
            var connection = Connection(t.Id, "TRENDYOL");
            db.Add(connection);
            (a, b) = (AddReturn(db, t.Id, connection.Id, "A", 2m), AddReturn(db, t.Id, connection.Id, "B", 2m));
        });
        // Two decisions of one line wait for each other at the line's lock; two lines meet at the save.
        var both = new SaveBarrier(context => !sameRequest && context.ChangeTracker.Entries<ReturnStockDisposition>().Any(x => x.State == EntityState.Added));
        var leftovers = 0;
        var answers = await Task.WhenAll(new[] { a, sameRequest ? a : b }.Select(of => Task.Run(async () =>
        {
            await using var db = Db(both);
            var answer = await DisposeAsync(db, tenant.Id, of, "PASS", "K1");
            if (db.ChangeTracker.HasChanges()) Interlocked.Increment(ref leftovers);
            return answer;
        })));

        Assert.Equal(!sameRequest, both.Met);
        Assert.Equal(0, leftovers);
        if (sameRequest) Assert.All(answers, answer => Assert.Equal($"OK {a.ClaimId:N}", answer));
        else Assert.Equal([$"409 {Conflict}"], answers.Where(answer => !answer.StartsWith("OK", StringComparison.Ordinal)));
        await using var read = Db();
        Assert.Equal(1, await read.StockLedgerEntries.CountAsync(x => x.TenantId == tenant.Id));
        Assert.Equal(1, await read.ReturnStockDispositions.CountAsync(x => x.TenantId == tenant.Id));
    }

    // ---- the middleware (B01, B02)

    // Not a MemoryStream: MemoryStream.CopyToAsync writes synchronously into another MemoryStream and would pass by this.
    private sealed class BrokenPipe : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("bağlantı koptu");
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new IOException("bağlantı koptu");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("bağlantı koptu");
    }

    // The endpoint behind the real WithServerBudget filter.
    private static RequestDelegate Budgeted(ServiceProvider provider, Func<HttpContext, IResult> handler)
    {
        var builder = new RouteEndpointBuilder(null, RoutePatternFactory.Parse("/anahtar/butce"), 0);
        builder.FilterFactories.Add((_, next) => context => InlineExecutionBudget.FilterAsync(context, next));
        return RequestDelegateFactory.Create((HttpContext http) => handler(http), new RequestDelegateFactoryOptions { ServiceProvider = provider, EndpointBuilder = builder }).RequestDelegate;
    }

    [PostgreSqlTheory]
    [InlineData("the client stays", false)]
    [InlineData("the connection breaks while the answer is sent", false)]
    [InlineData("the client leaves after the work", false)]
    [InlineData("the client leaves before the work ends", false)]
    [InlineData("the connection breaks while the answer is sent", true)]
    [InlineData("the client leaves after the work", true)]
    [InlineData("the client leaves before the work ends", true)]
    public async Task AFinishedRequestIsRecordedWithItsAnswerWhateverBecameOfItsClient(string story, bool budgeted)
    {
        var tenant = await SeedAsync("b02");
        const string path = "/api/v1/anahtar/teslim";
        using var client = new CancellationTokenSource();
        await using var provider = new ServiceCollection().AddLogging().BuildServiceProvider();
        var runs = 0;
        var cutShort = false;
        IResult Work(HttpContext http)
        {
            runs++;
            if (story.EndsWith("before the work ends", StringComparison.Ordinal)) client.Cancel();
            cutShort = http.RequestAborted.IsCancellationRequested;
            return Results.Ok(new { done = true, count = 40 });
        }
        var endpoint = budgeted ? Budgeted(provider, Work) : async http =>
        {
            http.RequestServices = provider;
            await Work(http).ExecuteAsync(http);
        };
        RequestDelegate next = async http =>
        {
            await endpoint(http);
            if (story.EndsWith("after the work", StringComparison.Ordinal)) client.Cancel();
        };

        await using (var db = Db())
            await SendAsync(db, tenant.Id, path, "K", next, response: story.Contains("breaks", StringComparison.Ordinal) ? new BrokenPipe() : null, aborted: client.Token);

        Assert.False(cutShort, "the work saw its client leave");
        Assert.Equal(("COMPLETED", 200, true), await RecordAsync(tenant.Id, path));
        await using (var db = Db())
        {
            var again = await SendAsync(db, tenant.Id, path, "K", next);
            Assert.Equal((200, """{"done":true,"count":40}""", null), (again.Status, again.Body, again.Thrown));
        }
        Assert.Equal(1, runs);
    }

    // Work that failed on its way stays unknown: its key neither runs it again nor answers success.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkThatDidNotFinishStaysUnknown(bool throws)
    {
        var tenant = await SeedAsync("b02u");
        const string path = "/api/v1/anahtar/yarim";
        var runs = 0;
        RequestDelegate next = http => { runs++; http.Response.StatusCode = 502; return throws ? throw new InvalidOperationException("yarıda kaldı") : Task.CompletedTask; };
        await using (var db = Db()) await SendAsync(db, tenant.Id, path, "K", next);
        Assert.Equal(("UNKNOWN", null, false), await RecordAsync(tenant.Id, path));
        await using (var db = Db()) Assert.Equal((409, Unknown), await SendAsync(db, tenant.Id, path, "K", next) is var again ? (again.Status, again.Code) : default);
        Assert.Equal(1, runs);
    }

    // The database went away while the record of a failed request was written: EF wraps such a failure in an InvalidOperationException,
    // which must not take the place of the endpoint's own answer or error. The record keeps its lease and is settled later; the
    // failure is logged, a misused context (ObjectDisposedException) included.
    [PostgreSqlTheory]
    [InlineData("answers 502", false)]
    [InlineData("throws", false)]
    [InlineData("throws", true)]
    [InlineData("unreadable body", false)]
    [InlineData("unreadable body", true)]
    public async Task ARecordThatCannotBeWrittenDoesNotHideTheEndpointsOwnError(string story, bool contextMisused)
    {
        var log = new WarningLog();
        var tenant = await SeedAsync("b02k");
        const string path = "/api/v1/anahtar/kopuk";
        RequestDelegate next = http =>
        {
            if (story == "throws") throw new NotSupportedException("uç nokta");
            if (story == "unreadable body") throw new BadHttpRequestException("gövde");
            http.Response.StatusCode = 502;
            return Task.CompletedTask;
        };
        await using (var db = Db(new RecordSettleBreaker(contextMisused ? new ObjectDisposedException("context") : new NpgsqlException("bağlantı koptu", new TimeoutException()))))
        {
            var answer = await SendAsync(db, tenant.Id, path, "K", next, logger: log);
            Assert.Equal(story switch { "throws" => nameof(NotSupportedException), "unreadable body" => nameof(BadHttpRequestException), _ => null }, answer.Thrown);
            if (answer.Thrown is null) Assert.Equal(502, answer.Status);
        }
        Assert.Equal(("IN_PROGRESS", null, false), await RecordAsync(tenant.Id, path));
        Assert.Equal(contextMisused ? nameof(ObjectDisposedException) : nameof(InvalidOperationException), Assert.Single(log.Warnings));
    }

    private sealed class WarningLog : ILogger<IdempotencyMiddleware>
    {
        public List<string?> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(exception?.GetType().Name);
        }
    }

    private sealed class RecordSettleBreaker(Exception failure) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("api_idempotency_records", StringComparison.Ordinal) ? throw failure : ValueTask.FromResult(result);
    }

    // The size chart's Vazgeç: an endpoint whose user may call the work off reads the client's own token.
    [PostgreSqlFact]
    public async Task AnEndpointMayStillReadThatItsClientLeft()
    {
        var tenant = await SeedAsync("b02v");
        const string path = "/api/v1/anahtar/vazgec";
        using var client = new CancellationTokenSource();
        RequestDelegate next = http =>
        {
            client.Cancel();
            Assert.False(http.RequestAborted.IsCancellationRequested);
            IdempotencyMiddleware.ClientAborted(http).ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        await using (var db = Db()) Assert.Equal(nameof(OperationCanceledException), (await SendAsync(db, tenant.Id, path, "K", next, aborted: client.Token)).Thrown);
        Assert.Equal(("UNKNOWN", null, false), await RecordAsync(tenant.Id, path));
    }

    // The work outlives its client, not the server: a deploy cuts it off ShutdownGrace after the API began to stop, and work nobody waits
    // for ends with what is left of the key's lease, not a new one. Its record is then unknown, and a client still there is told so.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkThatOutlivesItsBoundIsCutOffAndLeftUnknown(bool deploy)
    {
        var tenant = await SeedAsync("b02d");
        const string path = "/api/v1/anahtar/kapanis";
        using var client = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var time = new SteppedTime();
        // Four minutes into the work the API begins to stop, or the client leaves.
        var ran = TimeSpan.FromMinutes(4);
        var bound = deploy ? IdempotencyMiddleware.ShutdownGrace : IdempotencyMiddleware.InProgressLease - ran;
        Assert.True(IdempotencyMiddleware.ShutdownGrace < TimeSpan.FromSeconds(40), "the record must be settled before HostOptions.ShutdownTimeout ends");
        var stillRunning = false;
        RequestDelegate next = http =>
        {
            time.Advance(ran);
            (deploy ? stopping : client).Cancel();
            time.Advance(bound - TimeSpan.FromSeconds(1));
            stillRunning = !http.RequestAborted.IsCancellationRequested;
            time.Advance(TimeSpan.FromSeconds(1));
            http.RequestAborted.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        await using (var db = Db())
        {
            var answer = await SendAsync(db, tenant.Id, path, "K", next, aborted: client.Token, lifetime: new Lifetime(stopping.Token), time: time);
            Assert.True(stillRunning, "the work was cut off before its time");
            Assert.Equal(deploy ? (503, "INLINE_BUDGET_EXHAUSTED", null) : (200, null, nameof(OperationCanceledException)), (answer.Status, answer.Code, answer.Thrown));
        }
        Assert.Equal(("UNKNOWN", null, false), await RecordAsync(tenant.Id, path));
    }

    // A clock moved by hand whose timers fire on the way.
    private sealed class SteppedTime : TimeProvider
    {
        private readonly List<Step> timers = [];
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Step(this, () => callback(state));
            timer.Change(dueTime, period);
            timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            now += by;
            foreach (var timer in timers.ToList()) timer.FireIfDue();
        }

        private sealed class Step(SteppedTime clock, Action fire) : ITimer
        {
            private DateTimeOffset? due;
            public bool Change(TimeSpan dueTime, TimeSpan period) { due = dueTime < TimeSpan.Zero ? null : clock.now + dueTime; return true; }
            public void FireIfDue() { if (due <= clock.now) { due = null; fire(); } }
            public void Dispose() => due = null;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    // B01: a service that clears the change tracker on its way (InvoiceInlineRunner, the bulk runs) does not take the record along;
    // what it left to save is still written, and a refusal's leftovers are not.
    [PostgreSqlTheory]
    [InlineData(200)]
    [InlineData(422)]
    public async Task AServiceThatClearsTheChangeTrackerDoesNotLoseTheRecord(int status)
    {
        var (tenant, card, _, _, _) = await SeedCardsAsync("b01", 1m, 1m);
        const string path = "/api/v1/anahtar/temizle";
        var runs = 0;
        async Task<Answer> Send()
        {
            await using var db = Db();
            return await SendAsync(db, tenant.Id, path, "K", async http =>
            {
                runs++;
                db.ChangeTracker.Clear();
                (await db.Products.SingleAsync(x => x.Id == card.ProductId)).Title = "Yeni ad";
                await Results.Json(new { ok = status == 200 }, statusCode: status).ExecuteAsync(WithServices(http));
            });
        }

        var first = await Send();
        Assert.Equal(("COMPLETED", status, true), await RecordAsync(tenant.Id, path));
        var again = await Send();
        Assert.Equal((status, first.Body, 1), (again.Status, again.Body, runs));
        await using var read = Db();
        Assert.Equal(status == 200, (await read.Products.AsNoTracking().SingleAsync(x => x.Id == card.ProductId)).Title == "Yeni ad");
    }

    private static HttpContext WithServices(HttpContext http)
    {
        http.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        return http;
    }

    [PostgreSqlFact]
    public async Task AKeyOfOnePathIsRefusedOnAnother()
    {
        var tenant = await SeedAsync("b23p");
        var ran = new List<string>();
        RequestDelegate next = http => { ran.Add(http.Request.Path); return Results.Ok(new { path = http.Request.Path.Value }).ExecuteAsync(WithServices(http)); };
        async Task<(int, string?)> Send(string path, string key) { await using var db = Db(); var answer = await SendAsync(db, tenant.Id, path, key, next); return (answer.Status, answer.Code); }

        Assert.Equal((200, null), await Send("/api/v1/anahtar/a", "K1"));
        Assert.Equal((409, Reused), await Send("/api/v1/anahtar/b", "K1"));
        Assert.Equal((200, null), await Send("/api/v1/anahtar/b", "K2"));
        Assert.Equal((200, null), await Send("/api/v1/anahtar/a", "K1"));
        Assert.Equal(["/api/v1/anahtar/a", "/api/v1/anahtar/b"], ran);
        // The key's day is over: it is free again.
        await using (var db = Db()) await db.ApiIdempotencyRecords.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal((200, null), await Send("/api/v1/anahtar/c", "K1"));
    }

    // An answer that is not kept (a file, a body over the limit) is told as finished, never replayed as an empty success.
    [PostgreSqlFact]
    public async Task AFileAnswerIsNotReplayedAsAnEmptySuccess()
    {
        var tenant = await SeedAsync("b02f");
        const string path = "/api/v1/anahtar/dosya";
        var runs = 0;
        RequestDelegate next = http => { runs++; return Results.File([1, 2, 3], "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "a.xlsx").ExecuteAsync(WithServices(http)); };
        await using (var db = Db()) Assert.Equal(200, (await SendAsync(db, tenant.Id, path, "K", next)).Status);
        await using (var db = Db()) Assert.Equal((409, "IDEMPOTENCY_RESPONSE_NOT_KEPT"), await SendAsync(db, tenant.Id, path, "K", next) is var again ? (again.Status, again.Code) : default);
        Assert.Equal(1, runs);
    }

    // A refusal whose body was not kept (no JSON) finished nothing: it must not be told as done.
    [PostgreSqlFact]
    public async Task ARefusalWithoutItsBodyIsNotToldAsDone()
    {
        var tenant = await SeedAsync("b02r");
        const string path = "/api/v1/anahtar/ret";
        RequestDelegate next = http => { http.Response.StatusCode = 415; http.Response.ContentType = "text/html"; return http.Response.WriteAsync("<p>ret</p>"); };
        await using (var db = Db()) Assert.Equal(415, (await SendAsync(db, tenant.Id, path, "K", next)).Status);
        await using (var db = Db()) Assert.Equal((409, "IDEMPOTENCY_REFUSAL_NOT_KEPT"), await SendAsync(db, tenant.Id, path, "K", next) is var again ? (again.Status, again.Code) : default);
    }

    // Rows written before 22 Dec 2026: an unknown one stays unknown (its result was never kept), a finished one is replayed.
    [PostgreSqlTheory]
    [InlineData("UNKNOWN", 409, Unknown)]
    [InlineData("IN_PROGRESS", 409, "IDEMPOTENCY_IN_PROGRESS")]
    [InlineData("COMPLETED", 200, null)]
    public async Task ARecordFromBeforeTheFixAnswersAsItDid(string state, int status, string? code)
    {
        var tenant = await SeedAsync("eski");
        const string path = "/api/v1/anahtar/eski";
        var runs = 0;
        RequestDelegate next = http => { runs++; return Results.Ok(new { ok = true }).ExecuteAsync(WithServices(http)); };
        await using (var db = Db()) await SendAsync(db, tenant.Id, path, "K", next);
        if (state != "COMPLETED")
            await using (var db = Db())
                await db.ApiIdempotencyRecords.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, state)
                    .SetProperty(x => x.ResponseStatus, (int?)null).SetProperty(x => x.ResponseBody, (string?)null).SetProperty(x => x.ResponseContentType, (string?)null));
        await using (var db = Db())
        {
            var again = await SendAsync(db, tenant.Id, path, "K", next);
            Assert.Equal((status, code), (again.Status, again.Code));
        }
        Assert.Equal(1, runs);
        Assert.Equal(state, (await RecordAsync(tenant.Id, path)).State);
    }
}
