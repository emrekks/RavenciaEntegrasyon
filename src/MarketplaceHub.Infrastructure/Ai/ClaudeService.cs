using System.Diagnostics;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Ai;

// Who asks Claude for what: logged with every call (Ayarlar › Yapay Zekâ › Kullanım Kaydı).
public sealed record AiCallContext(Guid TenantId, Guid? UserId, string Feature, string? SubjectType = null, Guid? SubjectId = null, string? SubjectLabel = null);

public sealed record AiSkillRun(ClaudeSkillResult Result, Guid LogId, string Model);

public sealed record AiUsageLogView(Guid Id, DateTimeOffset CreatedAt, string Feature, string FeatureLabel, string? UserName, string? SubjectLabel,
    string Model, long? InputTokens, long? OutputTokens, decimal? CostUsd, string Status, string? Error, int DurationMs);

// List prices per million tokens (Claude API, 10 Dec 2026): input, output, cache read, cache write (5 minutes).
public static class ClaudePricing
{
    private static readonly Dictionary<string, (decimal Input, decimal Output, decimal CacheRead, decimal CacheWrite)> PerMillion = new(StringComparer.Ordinal)
    {
        ["claude-fable-5-2"] = (8m, 40m, 0.20m, 10m),
        ["claude-fable-5-1"] = (10m, 50m, 0.25m, 12.50m),
        ["claude-fable-5"] = (10m, 50m, 1m, 12.50m),
        ["claude-sonnet-5-6"] = (2m, 10m, 0.10m, 2.50m),
        ["claude-sonnet-5-5"] = (2m, 10m, 0.10m, 2.50m),
        ["claude-sonnet-5"] = (2m, 10m, 0.20m, 2.50m),
        ["claude-opus-5-6"] = (4m, 20m, 0.20m, 5m),
        ["claude-opus-5-5"] = (4m, 20m, 0.20m, 5m),
        ["claude-opus-5"] = (5m, 25m, 0.50m, 6.25m),
        ["claude-haiku-5-5"] = (0.10m, 0.50m, 0.01m, 0.125m),
    };

    // Haiku 5.5 charges five times its list price on a request whose prompt, cache included, is over 100,000 tokens.
    private const long LongPrompt = 100_000;
    private const decimal LongPromptFactor = 5m;

    // A model missing from the table is priced at the table's dearest rates, so a typed model name can never take a run
    // out of the daily spend ceiling (AiSpendLimit sums this figure).
    private static readonly (decimal Input, decimal Output, decimal CacheRead, decimal CacheWrite) UnknownModel =
        (PerMillion.Values.Max(x => x.Input), PerMillion.Values.Max(x => x.Output), PerMillion.Values.Max(x => x.CacheRead), PerMillion.Values.Max(x => x.CacheWrite));

    // Null only when the API reported no usage. Code-execution container time is billed separately by Anthropic and is
    // not in this figure.
    public static decimal? CostUsd(string model, ClaudeUsage usage)
    {
        if (usage.InputTokens is null && usage.OutputTokens is null) return null;
        var price = PerMillion.GetValueOrDefault(model, UnknownModel);
        var cost = (usage.InputTokens ?? 0) * price.Input + (usage.OutputTokens ?? 0) * price.Output
            + (usage.CacheReadInputTokens ?? 0) * price.CacheRead + (usage.CacheCreationInputTokens ?? 0) * price.CacheWrite;
        var prompt = (usage.InputTokens ?? 0) + (usage.CacheReadInputTokens ?? 0) + (usage.CacheCreationInputTokens ?? 0);
        if (model == "claude-haiku-5-5" && prompt > LongPrompt) cost *= LongPromptFactor;
        return Math.Round(cost / 1_000_000m, 6);
    }
}

// The shared service every AI feature calls: it loads the key and model from the settings, calls Claude through
// IClaudeClient and writes one usage row per call (feature, who, subject, tokens, cost, outcome). The size chart is
// its first consumer; later features reuse it with their own feature name.
public sealed class ClaudeService(AiSettingsService settings, IClaudeClient client, AppDbContext db, TimeProvider timeProvider, AiSpendLimit? spendLimit = null)
{
    private readonly AiSpendLimit limit = spendLimit ?? new AiSpendLimit(AiSpendLimit.DefaultDailyUsd);

    public static readonly IReadOnlyDictionary<string, string> FeatureLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["CONNECTION_TEST"] = "Bağlantı Sınaması",
        ["SKILL_UPLOAD"] = "Beceri Yükleme",
        ["SIZE_CHART"] = "Beden Tablosu",
    };

    public async Task<AiCredentials> RequireCredentialsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await settings.LoadCredentialsAsync(tenantId, cancellationToken)
        ?? throw new ClaudeException("AI_NOT_CONFIGURED", "Claude API anahtarı kayıtlı değil. Ayarlar › Yapay Zekâ bölümünden girin.", 409);

    public Task<AiCredentials?> CredentialsOrNullAsync(Guid tenantId, CancellationToken cancellationToken) => settings.LoadCredentialsAsync(tenantId, cancellationToken);

    public async Task<string> TestAsync(AiCallContext context, CancellationToken cancellationToken)
    {
        var credentials = await RequireCredentialsAsync(context.TenantId, cancellationToken);
        await Logged(context, credentials.DefaultModel, () => client.TestAsync(credentials.ApiKey, credentials.DefaultModel, cancellationToken), usage => usage, cancellationToken);
        return credentials.DefaultModel;
    }

    // The copy bundled with the panel.
    public Task<AiSettingsView> UploadSkillAsync(AiCallContext context, string correlationId, AiSkillDefinition skill, CancellationToken cancellationToken) =>
        UploadSkillAsync(context, correlationId, skill, new AiSkillBundle(skill.Name, skill.Files, skill.BundleHash), AiUploadedSkillView.Bundled, null, cancellationToken);

    // A skill file the owner chose (fileName) or the bundled copy. It becomes a new version of the skill uploaded before
    // when its SKILL.md name is the same (the Skills API keeps a skill's name); otherwise a new skill. Generation then
    // runs on exactly this version.
    public async Task<AiSettingsView> UploadSkillAsync(AiCallContext context, string correlationId, AiSkillDefinition skill, AiSkillBundle bundle, string source, string? fileName, CancellationToken cancellationToken)
    {
        var credentials = await RequireCredentialsAsync(context.TenantId, cancellationToken);
        var existing = credentials.Skills.GetValueOrDefault(skill.Key);
        // Rows written before the name was kept were the bundled skill, whose name was its key.
        var sameSkill = existing is not null && string.Equals(existing.Name ?? skill.Key, bundle.Name, StringComparison.Ordinal);
        var upload = await Logged(context, "skills-api", () => client.UploadSkillAsync(credentials.ApiKey, $"Ravencia {skill.Title}", bundle.Files, sameSkill ? existing!.SkillId : null, cancellationToken), _ => null, cancellationToken);
        return await settings.RecordSkillAsync(context.TenantId, context.UserId ?? Guid.Empty, correlationId, skill.Key, bundle, source, fileName, upload.Value, cancellationToken);
    }

    public async Task<AiSkillRun> RunSkillAsync(AiCallContext context, AiCredentials credentials, string skillKey, string system, string prompt,
        string effort, int maxTokens, TimeSpan timeout, CancellationToken cancellationToken, IReadOnlyList<ClaudeImage>? images = null)
    {
        if (!credentials.Skills.TryGetValue(skillKey, out var skill))
            throw new ClaudeException("AI_SKILL_MISSING", "Beceri henüz yüklenmedi. Ayarlar › Yapay Zekâ bölümünde \"Beceriyi Yükle\" düğmesine basın.", 409);
        await EnsureWithinSpendLimitAsync(context.TenantId, cancellationToken);
        var model = credentials.DefaultModel;
        var run = await Logged(context, model,
            () => client.RunSkillAsync(new ClaudeSkillRequest(credentials.ApiKey, model, skill.SkillId, skill.Version, system, prompt, effort, maxTokens, timeout, images), cancellationToken),
            result => result.Usage, cancellationToken);
        return new(run.Value, run.LogId, model);
    }

    // API-GUVENLIK-3: a skill run is refused before it reaches Claude once the tenant's runs of the last 24 hours have
    // cost the daily ceiling (AiSpendLimit).
    private async Task EnsureWithinSpendLimitAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (!limit.Enabled) return;
        var since = timeProvider.GetUtcNow().Subtract(AiSpendLimit.Window).ToUniversalTime();
        var spent = await db.AiUsageLogs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.CreatedAt >= since && x.CostUsd != null)
            .SumAsync(x => x.CostUsd ?? 0m, cancellationToken);
        if (spent >= limit.DailyUsd)
            throw new ClaudeException("AI_BUDGET_EXCEEDED",
                $"Yapay zekâ için günlük harcama sınırına ulaşıldı (son 24 saatte {spent:0.00} USD / {limit.DailyUsd:0.00} USD). Sınır dolduğu için yeni çizim başlatılmadı; daha sonra tekrar deneyin.", 429);
    }

    // A usage row by its id, named by the call's tenant too (MarkFailedAsync; ARC-011): the row was written under that tenant.
    internal static IQueryable<AiUsageLog> UsageLogOf(AppDbContext db, Guid tenantId, Guid logId) => db.AiUsageLogs.Where(x => x.TenantId == tenantId && x.Id == logId);

    public Task<byte[]> DownloadFileAsync(AiCredentials credentials, string fileId, long maxBytes, CancellationToken cancellationToken) =>
        client.DownloadFileAsync(credentials.ApiKey, fileId, maxBytes, cancellationToken);

    // A call that succeeded at the API but whose result the feature refused (no image, wrong numbers): the row says so.
    // Written straight to the row (not through the tracked changes): the failure may be the context's own save (D4).
    public async Task MarkFailedAsync(Guid tenantId, Guid logId, string error, CancellationToken cancellationToken, string status = "FAILED")
    {
        var text = Short(error);
        await UsageLogOf(db, tenantId, logId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status).SetProperty(x => x.Error, text), cancellationToken);
    }

    public async Task<IReadOnlyList<AiUsageLogView>> RecentAsync(Guid tenantId, int limit, CancellationToken cancellationToken)
    {
        var rows = await (from log in db.AiUsageLogs.AsNoTracking()
                          join user in db.Users.AsNoTracking() on log.UserId equals user.Id into users
                          from user in users.DefaultIfEmpty()
                          where log.TenantId == tenantId
                          orderby log.CreatedAt descending, log.Id descending
                          select new { log, UserName = user == null ? null : user.DisplayName }).Take(Math.Clamp(limit, 1, 200)).ToListAsync(cancellationToken);
        return rows.Select(row =>
            new AiUsageLogView(row.log.Id, row.log.CreatedAt, row.log.Feature, FeatureLabels.GetValueOrDefault(row.log.Feature, row.log.Feature),
                row.UserName, row.log.SubjectLabel, row.log.Model, row.log.InputTokens, row.log.OutputTokens, row.log.CostUsd, row.log.Status,
                row.log.Error, row.log.DurationMs))
            .ToList();
    }

    private async Task<(T Value, Guid LogId)> Logged<T>(AiCallContext context, string model, Func<Task<T>> call, Func<T, ClaudeUsage?> usageOf, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var value = await call();
            var id = await LogAsync(context, model, usageOf(value), "SUCCEEDED", null, watch.ElapsedMilliseconds, cancellationToken);
            return (value, id);
        }
        catch (ClaudeException exception)
        {
            await LogAsync(context, model, exception.Usage, exception.Code == ClaudeClient.CancelledCode ? CancelledStatus : "FAILED", exception.Message, watch.ElapsedMilliseconds, CancellationToken.None);
            throw;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            // D4: a call the user abandoned is logged as cancelled, not as a timeout or not at all.
            await LogAsync(context, model, null, CancelledStatus, "İstek iptal edildi; Claude çağrısı yarıda bırakıldı.", watch.ElapsedMilliseconds, CancellationToken.None);
            throw new ClaudeException(ClaudeClient.CancelledCode, "İstek iptal edildi; Claude çağrısı yarıda bırakıldı.", 400, inner: exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await LogAsync(context, model, null, "FAILED", exception.Message, watch.ElapsedMilliseconds, CancellationToken.None);
            throw;
        }
    }

    public const string CancelledStatus = "CANCELLED";

    private async Task<Guid> LogAsync(AiCallContext context, string model, ClaudeUsage? usage, string status, string? error, long elapsedMs, CancellationToken cancellationToken)
    {
        var row = new AiUsageLog
        {
            Id = Guid.CreateVersion7(),
            TenantId = context.TenantId,
            UserId = context.UserId,
            Feature = context.Feature,
            SubjectType = context.SubjectType,
            SubjectId = context.SubjectId,
            SubjectLabel = context.SubjectLabel is { Length: > 200 } label ? label[..200] : context.SubjectLabel,
            Model = model.Length <= 80 ? model : model[..80],
            InputTokens = usage?.InputTokens,
            OutputTokens = usage?.OutputTokens,
            CacheReadInputTokens = usage?.CacheReadInputTokens,
            CacheCreationInputTokens = usage?.CacheCreationInputTokens,
            CostUsd = usage is null ? null : ClaudePricing.CostUsd(model, usage),
            Status = status,
            Error = error is null ? null : Short(error),
            DurationMs = (int)Math.Min(elapsedMs, int.MaxValue),
            CreatedAt = timeProvider.GetUtcNow()
        };
        db.AiUsageLogs.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        return row.Id;
    }

    private static string Short(string value) => value.Length <= 500 ? value : value[..500];
}
