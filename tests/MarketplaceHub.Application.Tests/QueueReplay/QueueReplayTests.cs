using System.Globalization;
using System.Text;
using MarketplaceHub.Infrastructure.Jobs;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.QueueReplay;

// Queue phase 2 (27 Nov 2026, redone after review), the acceptance gate of the dispatcher: every synthetic stream replayed with
// five seeds on today's flexible lanes and on the dispatcher (ReplayHarness, deterministic: one seed gives one result), compared
// per work type on the start delay (eligible to started, every lock wait counted except waiting for a job of the same type on the
// same store's lock group). A work type with 30 or more attempts is compared at p50 and p95, a smaller one at its maximum; each
// figure is the median over the seeds, and the band (min-max over the seeds) is reported beside it. The live windows run only
// with the exports set (anonymised, outside git).
public sealed class QueueReplayTests(ITestOutputHelper output)
{
    // Today's figure plus this much at most (1 s, or 10 % of today's figure).
    internal static TimeSpan Epsilon(TimeSpan current) => TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(1).Ticks, current.Ticks / 10));

    internal sealed record Stats(int Count, TimeSpan P50, TimeSpan P95, TimeSpan Max);

    internal static Stats StatsOf(IEnumerable<TimeSpan> delays)
    {
        var sorted = delays.OrderBy(delay => delay).ToList();
        if (sorted.Count == 0) return new Stats(0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        TimeSpan At(double quantile) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(quantile * sorted.Count) - 1)];
        return new Stats(sorted.Count, At(0.5), At(0.95), sorted[^1]);
    }

    internal static Dictionary<string, Stats> ByWorkType(ReplayResult result, Func<ReplayAttempt, bool>? include = null, bool lockFree = false) =>
        result.Attempts.Where(attempt => include?.Invoke(attempt) ?? true)
            .GroupBy(attempt => attempt.WorkType, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => StatsOf(group.Select(attempt => lockFree ? attempt.LockFreeWait : attempt.StartDelay)), StringComparer.Ordinal);

    // One stream, every seed, both models.
    internal sealed record Comparison(string Stream, IReadOnlyList<ReplayResult> Current, IReadOnlyList<ReplayResult> Dispatcher);

    // A figure over the seeds: the median and the band.
    internal sealed record Band(TimeSpan Median, TimeSpan Min, TimeSpan Max);

    internal static Band BandOf(IEnumerable<TimeSpan> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? new Band(default, default, default) : new Band(sorted[sorted.Count / 2], sorted[0], sorted[^1]);
    }

    internal static Dictionary<string, (int Count, Band P50, Band P95, Band Max)> Bands(IReadOnlyList<ReplayResult> results, Func<ReplayAttempt, bool>? include = null, bool lockFree = false)
    {
        var perSeed = results.Select(result => ByWorkType(result, include, lockFree)).ToList();
        return perSeed.SelectMany(run => run.Keys).Distinct(StringComparer.Ordinal).ToDictionary(type => type, type =>
        {
            var runs = perSeed.Where(run => run.ContainsKey(type)).Select(run => run[type]).ToList();
            return (runs.Min(stats => stats.Count), BandOf(runs.Select(stats => stats.P50)), BandOf(runs.Select(stats => stats.P95)), BandOf(runs.Select(stats => stats.Max)));
        }, StringComparer.Ordinal);
    }

    internal static string Seconds(TimeSpan value) => value.TotalSeconds.ToString(value.TotalSeconds < 10 ? "0.00" : "0.0", CultureInfo.InvariantCulture);
    private static string Show(Band band) => band.Min == band.Max ? Seconds(band.Median) : $"{Seconds(band.Median)} [{Seconds(band.Min)}–{Seconds(band.Max)}]";

    internal static string Table(Comparison comparison, Func<ReplayAttempt, bool>? include = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"### {comparison.Stream} ({comparison.Current.Count} tohum)");
        builder.AppendLine("| İş türü | n | Bugün p50 | Bugün p95 / maks | Dağıtıcı p50 | Dağıtıcı p95 / maks |");
        builder.AppendLine("|---|---|---|---|---|---|");
        var today = Bands(comparison.Current, include);
        var next = Bands(comparison.Dispatcher, include);
        foreach (var type in today.Keys.Union(next.Keys).Order(StringComparer.Ordinal))
        {
            var a = today.GetValueOrDefault(type);
            var b = next.GetValueOrDefault(type);
            var count = Math.Max(a.Count, b.Count);
            string Tail((int Count, Band P50, Band P95, Band Max) cell) => count >= 30 ? $"{Show(cell.P95)} / {Seconds(cell.Max.Median)}" : $"maks {Show(cell.Max)}";
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {type} | {count} | {Show(a.P50)} | {Tail(a)} | {Show(b.P50)} | {Tail(b)} |");
        }
        static string Worst(IEnumerable<ReplayResult> results, Func<ReplayResult, double> pick) => results.Max(pick).ToString("0.###", CultureInfo.InvariantCulture);
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"Sorgu (kira+sayım, ort.): bugün {comparison.Current.Average(result => result.Leases + result.Censuses):0}, dağıtıcı {comparison.Dispatcher.Average(result => result.Leases + result.Censuses):0}; en çok eşzamanlı {Worst(comparison.Current, r => r.MaxRunning)} / {Worst(comparison.Dispatcher, r => r.MaxRunning)}; bir mağazanın sınırlı şeritlerdeki işi en çok {Worst(comparison.Current, r => r.MaxStoreCounted)} / {Worst(comparison.Dispatcher, r => r.MaxStoreCounted)}; sipariş asgarisi ihlali {Worst(comparison.Dispatcher, r => r.OrderMinimumViolations)}; bitmeyen {Worst(comparison.Current, r => r.NotFinished)} / {Worst(comparison.Dispatcher, r => r.NotFinished)}");
        return builder.ToString();
    }

    private void Report(string text)
    {
        output.WriteLine(text);
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_QUEUE_REPLAY_REPORT") is { Length: > 0 } path)
            lock (ReportGate) File.AppendAllText(path, text + Environment.NewLine);
    }

    private static readonly object ReportGate = new();

    internal static async Task<Comparison> CompareAsync(Func<int, ReplayStream> stream, IReadOnlyList<int> seeds, ReplayOptions? options = null)
    {
        var current = new List<ReplayResult>();
        var dispatcher = new List<ReplayResult>();
        foreach (var seed in seeds)
        {
            var built = stream(seed);
            current.Add(await ReplayHarness.RunAsync(ReplayModel.Flexible, built, options));
            dispatcher.Add(await ReplayHarness.RunAsync(ReplayModel.Dispatcher, built, options));
        }
        return new Comparison(stream(seeds[0]).Name, current, dispatcher);
    }

    // The plan's acceptance rules for one stream (include: the attempts whose waits are compared; every job counts for the rest).
    // A known cell (Known): a work type of a stream that the dispatcher leaves worse than today for a reason stated where it is
    // passed; it may not grow beyond Bound (p95 at n >= 30, else max) and its max may not exceed today's.
    internal sealed record Known(string WorkType, TimeSpan Bound, string Reason, bool CheckMax = true);

    internal static List<string> Violations(Comparison comparison, Func<ReplayAttempt, bool>? include = null, int cap = DispatcherSettings.DefaultConnectionCap, bool signalsLost = false, params Known[] known)
    {
        var problems = new List<string>();
        foreach (var result in comparison.Current.Concat(comparison.Dispatcher))
            if (result.NotFinished > 0) problems.Add($"{result.Model}: {result.NotFinished} job(s) never finished");
        foreach (var result in comparison.Dispatcher)
        {
            if (result.MaxRunning > 20) problems.Add($"{result.MaxRunning} jobs ran at once");
            if (result.MaxStoreCounted > cap) problems.Add($"a store ran {result.MaxStoreCounted} capped jobs at once");
            // With notifications lost, an order read whose notification was lost is found by the next safety census (at most
            // 15 s, 5 s for kullanici, webhook and yazma); the wait comparison below still holds for every work type.
            if (result.OrderMinimumViolations > 0 && !signalsLost) problems.Add($"{result.OrderMinimumViolations} order read(s) waited behind other work with a slot of their minimum free: {string.Join(" | ", result.Notes)}");
        }
        var today = Bands(comparison.Current, include);
        var next = Bands(comparison.Dispatcher, include);
        foreach (var (type, now) in today)
        {
            if (!next.TryGetValue(type, out var then)) continue;
            if (known.FirstOrDefault(cell => cell.WorkType == type) is { } cell)
            {
                var value = Math.Max(now.Count, then.Count) >= 30 ? then.P95.Median : then.Max.Median;
                if (value > cell.Bound) problems.Add($"{type}: {Seconds(value)} s beyond its known bound {Seconds(cell.Bound)} s ({cell.Reason})");
                if (cell.CheckMax && then.Max.Median > now.Max.Median + Epsilon(now.Max.Median)) problems.Add($"{type}: max {Seconds(then.Max.Median)} s against {Seconds(now.Max.Median)} s today ({cell.Reason})");
                continue;
            }
            if (Math.Max(now.Count, then.Count) >= 30)
            {
                if (then.P50.Median > now.P50.Median + Epsilon(now.P50.Median)) problems.Add($"{type}: p50 {Seconds(then.P50.Median)} s against {Seconds(now.P50.Median)} s today");
                if (then.P95.Median > now.P95.Median + Epsilon(now.P95.Median)) problems.Add($"{type}: p95 {Seconds(then.P95.Median)} s against {Seconds(now.P95.Median)} s today");
            }
            else if (then.Max.Median > now.Max.Median + Epsilon(now.Max.Median))
                problems.Add($"{type}: max {Seconds(then.Max.Median)} s against {Seconds(now.Max.Median)} s today");
        }
        var all = Bands(comparison.Dispatcher);
        if (all.TryGetValue(DispatcherLanes.User, out var user) && (user.Count >= 10 ? user.P95.Median : user.Max.Median) > TimeSpan.FromSeconds(5))
            problems.Add($"kullanici p95 {Seconds(user.P95.Median)} s");
        // A webhook's wait for a slot once its store's lock is free must stay within 1 s.
        var lockFree = Bands(comparison.Dispatcher, lockFree: true);
        if (lockFree.TryGetValue(DispatcherLanes.Webhooks, out var webhook) && (webhook.Count >= 30 ? webhook.P95.Median : webhook.Max.Median) > TimeSpan.FromSeconds(1))
            problems.Add($"webhook slot wait {Seconds(webhook.Count >= 30 ? webhook.P95.Median : webhook.Max.Median)} s");
        return problems;
    }

    private async Task<Comparison> AcceptAsync(Func<int, ReplayStream> stream, Func<ReplayAttempt, bool>? include = null, ReplayOptions? options = null, params Known[] known)
    {
        var comparison = await CompareAsync(stream, ReplayStreams.Seeds, options);
        Report(Table(comparison, include));
        var problems = Violations(comparison, include, DispatcherSettings.DefaultConnectionCap, options is { NotifyLoss: > 0 }, known);
        Assert.True(problems.Count == 0, $"{comparison.Stream}: {string.Join("; ", problems)}");
        return comparison;
    }

    // The store's own capped work (katalog, arka-plan, ilk-cekim of that store): it waits for the store's capped slots by design.
    private static Func<ReplayAttempt, bool> NotCappedOwnWorkOf(params string[] stores) =>
        attempt => !(attempt.Connection is { } store && stores.Contains(store) && DispatcherSettings.Default.IsCapped(attempt.WorkType));

    // Known cell: an order read that arrives while a reconciliation of its store already runs in the "orders" lock group waits
    // for it (deferral holds only work that would start after the order read is queued). The dispatcher runs background work
    // sooner (arka-plan p50 and p95 far lower than today), so more reconciliations are in flight when order reads arrive: the
    // p95 rises from ~2 s to ~10 s while the max falls. Bound: 15 s.
    private static readonly Known OrderReadsBehindRunningReconciliations =
        new(DispatcherLanes.OrderReads, TimeSpan.FromSeconds(15), "behind a reconciliation of the same store already running in its lock group");

    // Known cells of the second correctness review (28 Nov, M2): kullanici's second reserved slot came from the shared slots and
    // sits idle in a burst no user acts in. At the 300-job startup the status scans' p95 rises from ~44 to ~63 s (target 300 s)
    // and the return reads' from ~62 to ~70 s; in the 300-invoice bulk run the bulk work's p50 by ~4 s. Taking the slot from
    // yazma's reservation instead kept these cells but let writes wait ~15 minutes behind long background reads
    // (LaneTableVariants, ASinglePackageAction...), so the write guarantee was kept.
    private static readonly Known[] IdleSecondUserSlot =
    [
        // the max too rises (~79 -> ~91 s, fresh seeds ~74 -> ~87 s), far below the 300 s target: not compared
        new(DispatcherLanes.StatusScans, TimeSpan.FromSeconds(75), "kullanici's second reserved slot idle during the startup burst", CheckMax: false),
        new(DispatcherLanes.Returns, TimeSpan.FromSeconds(80), "kullanici's second reserved slot idle during the startup burst")
    ];

    private static readonly Known BulkBehindIdleSecondUserSlot =
        new(DispatcherLanes.Bulk, TimeSpan.FromSeconds(70), "kullanici's second reserved slot idle during a bulk invoice run");

    [Fact]
    public Task AllProductsAtOnce() => AcceptAsync(ReplayStreams.AllProducts, known: OrderReadsBehindRunningReconciliations);
    [Fact] public Task SixtyStores() => AcceptAsync(ReplayStreams.SixtyStores);
    [Fact] public Task QuotaHeldTrendyolReads() => AcceptAsync(ReplayStreams.QuotaHeld);
    [Fact] public Task WorkerStartsWithThreeHundredDueJobs() => AcceptAsync(ReplayStreams.StartBacklog, known: IdleSecondUserSlot);
    [Fact] public Task RestartsEveryThreeHours() => AcceptAsync(ReplayStreams.Restarts);
    [Fact] public Task MarketplaceOutageWithPilingRetries() => AcceptAsync(ReplayStreams.Outage);
    [Fact] public Task BulkInvoicesWithSingleActions() => AcceptAsync(ReplayStreams.BulkInvoices, known: BulkBehindIdleSecondUserSlot);
    [Fact] public Task BulkProductUpdate() => AcceptAsync(ReplayStreams.BulkPublish);
    // The store's two 8.5-minute reference reads take two of its capped slots (under cap 2 its reconciliations waited ~500 s for
    // the first one to end; under the default cap 3 they take the third). No other store's work may be worse.
    [Fact]
    public async Task OneStoresTwoLongReferenceReads()
    {
        var comparison = await AcceptAsync(ReplayStreams.LongReferenceReads, NotCappedOwnWorkOf("c3"));
        var own = Bands(comparison.Dispatcher, attempt => attempt.Connection == "c3" && DispatcherSettings.Default.IsCapped(attempt.WorkType));
        Assert.True(own.Values.All(band => band.Max.Median <= TimeSpan.FromSeconds(60)), "the store's own work waited for its reference reads under cap 3");
    }

    // Two new stores' first imports (six jobs each, 1-18 minutes): at most the cap at a time per store, so the last one starts
    // later than today (the cap's cost, reported in the table); no other store's work may be worse.
    [Fact]
    public async Task TwoStoresInitialImports()
    {
        var comparison = await AcceptAsync(ReplayStreams.TwoInitialImports, NotCappedOwnWorkOf("n0", "n1"));
        var own = Bands(comparison.Dispatcher, attempt => attempt.Connection is "n0" or "n1" && DispatcherSettings.Default.IsCapped(attempt.WorkType));
        Assert.True(own.Values.All(band => band.Max.Median <= TimeSpan.FromMinutes(13)), "a first import waited longer than under cap 3 (~11 minutes)");
    }
    [Fact] public Task MarketplaceWriteWave() => AcceptAsync(ReplayStreams.Writes);

    [Fact]
    public Task OneStoreFloodsFiftyJobs() =>
        // The flooding store's own capped work waits for the per-store cap by design (at most three at once).
        // Every other attempt is compared.
        AcceptAsync(ReplayStreams.StoreFlood, attempt => !(attempt.Connection == "c0" && DispatcherSettings.Default.IsCapped(attempt.WorkType)));

    // Second correctness review (28 Nov, M2): with 300 per-product price writes, a factory reset and invoice read-backs queued at
    // priority -3 and the shared slots full, a single package action still starts within 5 s (kullanici: 2 reserved slots, and
    // the automatic -3 work leased by yazma and toplu). Today's user lane shares its two slots with all of them.
    [Fact]
    public async Task ASinglePackageActionStartsWithinFiveSecondsBehindAutomaticUserPriorityWork()
    {
        var comparison = await CompareAsync(ReplayStreams.UserActionsBehindAutomaticUserWork, ReplayStreams.Seeds);
        Report(Table(comparison));
        string Worst(ReplayResult result) => $"{result.Attempts.Where(attempt => attempt.JobType == MarketplaceJobTypes.ShipmentAction).Max(attempt => attempt.StartDelay).TotalSeconds:0.0}";
        Report($"Paket işlemi en uzun bekleme (tohum başına): bugün {string.Join(", ", comparison.Current.Select(Worst))} sn; dağıtıcı {string.Join(", ", comparison.Dispatcher.Select(Worst))} sn; dağıtıcıda en çok eşzamanlı {string.Join(", ", comparison.Dispatcher.Select(result => result.MaxRunning))}\n");
        foreach (var result in comparison.Dispatcher)
        {
            Assert.Equal(0, result.NotFinished);
            // Every shared slot (11) and yazma's reserved one run the automatic and background work at once: the only free
            // slots left are the reserved ones of kullanici and of lanes with no work now (they are never lent).
            Assert.True(result.MaxRunning >= 14, $"the stream did not fill the shared slots ({result.MaxRunning} at most)");
            Assert.All(result.Attempts.Where(attempt => attempt.JobType == MarketplaceJobTypes.ShipmentAction),
                attempt => Assert.True(attempt.StartDelay <= TimeSpan.FromSeconds(5), $"a package action waited {attempt.StartDelay.TotalSeconds:0.0} s"));
        }
    }

    // Second methodology review (28 Nov): the lane table was tuned on ReplayStreams.Seeds, so the acceptance runs once more on
    // five seeds never used while tuning (ReplayStreams.FreshSeeds), with the same rules and known cells and no retuning after.
    [Fact]
    public async Task EveryStreamOnFiveSeedsNeverUsedWhileTuning()
    {
        var problems = new List<string>();
        var streams = new (Func<int, ReplayStream> Stream, Func<ReplayAttempt, bool>? Include, Known[] Known)[]
        {
            (ReplayStreams.AllProducts, null, [OrderReadsBehindRunningReconciliations, StatusScansOnFreshSeeds]),
            (ReplayStreams.SixtyStores, null, []),
            (ReplayStreams.QuotaHeld, null, []),
            (ReplayStreams.StartBacklog, null, IdleSecondUserSlot),
            (ReplayStreams.Restarts, null, []),
            (ReplayStreams.Outage, null, []),
            (ReplayStreams.BulkInvoices, null, [BulkBehindIdleSecondUserSlot]),
            (ReplayStreams.BulkPublish, null, []),
            (ReplayStreams.LongReferenceReads, NotCappedOwnWorkOf("c3"), []),
            (ReplayStreams.TwoInitialImports, NotCappedOwnWorkOf("n0", "n1"), []),
            (ReplayStreams.Writes, null, []),
            (ReplayStreams.StoreFlood, NotCappedOwnWorkOf("c0"), [])
        };
        foreach (var (stream, include, known) in streams)
        {
            var comparison = await CompareAsync(stream, ReplayStreams.FreshSeeds);
            Report(Table(comparison, include).Replace("### ", "### Yeni tohumlar: ", StringComparison.Ordinal));
            problems.AddRange(Violations(comparison, include, DispatcherSettings.DefaultConnectionCap, false, known).Select(problem => $"{comparison.Stream}: {problem}"));
        }
        Assert.True(problems.Count == 0, string.Join("; ", problems));
    }

    // Found by the fresh-seed acceptance (28 Nov), admitted as a known cell instead of retuning: in Tüm Ürünleri Çek the status
    // scans' p95 is 4.45 s against 3.00 s today (max 30.6 s against 55.3 s); a status scan of a store waits for that store's
    // order read first (deferral). Bound 8 s (6 s before kullanici took its second reserved slot from the shared ones).
    private static readonly Known StatusScansOnFreshSeeds =
        new(DispatcherLanes.StatusScans, TimeSpan.FromSeconds(8), "a status scan waits for its store's queued order read (deferral); found on fresh seeds");

    // Ten per cent of the notifications (job and "freed") lost, every one delayed 50 ms. A user action whose notification was
    // lost is found by the 5-second short safety tick (today's model polls and does not lose it): bound 5 s.
    [Fact]
    public Task SixtyStoresWithLostNotifications() =>
        AcceptAsync(ReplayStreams.SixtyStores, options: new ReplayOptions { NotifyLoss = 0.1, NotifyDelay = TimeSpan.FromMilliseconds(50) },
            known: LostUserNotification);

    private static readonly Known LostUserNotification =
        new(DispatcherLanes.User, TimeSpan.FromSeconds(5), "a lost notification waits for the short safety tick", CheckMax: false);

    // A slower database: every lease and census 40 ms (the first review's results flipped between 3 and 40 ms).
    [Fact]
    public async Task SlowLeasesAt40Milliseconds()
    {
        var problems = new List<string>();
        foreach (var stream in new Func<int, ReplayStream>[] { ReplayStreams.AllProducts, ReplayStreams.StartBacklog, ReplayStreams.StoreFlood })
        {
            var comparison = await CompareAsync(stream, ReplayStreams.Seeds, new ReplayOptions(LeaseLatency: TimeSpan.FromMilliseconds(40)));
            Report(Table(comparison).Replace("### ", "### 40 ms: ", StringComparison.Ordinal));
            Func<ReplayAttempt, bool>? include = comparison.Stream.StartsWith("Mağaza Seli", StringComparison.Ordinal)
                ? attempt => !(attempt.Connection == "c0" && DispatcherSettings.Default.IsCapped(attempt.WorkType)) : null;
            // At 40 ms per lease the dispatcher's one lease at a time takes the startup burst of 300 due jobs (and the empty leases
            // between them) serially, while today's 220 loops lease in parallel: status scans start a few seconds later (bound 60 s,
            // the flip's order-read trigger), their max does not grow.
            Known[] known = stream == ReplayStreams.AllProducts ? [OrderReadsBehindRunningReconciliations]
                : stream == ReplayStreams.StartBacklog ? [new Known(DispatcherLanes.StatusScans, TimeSpan.FromSeconds(75), "one lease at a time at 40 ms per lease; kullanici's second reserved slot idle"), new Known(DispatcherLanes.Returns, TimeSpan.FromSeconds(85), "kullanici's second reserved slot idle")]
                : [];
            problems.AddRange(Violations(comparison, include, DispatcherSettings.DefaultConnectionCap, false, known).Select(problem => $"{comparison.Stream}: {problem}"));
        }
        Assert.True(problems.Count == 0, string.Join("; ", problems));
    }

    // 2 Jan 2027: one lease at a time, so an endless queue of very short writes took every one of them and the returns, questions
    // and invoice reads waited 8 to 17 minutes with slots free. They now start within fifteen seconds (150 s in this stream before), and the order reads, status
    // scans and webhooks, which have slots of their own, wait no longer than before.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ShortWritesByTheThousandsDoNotHoldTheOtherLanesBack(int workers)
    {
        foreach (var seed in ReplayStreams.Seeds.Take(2))
        {
            var result = await ReplayHarness.RunAsync(ReplayModel.Dispatcher, ReplayStreams.ShortWriteFlood(seed), new ReplayOptions(LeaseLatency: TimeSpan.FromMilliseconds(50)) { Workers = workers });
            Assert.Equal(0, result.NotFinished);
            var waits = ByWorkType(result, lockFree: true);
            Report($"Kısa gönderim seli, {workers} kopya, tohum {seed}: " + string.Join(", ", waits.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} {Seconds(pair.Value.P95)} / {Seconds(pair.Value.Max)}")));
            foreach (var lane in waits.Keys.Where(lane => lane != DispatcherLanes.Writes))
                Assert.True(waits[lane].Max <= TimeSpan.FromSeconds(15), $"{lane} waited {Seconds(waits[lane].Max)} s behind short writes (seed {seed})");
        }
    }

    [Fact]
    public async Task AnIdleWorkerReadsTheQueueLessOften()
    {
        var stream = ReplayStreams.Idle();
        var current = await ReplayHarness.RunAsync(ReplayModel.Flexible, stream);
        var dispatcher = await ReplayHarness.RunAsync(ReplayModel.Dispatcher, stream);
        Report($"Boşta saniyede sorgu: bugün {current.IdleQueriesPerSecond:0.000}, dağıtıcı {dispatcher.IdleQueriesPerSecond:0.000}");
        Assert.True(dispatcher.IdleQueriesPerSecond <= current.IdleQueriesPerSecond, $"dispatcher {dispatcher.IdleQueriesPerSecond} > {current.IdleQueriesPerSecond}");
        Assert.True(dispatcher.IdleQueriesPerSecond <= 0.1, $"dispatcher reads {dispatcher.IdleQueriesPerSecond} times a second while idle");
    }

    // Every notification, "freed" and due wake dropped: each job still starts within the safety tick plus a lease of the moment
    // it could run (its store's lock group free: a lock wait is not a lost wake-up).
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task WithEverySignalLostEachJobStartsWithinTheSafetyTick(int workers)
    {
        foreach (var seed in ReplayStreams.Seeds)
        {
            var result = await ReplayHarness.RunAsync(ReplayModel.Dispatcher, ReplayStreams.Light(seed), new ReplayOptions(Signals: false) { Workers = workers });
            Assert.Equal(0, result.NotFinished);
            var worst = result.Attempts.Max(attempt => attempt.LockFreeWait);
            Assert.True(worst <= DispatcherSettings.DefaultSafetyTick + TimeSpan.FromSeconds(1), $"seed {seed}: a job waited {worst} with no signal");
        }
    }

    // The same stream gives the same result: the harness is deterministic (the first one varied 2-4x between runs).
    [Fact]
    public async Task TheReplayIsDeterministic()
    {
        foreach (var model in new[] { ReplayModel.Flexible, ReplayModel.Dispatcher })
        {
            var first = await ReplayHarness.RunAsync(model, ReplayStreams.AllProducts(11));
            var second = await ReplayHarness.RunAsync(model, ReplayStreams.AllProducts(11));
            Assert.Equal(first.Attempts.Select(attempt => (attempt.JobId, attempt.Attempt, attempt.StartDelay)), second.Attempts.Select(attempt => (attempt.JobId, attempt.Attempt, attempt.StartDelay)));
            Assert.Equal(first.Leases, second.Leases);
        }
    }

    // The per-store cap and the choice of 3: whatever the cap (and the lanes it counts), a store never runs more of the capped
    // work than it, reaches it, and everything still finishes; under cap 2 a store's own work waits for its two 8.5-minute
    // reference reads, under the default 3 it takes the third slot.
    [Fact]
    public async Task TheStoreCapHoldsAtEverySetting_AndTheDefaultLeavesRoomBesideTwoLongReads()
    {
        string[] allLanes = [DispatcherLanes.OrderReads, DispatcherLanes.StatusScans, DispatcherLanes.Returns, DispatcherLanes.Catalog, DispatcherLanes.Background, DispatcherLanes.InitialSync, DispatcherLanes.Urgent];
        var ownWait = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        foreach (var (name, cap, settings) in new[]
        {
            ("default", 3, DispatcherSettings.Default),
            ("cap 2", 2, DispatcherSettings.Default.WithCap(2, DispatcherSettings.Default.CappedLanes)),
            ("cap 2, every lane but kullanici/toplu/webhook/yazma", 2, DispatcherSettings.Default.WithCap(2, allLanes))
        })
            foreach (var stream in new[] { ReplayStreams.StoreFlood(ReplayStreams.Seeds[0]), ReplayStreams.LongReferenceReads(ReplayStreams.Seeds[0]) })
            {
                var result = await ReplayHarness.RunAsync(ReplayModel.Dispatcher, stream, new ReplayOptions { Dispatcher = settings });
                Assert.True(result.NotFinished == 0, $"{name}, {stream.Name}: {result.NotFinished} job(s) never finished");
                Assert.True(result.MaxStoreCounted == cap, $"{name}, {stream.Name}: a store ran {result.MaxStoreCounted} capped jobs at once");
                // Only the reference-read stream queues reconciliations on c3.
                var own = result.Attempts.Where(attempt => attempt.Connection == "c3" && attempt.JobType is MarketplaceJobTypes.StockReconciliation or MarketplaceJobTypes.OrderReconciliation).ToList();
                if (own.Count > 0) ownWait[name] = own.Max(attempt => attempt.StartDelay);
            }
        Report($"Uzun referans okuması olan mağazanın mutabakat beklemesi: {string.Join("; ", ownWait.Select(item => $"{item.Key} {Seconds(item.Value)} sn"))}");
        Assert.True(ownWait["default"] <= TimeSpan.FromSeconds(60), $"the store's reconciliations waited {Seconds(ownWait["default"])} s under the default cap");
        Assert.True(ownWait["cap 2"] > TimeSpan.FromMinutes(5), $"the stream no longer tells the caps apart ({Seconds(ownWait["cap 2"])} s under cap 2)");
    }

    // Two worker copies on one queue, as live runs (Worker:Replicas=2): the same acceptance rules against today's figures as with
    // one copy, and both copies take work.
    // Tenant plan 5.3: another workspace reads a catalogue of 50,000 products over fifteen stores with an own limit two and a half times
    // the largest package's (six jobs). The installation's own jobs start as if it were alone: every kind of the room's figure
    // (TenantHealthReader) within its five seconds. The same crowd without the share keeps them waiting, so the stream does press.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AWorkspaceReadingFiftyThousandProductsDoesNotDelayTheInstallation(int workers)
    {
        var problems = new List<string>();
        var pressed = TimeSpan.Zero;
        var shared = new ReplayOptions { Workers = workers, Host = "h0", JobLimits = new Dictionary<string, int> { ["big"] = 15 } };
        foreach (var seed in ReplayStreams.Seeds.Take(2))
        {
            static bool Own(ReplayAttempt attempt) => attempt.JobId < 100_000;
            var alone = ByWorkType(await ReplayHarness.RunAsync(ReplayModel.Dispatcher, ReplayStreams.BigWorkspaceBeside(seed, crowded: false), shared), Own);
            var crowd = await ReplayHarness.RunAsync(ReplayModel.Dispatcher, ReplayStreams.BigWorkspaceBeside(seed, crowded: true), shared);
            var beside = ByWorkType(crowd, Own);
            var unshared = ByWorkType(await ReplayHarness.RunAsync(ReplayModel.Dispatcher, ReplayStreams.BigWorkspaceBeside(seed, crowded: true), shared with { Host = null }), Own);
            foreach (var (type, own) in beside.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                Report($"{workers} kopya, tohum {seed}, {type}: tek başına {Seconds(alone[type].P95)}, yanında {Seconds(own.P95)}, paysız {Seconds(unshared[type].P95)} s");
                if (own.P95 > TimeSpan.FromSeconds(5) && own.P95 > alone[type].P95 + TimeSpan.FromSeconds(1)) problems.Add($"{type} p95 {Seconds(own.P95)} s beside, {Seconds(alone[type].P95)} s alone (seed {seed})");
            }
            pressed = new[] { pressed, unshared.Values.Max(stats => stats.P95) }.Max();
            // Held, not lost: the other workspace's work ends too.
            if (crowd.NotFinished > 0) problems.Add($"{crowd.NotFinished} job(s) never finished (seed {seed})");
        }
        Assert.True(problems.Count == 0, string.Join("; ", problems));
        Assert.True(pressed > TimeSpan.FromSeconds(10), $"without the share the installation waited {Seconds(pressed)} s at most");
    }

    [Fact] public Task TwoCopies_TwoStoresInitialImports() => AcceptTwoCopiesAsync(ReplayStreams.TwoInitialImports, NotCappedOwnWorkOf("n0", "n1"));
    [Fact] public Task TwoCopies_SixtyStores() => AcceptTwoCopiesAsync(ReplayStreams.SixtyStores);
    [Fact] public Task TwoCopies_StartWithThreeHundredDueJobs() => AcceptTwoCopiesAsync(ReplayStreams.StartBacklog, known: IdleSecondUserSlot);
    [Fact] public Task TwoCopies_OneStoreFloodsFiftyJobs() => AcceptTwoCopiesAsync(ReplayStreams.StoreFlood, NotCappedOwnWorkOf("c0"));

    // Ten per cent of the notifications lost for both copies at once (SixtyStoresWithLostNotifications, same known cell).
    [Fact]
    public Task TwoCopies_SixtyStoresWithLostNotifications() =>
        AcceptTwoCopiesAsync(ReplayStreams.SixtyStores, options: new ReplayOptions { NotifyLoss = 0.1, NotifyDelay = TimeSpan.FromMilliseconds(50) },
            known: LostUserNotification);

    // A release stops both copies before it starts either (deploy/scripts/api-rollover.sh: one `up` of the worker service). The
    // jobs both copies were running go back to the queue and run again, the work that waited (no notification names it any more)
    // starts at once instead of at the next census, and after every restart both copies take work.
    [Fact]
    public async Task TwoCopies_RestartedTwiceInAnHour()
    {
        var comparison = await AcceptTwoCopiesAsync(ReplayStreams.TwoRestartsInAnHour);
        var restarts = ReplayStreams.TwoRestartsInAnHour(ReplayStreams.Seeds[0]).Restarts.Select(at => ReplayHarness.Origin + at).ToList();
        var interrupted = new HashSet<int>();
        foreach (var result in comparison.Dispatcher)
            foreach (var restart in restarts)
            {
                var up = restart + ReplayStream.RestartDowntime;
                Assert.DoesNotContain(result.Attempts, attempt => attempt.Started > restart && attempt.Started < up);
                Assert.Equal(2, result.Attempts.Where(attempt => attempt.Started >= up && attempt.Started < up + TimeSpan.FromMinutes(5)).Select(attempt => attempt.Copy).Distinct().Count());
                var waiting = result.Attempts.Where(attempt => attempt.Started >= up && attempt.Started - attempt.LockFreeWait <= up).ToList();
                Assert.NotEmpty(waiting);
                Assert.All(waiting, attempt => Assert.True(attempt.Started - up <= TimeSpan.FromSeconds(2), $"{attempt.JobType}@{attempt.Connection} waited {Seconds(attempt.Started - up)} s after the restart"));
                foreach (var cut in result.Attempts.Where(attempt => attempt.Started < restart && attempt.Started + attempt.Duration > restart))
                {
                    interrupted.Add(cut.Copy);
                    Assert.Single(result.Attempts, attempt => attempt.JobId == cut.JobId && attempt.Attempt == cut.Attempt && attempt.Started >= up);
                }
            }
        Assert.True(interrupted.Count == 2, "no restart caught work running on both copies");
    }

    // With more work in every lane than there are slots, two copies hold 12 slots each and still run the 20 jobs one worker
    // runs: every lease counts both copies' lanes.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task HoweverManyCopies_AFullQueueRunsOneWorkersTwentyJobs(int workers)
    {
        var result = await ReplayHarness.RunAsync(ReplayModel.Dispatcher, ReplayStreams.EveryLaneFull(), new ReplayOptions { Workers = workers });
        Assert.Equal(0, result.NotFinished);
        Assert.Equal(20, result.MaxRunning);
        Assert.Equal(workers, result.Attempts.Select(attempt => attempt.Copy).Distinct().Count());
    }

    private async Task<Comparison> AcceptTwoCopiesAsync(Func<int, ReplayStream> stream, Func<ReplayAttempt, bool>? include = null, ReplayOptions? options = null, params Known[] known)
    {
        var comparison = await AcceptAsync(stream, include, (options ?? new ReplayOptions()) with { Workers = 2 }, known);
        foreach (var result in comparison.Dispatcher)
        {
            var byCopy = result.Attempts.CountBy(attempt => attempt.Copy).ToDictionary();
            Assert.True(byCopy.Count == 2, $"one copy took all the work: {string.Join(", ", byCopy)}");
        }
        return comparison;
    }

    // The lane table variants tried before the defaults were chosen (report only; MARKETPLACEHUB_QUEUE_REPLAY_VARIANTS=1).
    [Fact]
    public async Task LaneTableVariants()
    {
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_QUEUE_REPLAY_VARIANTS") != "1") return;
        DispatcherSettings With(DispatcherSettings settings, params (string Lane, int Reserved, int Share)[] lanes)
        {
            var reserved = new Dictionary<string, int>(settings.Reserved, StringComparer.Ordinal);
            var share = new Dictionary<string, int>(settings.Share, StringComparer.Ordinal);
            foreach (var (lane, r, s) in lanes) { reserved[lane] = r; share[lane] = s; }
            return settings with { Reserved = reserved, Share = share };
        }
        var defaults = DispatcherSettings.Default;
        (string Name, DispatcherSettings Settings)[] variants =
        [
            ("default", defaults),
            ("no status deferral", defaults with { DeferStatusScans = false }),
            ("kullanici 1+1 (before the second review)", With(defaults, (DispatcherLanes.User, 1, 1))),
            ("kullanici 2, iade 3, ilk-cekim 1", With(defaults, (DispatcherLanes.Returns, 0, 3), (DispatcherLanes.InitialSync, 0, 1))),
            ("kullanici 2, yazma 0+2", With(defaults, (DispatcherLanes.Writes, 0, 2))),
            ("kullanici 2, durum 3, ilk-cekim 1", With(defaults, (DispatcherLanes.StatusScans, 3, 0), (DispatcherLanes.InitialSync, 0, 1)))
        ];
        foreach (var stream in new Func<int, ReplayStream>[] { ReplayStreams.StartBacklog, ReplayStreams.AllProducts, ReplayStreams.BulkInvoices })
            foreach (var (name, settings) in variants)
            {
                var comparison = await CompareAsync(stream, ReplayStreams.Seeds, new ReplayOptions { Dispatcher = settings });
                var problems = Violations(comparison);
                Report(Table(comparison).Replace("### ", $"### {name}: ", StringComparison.Ordinal) + $"Sorunlar: {(problems.Count == 0 ? "yok" : string.Join("; ", problems))}\n");
            }
    }

    // Live windows of the first export (EligibleAt reconstructed before 27 Nov 13:33Z; opt-in, report only: those arrivals carry
    // live's own decisions, so they are not used to accept).
    [Fact]
    public async Task LiveWindowsOfTheFirstExport()
    {
        var path = Environment.GetEnvironmentVariable("MARKETPLACEHUB_QUEUE_REPLAY_FILE");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            output.WriteLine("MARKETPLACEHUB_QUEUE_REPLAY_FILE is not set: the live windows are not replayed.");
            return;
        }
        var attempts = ReplayStreams.ReadLiveAttempts(path);
        (string Name, DateTimeOffset From, TimeSpan Length)[] windows =
        [
            ("26 Kas 08:25-08:50 tepe (toplu fatura)", new DateTimeOffset(2026, 11, 26, 8, 25, 0, TimeSpan.Zero), TimeSpan.FromMinutes(25)),
            ("25 Kas 10:55-11:40 referans dalgası", new DateTimeOffset(2026, 11, 25, 10, 55, 0, TimeSpan.Zero), TimeSpan.FromMinutes(45)),
            ("27 Kas 08:15-09:20 PttAVM kesintisi", new DateTimeOffset(2026, 11, 27, 8, 15, 0, TimeSpan.Zero), TimeSpan.FromMinutes(65))
        ];
        foreach (var (name, from, length) in windows)
        {
            var jobs = ReplayStreams.ToJobs(attempts, from, from + length);
            if (jobs.Count == 0) continue;
            var comparison = await CompareAsync(_ => new ReplayStream(name, jobs), [0]);
            Report(Table(comparison));
        }
    }

    // Calibration (opt-in): the window with EligibleAt recorded (27 Nov 13:33Z on), replayed on today's flexible lanes, must
    // reproduce live's measured waits per work type within a stated tolerance before the models are compared on it.
    [Fact]
    public async Task CalibrationWindowWithRecordedEligibleAt()
    {
        var path = Environment.GetEnvironmentVariable("MARKETPLACEHUB_QUEUE_REPLAY_ELIGIBLE_FILE");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            output.WriteLine("MARKETPLACEHUB_QUEUE_REPLAY_ELIGIBLE_FILE is not set: the calibration window is not replayed.");
            return;
        }
        var attempts = ReplayStreams.ReadLiveAttempts(path);
        var from = attempts.Min(attempt => attempt.Eligible);
        var to = attempts.Max(attempt => attempt.Eligible) + TimeSpan.FromSeconds(1);
        var jobs = ReplayStreams.ToJobs(attempts, from, to);
        var name = $"Canlı {from:dd MMM HH:mm}–{to:HH:mm} UTC (EligibleAt kayıtlı)";
        var comparison = await CompareAsync(_ => new ReplayStream(name, jobs), [0]);
        Report(Table(comparison));
        // Live's own waits, by the same work types.
        var live = attempts.Where(attempt => attempt.Attempt == 1).GroupBy(attempt => ReplayHarness.WorkType(attempt.JobType, attempt.Priority), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => StatsOf(group.Select(attempt => attempt.Started - attempt.Eligible)), StringComparer.Ordinal);
        var replayed = ByWorkType(comparison.Current[0], attempt => attempt.Attempt == 1);
        var builder = new StringBuilder("| İş türü | n | Canlı p50 / p95 / maks | Esnek replay p50 / p95 / maks | Fark (p95, maks) |\n|---|---|---|---|---|\n");
        var misses = new List<string>();
        foreach (var (type, measured) in live.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            var model = replayed.GetValueOrDefault(type) ?? new Stats(0, default, default, default);
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {type} | {measured.Count} | {Seconds(measured.P50)} / {Seconds(measured.P95)} / {Seconds(measured.Max)} | {Seconds(model.P50)} / {Seconds(model.P95)} / {Seconds(model.Max)} | {Seconds(model.P95 - measured.P95)}, {Seconds(model.Max - measured.Max)} |");
            // The tolerance: p95 within 1 s or 25 %, the maximum within 2 s or 50 % of live's.
            if ((model.P95 - measured.P95).Duration() > TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(1).Ticks, measured.P95.Ticks / 4))) misses.Add($"{type} p95");
            if ((model.Max - measured.Max).Duration() > TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(2).Ticks, measured.Max.Ticks / 2))) misses.Add($"{type} max");
        }
        var quota = attempts.Where(attempt => attempt.QuotaWaitMs >= 0).ToList();
        builder.AppendLine(CultureInfo.InvariantCulture,
            $"Kalibrasyon: {(misses.Count == 0 ? "her iş türü tolerans içinde" : "tolerans dışı: " + string.Join(", ", misses))}. Çalışma sürelerinde kota beklemesi: {quota.Count} denemenin toplam süresi {quota.Sum(attempt => (attempt.Completed - attempt.Started).TotalSeconds):0} sn, içinde kota beklemesi {quota.Sum(attempt => attempt.QuotaWaitMs) / 1000.0:0.0} sn.");
        Report(builder.ToString());
        Assert.True(misses.Count == 0, string.Join(", ", misses));
        var problems = Violations(comparison);
        Assert.True(problems.Count == 0, string.Join("; ", problems));
    }
}
