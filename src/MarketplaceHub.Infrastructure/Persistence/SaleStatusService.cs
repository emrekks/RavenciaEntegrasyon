using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Satışa Aç / Satışa Kapat" on one marketplace (SaleStatusContracts): the window's counts and the one job a confirmed click
// queues. Nothing here reaches a marketplace; the job does (SaleStatusJobService), after the same checks again.
public sealed class SaleStatusService(AppDbContext db, IConfiguration configuration, TimeProvider timeProvider) : ISaleStatusService
{
    public const string AuditAction = "SALE_STATUS_REQUESTED";
    private const string NothingToChangeCode = "SALE_STATUS_NOTHING_TO_CHANGE";
    // The panel's own ceiling for one request, not a marketplace's: Pazarama opens and closes barcode by barcode in its read quota
    // (about 24 a minute), so this many take under two hours there.
    internal const int MaxCodes = 2500;

    public async Task<ServiceResult<SaleStatusPreview>> PreviewAsync(Guid tenantId, SaleStatusPreviewRequest request, CancellationToken cancellationToken)
    {
        var scope = new SaleStatusScope(db);
        var selection = await scope.SelectAsync(tenantId, request.ProductIds, cancellationToken);
        if (!selection.Succeeded) return ServiceResult<SaleStatusPreview>.Fail(selection.Error!.Code, selection.Error.Message, selection.Error.Status);
        var codes = SaleStatusPlatforms.All.Select(platform => platform.Code).ToArray();
        var connections = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && codes.Contains(x.PlatformCode))
            .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var views = new List<SaleStatusConnection>();
        foreach (var connection in connections)
        {
            var platform = SaleStatusPlatforms.Of(connection.PlatformCode)!;
            var refusal = await RefusalAsync(connection, cancellationToken);
            var read = await scope.ReadAsync(tenantId, connection.Id, platform, selection.Value!, cancellationToken);
            var waiting = await scope.WaitingAsync(tenantId, connection.Id, timeProvider.GetUtcNow(), cancellationToken);
            views.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, refusal is null, refusal?.Message, platform.WholeFamily, platform.PausesPriceStock, platform.ReportsSaleState,
                read.NotLinked.Count, Plan(platform, selection.Value!, read, waiting, close: false).View, Plan(platform, selection.Value!, read, waiting, close: true).View,
                platform.ClosesByArchive, read.WithoutCode, platform.ClosesAsDraft, platform.StockBeforeOpening, platform.CodeLabel));
        }
        return ServiceResult<SaleStatusPreview>.Ok(new(selection.Value!.Models.Count, selection.Value.CardCount, views));
    }

    public async Task<ServiceResult<Guid>> EnqueueAsync(Guid tenantId, Guid actorUserId, SaleStatusCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == command.ConnectionId, cancellationToken);
        if (connection is null || SaleStatusPlatforms.Of(connection.PlatformCode) is not { } platform)
            return ServiceResult<Guid>.Fail("SALE_STATUS_UNSUPPORTED", "Bu mağazada ürünler panelden satışa açılıp kapatılamıyor.", 422);
        if (await RefusalAsync(connection, cancellationToken) is { } refusal) return ServiceResult<Guid>.Fail(refusal.Code, refusal.Message, 422);
        var scope = new SaleStatusScope(db);
        var selected = await scope.SelectAsync(tenantId, command.ProductIds, cancellationToken);
        if (!selected.Succeeded) return ServiceResult<Guid>.Fail(selected.Error!.Code, selected.Error.Message, selected.Error.Status);
        var selection = selected.Value!;
        var request = RequestOf((command.ProductIds ?? []).Where(id => id != Guid.Empty).Distinct().Order().Select(id => id.ToString("N")));
        if (await ReplayAsync(tenantId, connection, command.Close, request, idempotencyKey, cancellationToken) is { } replay) return replay;
        var read = await scope.ReadAsync(tenantId, connection.Id, platform, selection, cancellationToken);
        var waiting = await scope.WaitingAsync(tenantId, connection.Id, timeProvider.GetUtcNow(), cancellationToken);
        var plan = Plan(platform, selection, read, waiting, command.Close);
        if (plan.Changes.Count == 0)
        {
            // The same click again, or a selection already on its way: the job that carries it answers.
            if (plan.WaitingJobId is { } running) return ServiceResult<Guid>.Ok(running);
            return ServiceResult<Guid>.Fail(NothingToChangeCode, NothingToChange(connection.DisplayName, read, plan.View, command.Close), 409);
        }
        if (command.Expected is { } shown && shown != new SaleStatusExpected(plan.View.Models, plan.View.Cards + plan.View.ExtraCards, plan.View.Variants))
            return ServiceResult<Guid>.Fail("SALE_STATUS_CHANGED", $"{connection.DisplayName}: seçimdeki ürünlerin eşleşmesi ya da durumu siz onaylamadan önce değişti; bir şey gönderilmedi. Yeni sayıları kontrol edip yeniden onaylayın.", 409);
        var units = plan.Changes.Select(target => target.Unit).ToList();
        if (units.Sum(unit => unit.Codes.Count) > MaxCodes)
            return ServiceResult<Guid>.Fail("SALE_STATUS_TOO_MANY", $"{connection.DisplayName}: seçimde {units.Sum(unit => unit.Codes.Count)} barkod var; panel bir istekte en fazla {MaxCodes} barkod gönderir. Seçimi küçültün.", 422);
        return await QueueAsync(tenantId, actorUserId, connection, units, command.Close, plan.View, request, idempotencyKey, correlationId, cancellationToken);
    }

    // The barcode panel on a connection's page (Pazarama): the barcodes as typed, whatever their state, one unit per card. Only a
    // marketplace whose links keep the barcode as their own id takes it (a Trendyol link keeps its variantId there).
    internal async Task<ServiceResult<Guid>> EnqueueBarcodesAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, IReadOnlyList<string> barcodes, bool close, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || SaleStatusPlatforms.Of(connection.PlatformCode) is not { WholeFamily: false, LinkCode: SaleStatusLinkCode.ExternalId } platform)
            return ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", "Satışa açma/kapatma için barkodla çalışan aktif bir mağaza bağlantısı gerekir.", 422);
        if (await RefusalAsync(connection, cancellationToken) is { } refusal) return ServiceResult<Guid>.Fail(refusal.Code, refusal.Message, 422);
        var normalized = barcodes.Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (normalized.Count is < 1 or > SaleStatusScope.MaxCodesPerUnit) return ServiceResult<Guid>.Fail("VALIDATION_FAILED", "Bir istekte 1-100 barkod gönderilebilir.", 422);
        // K28: the stored barcode may differ in case from the one sent; compare upper-cased on both sides.
        var upperBarcodes = normalized.Select(code => code.ToUpperInvariant()).ToArray();
        var linked = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                            join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                            where link.TenantId == tenantId && link.ConnectionId == connectionId && upperBarcodes.Contains(link.ExternalId.Trim().ToUpper())
                            select new { Code = link.ExternalId.Trim().ToUpper(), variant.ProductId, variant.ModelCode }).ToListAsync(cancellationToken);
        var cardOf = linked.GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var unknown = normalized.Where(code => !cardOf.ContainsKey(code)).ToList();
        if (unknown.Count > 0)
            return ServiceResult<Guid>.Fail($"{platform.Code}_BARCODE_NOT_LINKED",
                $"Şu barkodlar panelde bir varyanta bağlı değil: {string.Join(", ", unknown.Take(5))}{(unknown.Count > 5 ? " …" : "")}. Önce {connection.DisplayName} ürün eşleştirmesini çalıştırın.", 404);
        var request = RequestOf(upperBarcodes);
        if (await ReplayAsync(tenantId, connection, close, request, idempotencyKey, cancellationToken) is { } replay) return replay;
        // K1: the same barcodes asked again while a job for them waits get that job back.
        var waiting = (await new SaleStatusScope(db).WaitingAsync(tenantId, connectionId, timeProvider.GetUtcNow(), cancellationToken)).Where(x => x.Close == close).ToList();
        if (waiting.GroupBy(x => x.JobId).FirstOrDefault(job => normalized.All(code => job.Any(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)))) is { } open)
            return ServiceResult<Guid>.Ok(open.Key);
        var units = normalized.GroupBy(code => cardOf[code].ProductId)
            .Select(group => new SaleStatusUnit($"{group.Key:N}", cardOf[group.First()].ModelCode?.Trim() is { Length: > 0 } model ? model : group.First(), [.. group], group.First(), [group.Key]))
            .OrderBy(unit => unit.Codes[0], StringComparer.Ordinal).ToList();
        return await QueueAsync(tenantId, actorUserId, connection, units, close, new(units.Select(unit => unit.Label).Distinct().Count(), units.Count, normalized.Count, 0, 0, 0, 0, null), request, idempotencyKey, correlationId, cancellationToken);
    }

    private async Task<ServiceResult<Guid>> QueueAsync(Guid tenantId, Guid? actorUserId, PlatformConnection connection, IReadOnlyList<SaleStatusUnit> units, bool close, SaleStatusDirection counts,
        string request, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var platform = SaleStatusPlatforms.Of(connection.PlatformCode)!;
        var shown = units.SelectMany(unit => platform.WholeFamily ? [unit.ReadCode] : unit.Codes).Order(StringComparer.Ordinal).ToList();
        var dedup = $"{Prefix(connection, close)}{Hash(string.Join('|', shown))}";
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connection.Id, MarketplaceJobTypes.ProductArchive,
            JsonSerializer.Serialize(new SaleStatusJobPayload(jobId, shown, close, now, units)), $"{dedup}:{jobId:N}", correlationId, now)
        {
            Id = jobId,
            EffectIdempotencyKey = $"{dedup}{request}:{Hash(idempotencyKey.Trim())}",
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductArchive, userInitiated: true),
            TriggerType = "user",
            MaxAttempts = 3,
            CreatedAt = now
        });
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = AuditAction,
            TargetType = "PlatformConnection",
            TargetId = connection.Id.ToString("D"),
            Reason = $"{connection.DisplayName}: {counts.Models} model, {counts.Cards + counts.ExtraCards} kart, {counts.Variants} varyant satışa {(close ? "kapatma" : "açma")} istendi",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<Guid>.Ok(jobId);
    }

    private static string Prefix(PlatformConnection connection, bool close) => $"{connection.PlatformCode.ToLowerInvariant()}-sale:{connection.Id:N}:{close}:";

    // What the owner asked for (the selected cards, or the typed barcodes) as a mark in the job's key. The codes that go differ from
    // it: a card already on or off sale is left out, so they cannot tell a repeat of the press from another request.
    private const string RequestMark = ":r";
    internal static string RequestOf(IEnumerable<string> asked) => $"{RequestMark}{Hash(string.Join('|', asked))[..16]}";

    // The same press again (its Idempotency-Key) answers with the job it queued, whatever became of it; the key of another
    // selection is refused. A job queued before the mark existed carries none and answers as it did.
    private async Task<ServiceResult<Guid>?> ReplayAsync(Guid tenantId, PlatformConnection connection, bool close, string request, string idempotencyKey, CancellationToken cancellationToken)
    {
        var prefix = Prefix(connection, close);
        var suffix = $":{Hash(idempotencyKey.Trim())}";
        var held = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductArchive && x.EffectIdempotencyKey.StartsWith(prefix) && x.EffectIdempotencyKey.EndsWith(suffix))
            .Select(x => new { x.Id, x.EffectIdempotencyKey }).FirstOrDefaultAsync(cancellationToken);
        if (held is null) return null;
        return held.EffectIdempotencyKey.Contains(RequestMark, StringComparison.Ordinal) && !held.EffectIdempotencyKey.EndsWith(request + suffix, StringComparison.Ordinal)
            ? SalesResults.KeyConflict<Guid>("satış durumu isteği") : ServiceResult<Guid>.Ok(held.Id);
    }

    internal sealed record Decided(SaleStatusDirection View, IReadOnlyList<SaleStatusScope.Target> Changes, Guid? WaitingJobId);

    // Each selected model once: it changes (one of its units is not known to be there already), its request is on its way, it is
    // there already, or it cannot be asked.
    internal static Decided Plan(SaleStatusPlatform platform, SaleStatusScope.Selection selection, SaleStatusScope.Scope scope, IReadOnlyList<(Guid JobId, string Code, bool Close)> waiting, bool close)
    {
        var desired = PanelSaleRequests.Of(close);
        // The last word on a code counts: a later job for the other direction makes an earlier one's promise void.
        var asked = waiting.GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        bool Waits(SaleStatusScope.Target target) => target.Unit.Codes.All(code => asked.TryGetValue(code, out var job) && job.Close == close);
        bool AskedOtherwise(SaleStatusScope.Target target) => target.Unit.Codes.Any(code => asked.TryGetValue(code, out var job) && job.Close != close);
        var blocked = scope.Targets.Where(target => !close && target.OpenBlocked).ToHashSet();
        var waits = scope.Targets.Where(target => !blocked.Contains(target) && Waits(target)).ToHashSet();
        var changes = scope.Targets.Where(target => !blocked.Contains(target) && !waits.Contains(target) && (target.State != desired || AskedOtherwise(target))).ToList();
        int changeModels = 0, waitModels = 0, alreadyModels = 0, blockedModels = 0, withoutNumber = 0;
        foreach (var model in selection.Models.Where(model => !scope.NotLinked.Contains(model.Index)))
        {
            if (changes.Any(target => target.Models.Contains(model.Index))) changeModels++;
            else if (waits.Any(target => target.Models.Contains(model.Index))) waitModels++;
            else if (blocked.Any(target => target.Models.Contains(model.Index))) blockedModels++;
            else if (scope.WithoutNumber.Contains(model.Index)) withoutNumber++;
            else alreadyModels++;
        }
        var reason = string.Join(" ", new[]
        {
            blockedModels > 0 ? "Panelde taslak ya da satışa kapalı olan ürün pazaryerinde açılmaz; önce panelde satışa açın." : null,
            withoutNumber > 0 ? $"Ürünün {MarketplaceDisplayNames.Of(platform.Code, platform.Code)} {platform.CodeLabel} panelde yok; Platformdan Ürün Çek ile eşleştirin." : null
        }.OfType<string>());
        return new(new(changeModels, changes.Sum(target => target.SelectedCards), changes.Sum(target => target.Variants), changes.Sum(target => target.ExtraCards), waitModels, alreadyModels,
            blockedModels + withoutNumber, reason.Length > 0 ? reason : null), changes, waits.Count > 0 ? asked[waits.First().Unit.Codes[0]].JobId : null);
    }

    private static string NothingToChange(string store, SaleStatusScope.Scope scope, SaleStatusDirection counts, bool close)
    {
        var parts = new List<string>();
        if (counts.AlreadyModels > 0) parts.Add($"{counts.AlreadyModels} model zaten satışa {(close ? "kapalı" : "açık")}");
        if (scope.NotLinked.Count > 0) parts.Add($"{scope.NotLinked.Count} model bu mağazaya bağlı değil");
        // One sentence for the counts (no " · ", owner 18 Dec 2026); the blocked reason keeps its own advice after it.
        var head = $"{store}: satışa {(close ? "kapatılacak" : "açılacak")} ürün yok{(parts.Count > 0 ? $"; {string.Join(", ", parts)}" : "")}.";
        return counts.BlockedModels > 0 ? $"{head} {counts.BlockedReason}" : head;
    }

    // Why the store takes no sale-status request now: passive, its writes off, or (PTT AVM) its manual writes off. The job asks
    // the same switches again before every slice.
    private async Task<(string Code, string Message)?> RefusalAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        if (!IntegrationRuntimePolicy.IsManualProductWriteReady(connection)) return ("ACTIVE_CONNECTION_REQUIRED", NotReadyMessage(connection.DisplayName));
        var switches = new JobWriteSwitches(db, configuration);
        if (!switches.WritesEnabled(connection.SettingsJson)) return ("EXTERNAL_WRITES_DISABLED", $"{connection.DisplayName} mağazasına gönderim kapalı; Entegrasyonlar sayfasındaki dış yazma anahtarını açın.");
        if (PttAvmManualWritePolicy.Applies(connection.PlatformCode) && !await switches.PttAvmManualWritesAllowedAsync(connection.TenantId, connection.Id, cancellationToken))
            return (PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage);
        return null;
    }

    private static string NotReadyMessage(string store) => $"Satışa açma/kapatma için {store} bağlantısı aktif olmalı.";

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
