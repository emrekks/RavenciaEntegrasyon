using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// PTT AVM sends of only the changed variants (owner, 2 Dec 2026; PttAvmPartialVariantPolicy). The composer decides what a
// send may carry; at SUBMIT the request takes the connection's check lease and reads each partial product on PTT AVM before
// it goes (a product that cannot be read goes whole), and once PTT AVM confirmed it (POLL) the products are read again and
// judged: a check that held counts, an unsafe one turns partial sends off for the connection for good and sends the
// products whole, an unproven one sends that family whole, and a read after the send that never comes leaves the result
// unknown without a second write. The state is a sync cursor row written with its version (two jobs never lose each
// other's change; the unsafe mark is a column of its own no counter write touches). A full reset that deletes the
// connection's sync cursors forgets it, accepted on purpose (review of 2 Dec 2026): the next partial send is checked again
// from the start.
internal sealed partial class PriceStockService
{
    // SUBMIT: the checks of the request's partial products. Checks kept by an earlier attempt of the same job are reused: a
    // resent request must be judged against what PTT AVM held before the first one. Rebuild: the only products the request
    // may still carry partially (the others go whole), null when the request stays as built.
    private async Task<(PriceInventoryJobPayload Payload, IReadOnlyList<string>? Rebuild)> PreparePttAvmPartialChecksAsync(Guid tenantId,
        Guid connectionId, IntegrationJob job, PriceInventoryJobPayload payload, string correlationId, CancellationToken cancellationToken)
    {
        if (payload.PttAvmPartial is not { Count: > 0 } partial) return (payload with { PttAvmChecks = null }, null);
        var (unsafeMarked, state) = await PttAvmPartialStateAsync(tenantId, connectionId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        // Review of 2 Dec 2026: the checks an earlier attempt kept stand only while this job still holds the lease (it may
        // have run out, or another job taken it over); otherwise the request goes whole.
        if (payload.PttAvmChecks is { } kept && partial.All(product => kept.Any(check => SameCode(check.ProductCode, product.ProductCode))))
            return !unsafeMarked && state.CheckJobId == job.Id && state.CheckUntil > now ? (payload, null) : (payload with { PttAvmChecks = null }, []);
        // Found unsafe or paused since the request was built, or another checked request still on its way: everything whole.
        if (unsafeMarked || !PttAvmPartialVariantPolicy.PartialAllowed(state, now)
            || !await ClaimPttAvmCheckLeaseAsync(tenantId, connectionId, job.Id, now, cancellationToken))
            return (payload with { PttAvmChecks = null }, []);
        var (reads, wholeReadError) = await ReadPttAvmProductsDetailedAsync(tenantId, connectionId, partial.Select(product => product.ProductCode).ToList(), correlationId, job.EffectIdempotencyKey, "before", cancellationToken);
        var checks = new List<PttAvmPartialCheck>();
        var notListed = new List<string>();
        var fallbacks = new List<PttAvmReadFallback>();
        foreach (var product in partial)
        {
            var read = reads?.GetValueOrDefault(product.ProductCode);
            if (read?.ErrorCode == PttAvmPartialVariantPolicy.NotListedCode) notListed.Add(product.ProductCode);
            // A read that failed or lacks the stock, the price or a record's price difference proves nothing to compare
            // against: that product goes whole.
            else if (read?.Read is { } before && PttAvmPartialVariantPolicy.Complete(before)) checks.Add(new(product.ProductCode, before, now.ToUniversalTime()));
            // 3 Dec 2026: and why is said (log, job, state row), so a path that never gets past the read is seen.
            else fallbacks.Add(PttAvmPartialVariantPolicy.DescribeFallback(product, read, wholeReadError));
        }
        if (fallbacks.Count > 0)
            logger?.LogWarning("PTT AVM partial send fell back to whole: the read before the send was incomplete. ConnectionId: {ConnectionId}, JobId: {JobId}, Products: {Products}, Reasons: {Reasons}, Fallbacks: {@Fallbacks}",
                connectionId, job.Id, string.Join(",", fallbacks.Select(x => x.ProductCode)), string.Join(",", fallbacks.Select(x => x.Reason).Distinct()), fallbacks);
        if (notListed.Count > 0 || fallbacks.Count > 0 || checks.Count > 0 && PttAvmPartialVariantPolicy.InTrial(state, now))
            await UpdatePttAvmPartialStateAsync(tenantId, connectionId, current =>
            {
                var next = notListed.Aggregate(current, PttAvmPartialVariantPolicy.Exclude);
                if (fallbacks.Count > 0) next = next with { LastFallback = new(fallbacks[0].Reason, now.ToUniversalTime(), fallbacks[0].ProductCode) };
                // The try after a pause: only this one goes until its answer is in.
                return checks.Count > 0 && PttAvmPartialVariantPolicy.InTrial(next, now) ? next with { TrialAt = now.ToUniversalTime() } : next;
            }, cancellationToken);
        if (checks.Count == 0) await ReleasePttAvmCheckLeaseAsync(tenantId, connectionId, job.Id, cancellationToken);
        payload = payload with { PttAvmChecks = checks.Count > 0 ? checks : null, PttAvmReadFallbacks = fallbacks.Count > 0 ? fallbacks : null };
        return (payload, checks.Count == partial.Count ? null : checks.Select(check => check.ProductCode).ToList());
    }

    // POLL, before anything is recorded: the checked products read again. Null reads: nothing to check. A read that failed is
    // tried again later (the job waits without using an attempt) up to VerifyReadsMax times, then the result is unknown.
    private async Task<(IReadOnlyDictionary<string, PttAvmProductStockResult>? Reads, JobExecutionResult? Wait)> ReadPttAvmAfterAsync(Guid tenantId,
        Guid connectionId, IntegrationJob job, PriceInventoryJobPayload payload, string correlationId, CancellationToken cancellationToken)
    {
        if (payload.PttAvmChecks is not { Count: > 0 } checks) return (null, null);
        var reads = await ReadPttAvmProductsAsync(tenantId, connectionId, checks.Select(check => check.ProductCode).ToList(), correlationId, job.EffectIdempotencyKey, $"after:{payload.PttAvmVerifyReads}", cancellationToken);
        var failed = reads is null || checks.Any(check => reads.GetValueOrDefault(check.ProductCode) is not { } read
            || read.ErrorCode is not null && read.ErrorCode != PttAvmPartialVariantPolicy.NotListedCode
            || read.ErrorCode is null && !PttAvmPartialVariantPolicy.Complete(read.Read));
        var failures = payload.PttAvmVerifyReads + 1;
        if (!failed || failures > PttAvmPartialVariantPolicy.VerifyReadsMax) return (reads, null);
        var next = payload with { PttAvmVerifyReads = failures };
        job.PayloadJson = JsonSerializer.Serialize(next); job.PayloadHash = Hash(job.PayloadJson);
        await db.SaveChangesAsync(cancellationToken);
        var delay = PttAvmPartialVariantPolicy.VerifyDelay(failures);
        return (null,
            JobExecutionResult.Deferred(PttAvmPartialVariantPolicy.VerifyPendingCode,
                $"PttAVM gönderimi aldı; ürünün gönderim sonrası durumu okunamadı, {delay.TotalMinutes:0} dakika sonra yeniden okunacak (deneme {failures}/{PttAvmPartialVariantPolicy.VerifyReadsMax}).",
                delay));
    }

    // POLL, after the lines were recorded: each checked product whose lines were applied is judged. Null: nothing to add to
    // the job's own result.
    private async Task<JobExecutionResult?> SettlePttAvmPartialAsync(Guid tenantId, Guid connectionId, IntegrationJob job,
        PriceInventoryJobPayload payload, IReadOnlySet<Guid> succeeded, IReadOnlyDictionary<string, PttAvmProductStockResult>? afterReads,
        string correlationId, CancellationToken cancellationToken)
    {
        if (payload.PttAvmPartial is not { Count: > 0 } partial || payload.PttAvmChecks is not { Count: > 0 } checks) return null;
        try
        {
            var applied = partial.Where(product => product.SentVariantIds.All(succeeded.Contains)).ToList();
            var judged = new List<(PttAvmPartialProduct Product, PttAvmPartialVerdict Verdict, string Reason, bool NotListed)>();
            foreach (var product in applied)
            {
                if (checks.FirstOrDefault(check => SameCode(check.ProductCode, product.ProductCode)) is not { } check) continue;
                var after = afterReads?.GetValueOrDefault(product.ProductCode);
                if (after?.ErrorCode == PttAvmPartialVariantPolicy.NotListedCode)
                {
                    judged.Add((product, PttAvmPartialVerdict.Inconclusive, $"PttAVM ürün listesi gönderimden sonra {product.ProductCode} ürününü döndürmedi.", true));
                    continue;
                }
                var interfered = after?.Read is not null && await PttAvmFamilyMovedAsync(tenantId, connectionId, job.Id, product, check.ReadAt, cancellationToken);
                var (verdict, reason) = PttAvmPartialVariantPolicy.Judge(product, check.Before, after?.Read, interfered);
                judged.Add((product, verdict, reason, false));
            }
            if (judged.Count == 0) return null;
            var now = timeProvider.GetUtcNow();
            if (judged.Any(x => x.Verdict == PttAvmPartialVerdict.Unsafe))
            {
                var reason = string.Join(" ", judged.Where(x => x.Verdict == PttAvmPartialVerdict.Unsafe).Select(x => x.Reason));
                await MarkPttAvmPartialUnsafeAsync(tenantId, connectionId, reason, cancellationToken);
                // An unsafe send casts doubt on every product the same request carried partially: all of them go whole.
                var codes = applied.Select(product => product.ProductCode).ToList();
                await RaisePttAvmPartialUnsafeNoticeAsync(tenantId, connectionId, codes, cancellationToken);
                await RecordIssue(tenantId, $"pttavm-partial-unsafe:{connectionId:N}", PttAvmPartialVariantPolicy.UnsafeCode, Short($"{reason} {UnsafeTail}", 1000), cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                var fallback = await QueuePttAvmWholeFamilyAsync(tenantId, connectionId,
                    applied.SelectMany(product => product.SentVariantIds).Distinct().ToArray(), correlationId, payload.Trigger
                    ?? PriceStockSendTriggers.Reconcile, StockDecreaseFirst.TierOf(job.Priority), cancellationToken);
                return JobExecutionResult.ManualReview(PttAvmPartialVariantPolicy.UnsafeCode, $"{reason} {UnsafeTail}{fallback}", payload.ExternalOperationId);
            }
            var pausedNow = false; var paused = false; var inconclusivePausedNow = false;
            await UpdatePttAvmPartialStateAsync(tenantId, connectionId, current =>
            {
                pausedNow = false; inconclusivePausedNow = false;
                foreach (var (product, verdict, _, notListed) in judged)
                {
                    if (verdict == PttAvmPartialVerdict.Verified) { current = PttAvmPartialVariantPolicy.AfterVerified(current, product.ProductCode); continue; }
                    // A product the list no longer holds is sent whole from now on; it does not count as an unproven check.
                    if (notListed) { current = PttAvmPartialVariantPolicy.Exclude(current, product.ProductCode); continue; }
                    // Review of 2 Dec 2026: an unexplained difference PTT AVM answered does not count against the connection
                    // (the trial starts over); a result left unknown counts as unproven (pause after three) and ends the trial.
                    // Review of 3 Dec 2026: the third inconclusive result in a row pauses partial sends for a day.
                    if (verdict == PttAvmPartialVerdict.Inconclusive)
                    {
                        var (afterInconclusive, pausedByInconclusive) = PttAvmPartialVariantPolicy.AfterInconclusive(current, now);
                        current = afterInconclusive; inconclusivePausedNow |= pausedByInconclusive;
                        continue;
                    }
                    var (next, pausedHere) = PttAvmPartialVariantPolicy.AfterUnproven(current, product.ProductCode, now);
                    current = next; pausedNow |= pausedHere;
                }
                paused = current.PausedAt is not null;
                return current;
            }, cancellationToken);
            var unproven = judged.Where(x => x.Verdict != PttAvmPartialVerdict.Verified).ToList();
            if (unproven.Count == 0) return null;
            // Every product the check did not prove goes whole at once with the panel's stock and prices: one whose result
            // stayed unknown too (review of 2 Dec 2026: never left without evidence; the whole request differs from the partial
            // one and goes at least half an hour after it, past PTT AVM's five-minute window for a repeated request).
            var wholeAgain = unproven.SelectMany(x => x.Product.SentVariantIds).Distinct().ToArray();
            var fallbackNote = await QueuePttAvmWholeFamilyAsync(tenantId, connectionId, wholeAgain, correlationId, payload.Trigger ?? PriceStockSendTriggers.Reconcile, StockDecreaseFirst.TierOf(job.Priority), cancellationToken);
            var unknown = unproven.Where(x => x.Verdict == PttAvmPartialVerdict.Unreadable).Select(x => x.Product.ProductCode).ToList();
            if (unknown.Count > 0) await RaisePttAvmPartialUnknownNoticeAsync(tenantId, connectionId, unknown, cancellationToken);
            var notes = string.Join(" ", unproven.Select(x => x.Verdict == PttAvmPartialVerdict.Unreadable
                ? $"{x.Reason} Sonuç bilinmiyor; ürün ailesi bütün olarak (tüm varyantlar ve fiyatlarıyla) yeniden gönderiliyor."
                : $"{x.Reason} Ürün ailesi güvenli tarafta kalmak için bütün olarak yeniden gönderiliyor."));
            var inconclusiveNote = "";
            if (inconclusivePausedNow)
            {
                var state = (await PttAvmPartialStateAsync(tenantId, connectionId, cancellationToken)).State;
                if (state.PausedUntil is { } until) await RaisePttAvmPartialInconclusivePausedNoticeAsync(tenantId, connectionId, until, cancellationToken);
                inconclusiveNote = $" PttAVM'de art arda {PttAvmPartialVariantPolicy.PauseAfterInconclusive} kısmi gönderim sonucu doğrulanamadı; yalnız değişen varyantı göndermek {PttAvmPartialVariantPolicy.InconclusivePauseFor.TotalHours:0} saat duraklatıldı, bu sürede ürün aileleri bütün gider.";
            }
            notes += inconclusiveNote;
            if (pausedNow)
            {
                // Review of 2 Dec 2026: nothing for the owner to decide, so no review job; one bell notice says it.
                var state = (await PttAvmPartialStateAsync(tenantId, connectionId, cancellationToken)).State;
                if (state.PausedAt is { } pausedAt) await RaisePttAvmPartialPausedNoticeAsync(tenantId, connectionId, pausedAt, cancellationToken);
                return JobExecutionResult.SuccessWithNote(PttAvmPartialVariantPolicy.PausedCode,
                    $"{notes} PttAVM'de art arda {PttAvmPartialVariantPolicy.PauseAfterUnproven} kısmi gönderim doğrulanamadı; yalnız değişen varyantı göndermek {PttAvmPartialVariantPolicy.PauseFor.TotalDays:0} gün beklemeye alındı, bu sürede ürün aileleri bütün gider.{fallbackNote}");
            }
            return paused
                ? JobExecutionResult.SuccessWithNote(PttAvmPartialVariantPolicy.PausedCode, $"{notes} Kısmi gönderim {PttAvmPartialVariantPolicy.PauseFor.TotalDays:0} gün daha beklemede.{fallbackNote}")
                : JobExecutionResult.SuccessWithNote(PttAvmPartialVariantPolicy.UnverifiedCode, $"{notes}{fallbackNote}");
        }
        finally
        {
            await ReleasePttAvmCheckLeaseAsync(tenantId, connectionId, job.Id, cancellationToken);
        }
    }

    // Review of 2 Dec 2026: between the read before the send and the one after, another job sent a variant of the family
    // (send log) or the family's stock moved in the panel (stock ledger: an order, a cancellation, an edit).
    private async Task<bool> PttAvmFamilyMovedAsync(Guid tenantId, Guid connectionId, Guid jobId, PttAvmPartialProduct product, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        if (since is not { } readAt) return false;
        var start = readAt.ToUniversalTime();
        var family = (product.FamilyVariantIds ?? product.SentVariantIds).ToArray();
        if (await db.PriceStockSendLogs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && family.Contains(x.VariantId) && x.JobId != jobId && x.CreatedAt >= start, cancellationToken))
            return true;
        return await (from entry in db.StockLedgerEntries.AsNoTracking()
                      join item in db.InventoryItems.AsNoTracking() on entry.InventoryItemId equals item.Id
                      where entry.TenantId == tenantId && item.TenantId == tenantId && family.Contains(item.VariantId) && entry.RecordedAt >= start
                      select entry.Id).AnyAsync(cancellationToken);
    }

    internal static string UnknownNoticeMessage(IReadOnlyList<string> productCodes) =>
        $"PttAVM'de {string.Join(", ", productCodes.Take(5))} ürününe yalnız stoğu değişen varyant gönderildi, ancak gönderimden sonra ürün PttAVM'den okunamadı; sonuç bilinmiyor. Ürün tüm varyantları, güncel stok ve fiyatlarıyla yeniden gönderiliyor.";

    // The bell's notice that a check's result stayed unknown: once per connection, it does not repeat.
    private Task RaisePttAvmPartialUnknownNoticeAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> productCodes, CancellationToken cancellationToken) =>
        RaisePttAvmNoticeAsync(tenantId, connectionId, $"pttavm-partial-unknown:{connectionId:N}", PanelNotificationSeverities.Warning, "PttAVM Gönderim Sonucu Okunamadı", UnknownNoticeMessage(productCodes), cancellationToken);

    private const string UnsafeTail = "PttAVM'de yalnız değişen varyantı göndermek bu bağlantıda kalıcı olarak kapatıldı; ürünler tüm varyantları, güncel stok ve fiyatlarıyla yeniden gönderiliyor.";

    private static bool SameCode(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // The family of the given variants as one whole send (a resend of them with the other cards of the PTT AVM product riding
    // along): every variant with its stock and price in force, whatever the marks say. Returns a note when it could not go.
    // tier: the place of the send it follows (one that lowered a stock PTT AVM was not proven to have taken): this one keeps it.
    private async Task<string> QueuePttAvmWholeFamilyAsync(Guid tenantId, Guid connectionId, Guid[] variantIds, string correlationId, string trigger, StockSendTier tier, CancellationToken cancellationToken)
    {
        if (variantIds.Length == 0) return "";
        var composer = Composer(ShadowObservations);
        var build = await composer.BuildAsync(tenantId, connectionId, new() { Automatic = true, ResendVariantIds = variantIds, ResendRideAlong = true }, cancellationToken);
        if (build.Succeeded)
        {
            await QueueAutomaticPushAsync(tenantId, connectionId, build.Value!, null, correlationId, trigger, cancellationToken, resendVariantIds: variantIds, tier: tier);
            return "";
        }
        foreach (var invalid in composer.InvalidOffers)
            await RecordOfferIssue(tenantId, connectionId, invalid.VariantId, invalid.Code, invalid.Message, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return $" Bütün gönderim hazırlanamadı: {build.Error!.Message}";
    }

    internal const string InconclusivePausedNoticeMessage = "PttAVM kısmi gönderim duraklatıldı: sonuçlar doğrulanamıyor. 24 saat boyunca ürün aileleri tüm varyantları ve fiyatlarıyla gönderilecek.";

    // The bell's notice for a pause after inconclusive results, once per pause (its key names the connection and its end).
    private Task RaisePttAvmPartialInconclusivePausedNoticeAsync(Guid tenantId, Guid connectionId, DateTimeOffset pausedUntil, CancellationToken cancellationToken) =>
        RaisePttAvmNoticeAsync(tenantId, connectionId,
            $"pttavm-partial-inconclusive:{connectionId:N}:{pausedUntil.ToUniversalTime():yyyyMMddHHmmss}", PanelNotificationSeverities.Warning,
            "PttAVM Kısmi Gönderim Duraklatıldı", InconclusivePausedNoticeMessage, cancellationToken);

    internal const string PausedNoticeMessage = "PttAVM'de yalnız değişen varyantı gönderme doğrulanamadı; 7 gün boyunca tüm aile gönderilecek.";

    internal static string UnsafeNoticeMessage(IReadOnlyList<string> productCodes) =>
        $"PttAVM'de {string.Join(", ", productCodes.Take(5))} ürününe yalnız stoğu değişen varyant fiyatsız gönderildi ve kontrol, PttAVM'nin gönderilmeyen varyantları veya fiyatları değiştirdiğini gösterdi. Ürün tüm varyantları, güncel stok ve fiyatlarıyla yeniden gönderiliyor. Bu bağlantıda PttAVM gönderimleri artık hep tüm varyant listesiyle gidiyor.";

    // The bell's notice for a pause, once per pause (its key names the connection and the pause's start).
    private Task RaisePttAvmPartialPausedNoticeAsync(Guid tenantId, Guid connectionId, DateTimeOffset pausedAt, CancellationToken cancellationToken) =>
        RaisePttAvmNoticeAsync(tenantId, connectionId, $"pttavm-partial-paused:{connectionId:N}:{pausedAt.ToUniversalTime():yyyyMMddHHmmss}",
            PanelNotificationSeverities.Warning, "PttAVM Kısmi Gönderim Beklemede", PausedNoticeMessage, cancellationToken);

    // The bell's notice that partial sends were found unsafe: once per connection, as the mark itself is for good.
    private Task RaisePttAvmPartialUnsafeNoticeAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> productCodes, CancellationToken cancellationToken) =>
        RaisePttAvmNoticeAsync(tenantId, connectionId, $"pttavm-partial-unsafe:{connectionId:N}", PanelNotificationSeverities.Error, "PttAVM Kısmi Gönderim Kapatıldı", UnsafeNoticeMessage(productCodes), cancellationToken);

    private async Task RaisePttAvmNoticeAsync(Guid tenantId, Guid connectionId, string key, string severity, string title, string message, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => new { x.PlatformCode, x.DisplayName }).SingleOrDefaultAsync(cancellationToken);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var storeName = Short(connection?.DisplayName, 160);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            VALUES ({Guid.CreateVersion7()}, {tenantId}, NULL, {key}, {severity}, {PanelNotificationCategories.Attention}, {title}, {message},
                NULL, NULL, {connection?.PlatformCode ?? "PTTAVM"}, {storeName}, 1, NULL, {now}, {now}, NULL, NULL)
            ON CONFLICT ("TenantId", "ClientKey") DO NOTHING
            """, cancellationToken);
    }

    // The products read on PTT AVM by code; null when the read failed as a whole (or the port cannot read).
    private async Task<IReadOnlyDictionary<string,
        PttAvmProductStockResult>?> ReadPttAvmProductsAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> productCodes,
            string correlationId, string idempotency, string step, CancellationToken cancellationToken) =>
        (await ReadPttAvmProductsDetailedAsync(tenantId, connectionId, productCodes, correlationId, idempotency, step, cancellationToken)).Reads;

    // The same, with the code the whole read failed with (null when it did not fail, or the port cannot read).
    private async Task<(IReadOnlyDictionary<string, PttAvmProductStockResult>? Reads,
        string? ErrorCode)> ReadPttAvmProductsDetailedAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> productCodes,
        string correlationId, string idempotency, string step, CancellationToken cancellationToken)
    {
        if (inventoryPrice is not IPttAvmProductStockPort reader || productCodes.Count == 0) return (null, null);
        TrackRequest();
        var read = await reader.ReadProductStocksAsync(Context(tenantId, connectionId, correlationId, $"{idempotency}:pttavm-check:{step}"), productCodes, cancellationToken);
        if (!read.IsSuccess) { TrackResultFailure(read.Error); return (null, read.Error?.Code); }
        TrackReceived();
        return (read.Value!.GroupBy(x => x.ProductCode, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase), null);
    }

    private Task<(bool Unsafe, PttAvmPartialVariantState State)> PttAvmPartialStateAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        PttAvmPartialStateStore.ReadAsync(db, tenantId, connectionId, cancellationToken);

    private Task<PttAvmPartialVariantState> UpdatePttAvmPartialStateAsync(Guid tenantId, Guid connectionId, Func<PttAvmPartialVariantState, PttAvmPartialVariantState> change, CancellationToken cancellationToken) =>
        PttAvmPartialStateStore.UpdateAsync(db, tenantId, connectionId, change, cancellationToken);

    private Task<bool> ClaimPttAvmCheckLeaseAsync(Guid tenantId, Guid connectionId, Guid jobId, DateTimeOffset now, CancellationToken cancellationToken) =>
        PttAvmPartialStateStore.ClaimLeaseAsync(db, tenantId, connectionId, jobId, now, cancellationToken);

    private Task ReleasePttAvmCheckLeaseAsync(Guid tenantId, Guid connectionId, Guid jobId, CancellationToken cancellationToken) =>
        PttAvmPartialStateStore.ReleaseLeaseAsync(db, tenantId, connectionId, jobId, cancellationToken);

    private Task MarkPttAvmPartialUnsafeAsync(Guid tenantId, Guid connectionId, string reason, CancellationToken cancellationToken) =>
        PttAvmPartialStateStore.MarkUnsafeAsync(db, tenantId, connectionId, Short(reason, 1024), timeProvider.GetUtcNow(), cancellationToken);
}

// The connection's partial-send state row (integration.sync_cursors, PttAvmPartialVariantPolicy.StateResource). Review of 2 Dec
// 2026: the counters (OpaqueCursor) are read, changed and written back only if the row's version is still the one read, so two
// jobs of the connection never lose each other's change (an exclusion, a count, the lease); a lost race reads again. The unsafe
// mark (LastErrorAt, LastError) is set once and is a column no counter write touches, so it is never lost.
internal static class PttAvmPartialStateStore
{
    private static IQueryable<SyncCursor> Row(AppDbContext db, Guid tenantId, Guid connectionId) =>
        db.SyncCursors.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == PttAvmPartialVariantPolicy.StateResource);

    // Whether partial sends were found unsafe, and the counters.
    public static async Task<(bool Unsafe, PttAvmPartialVariantState State)> ReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var row = await Row(db, tenantId, connectionId).AsNoTracking()
            .Select(x => new { x.OpaqueCursor, x.LastErrorAt })
            .SingleOrDefaultAsync(cancellationToken);
        return (row?.LastErrorAt is not null, PttAvmPartialVariantState.Parse(row?.OpaqueCursor));
    }

    public static async Task<PttAvmPartialVariantState> UpdateAsync(AppDbContext db, Guid tenantId, Guid connectionId, Func<PttAvmPartialVariantState, PttAvmPartialVariantState> change, CancellationToken cancellationToken)
    {
        await EnsureRowAsync(db, tenantId, connectionId, cancellationToken);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var row = await Row(db, tenantId, connectionId).AsNoTracking().Select(x => new { x.OpaqueCursor, x.Version }).SingleAsync(cancellationToken);
            var next = change(PttAvmPartialVariantState.Parse(row.OpaqueCursor));
            var json = next.ToJson();
            if (string.Equals(json, row.OpaqueCursor, StringComparison.Ordinal)) return next;
            var written = await SyncCursorWrites.TrySetCursorAtVersionAsync(Row(db, tenantId, connectionId), row.Version, json, cancellationToken);
            if (written == 1) return next;
        }
        throw new DbUpdateConcurrencyException("PttAVM kısmi gönderim durumu art arda başka bir işle çakıştı; yazılamadı.");
    }

    // One checked request on its way per connection: the lease is taken when no other job holds it, its time ran out, or its
    // job no longer runs (it ended without settling). The same job takes it again on a later attempt.
    public static async Task<bool> ClaimLeaseAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (_, state) = await ReadAsync(db, tenantId, connectionId, cancellationToken);
        Guid? holder = null;
        if (PttAvmPartialVariantPolicy.LeasedToOther(state, jobId, now))
        {
            holder = state.CheckJobId;
            var holderRuns = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == holder
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
            if (holderRuns) return false;
        }
        var claimed = false;
        await UpdateAsync(db, tenantId, connectionId, current =>
        {
            // Another job took the lease since it was looked at: this request goes whole.
            claimed = !PttAvmPartialVariantPolicy.LeasedToOther(current, jobId, now) || current.CheckJobId == holder;
            return claimed ? current with { CheckJobId = jobId, CheckUntil = (now + PttAvmPartialVariantPolicy.CheckLease).ToUniversalTime() } : current;
        }, cancellationToken);
        return claimed;
    }

    public static Task ReleaseLeaseAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, CancellationToken cancellationToken) =>
        UpdateAsync(db, tenantId, connectionId, current => current.CheckJobId == jobId ? current with { CheckJobId = null, CheckUntil = null } : current, cancellationToken);

    // Set once, never cleared by the worker (only a full reset that deletes the row forgets it).
    public static async Task MarkUnsafeAsync(AppDbContext db, Guid tenantId, Guid connectionId, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EnsureRowAsync(db, tenantId, connectionId, cancellationToken);
        var at = now.ToUniversalTime();
        await Row(db, tenantId, connectionId).Where(x => x.LastErrorAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastErrorAt, at).SetProperty(x => x.LastError, reason), cancellationToken);
    }

    private static async Task EnsureRowAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (await Row(db, tenantId, connectionId).AsNoTracking().AnyAsync(cancellationToken)) return;
        await db.SaveChangesAsync(cancellationToken);
        var row = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, Version = 1 };
        db.SyncCursors.Add(row);
        // Another job of the connection may make the row at the same moment (unique per connection and resource). The row is
        // not kept tracked: it is written by version from here on.
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException) { }
        finally { db.Entry(row).State = EntityState.Detached; }
    }
}
