using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// "İlan sayfa boyutu denemesi" (owner, 22 Dec 2026): does Hepsiburada answer more than 10 listings a request? The offline
// OpenAPI (getListings) gives `limit` a default of 10 and no maximum. The first 100 listings are read at 10, at 50 and at
// 100 a page (at most 13 GET reads in the shared listing bucket) and the listing codes are compared, order included. A size
// is accepted only when the answer names it back, fills the page and gives the very same listings in the same order; the
// largest accepted one becomes the size of the next listing walks (HepsiburadaListingPageSizes). Nothing is written to
// Hepsiburada, the catalogue, the links or the offers.
public sealed class HepsiburadaListingPageProbe(
    HepsiburadaHttpClient client,
    HepsiburadaAuthenticationHandler authentication,
    HepsiburadaListingPageSizes sizes,
    IOptions<HepsiburadaOptions> options,
    TimeProvider timeProvider,
    ILogger<HepsiburadaListingPageProbe> logger)
{
    internal const int Window = 100;
    internal static readonly int[] Sizes = [10, 50, 100];
    // Inside the request's server budget (60 s), so the result is still recorded.
    internal TimeSpan ProbeBudget { get; init; } = TimeSpan.FromSeconds(50);

    public const string Proven = "PROVEN";
    public const string StaysAtTen = "STAYS_AT_TEN";
    public const string Unclear = "UNCLEAR";
    public const string NotRun = "NOT_RUN";

    public const string Accepted = "ACCEPTED";
    public const string Refused = "REFUSED";
    public const string Capped = "CAPPED";
    public const string Different = "DIFFERENT";
    public const string TooFew = "TOO_FEW_LISTINGS";
    // Answers nothing about the size: a size proven before keeps its standing.
    public const string NoAnswer = "NO_ANSWER";

    // Null: not a Hepsiburada connection of this tenant.
    public async Task<HepsiburadaListingPageProbeResult?> RunAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await sizes.AppliesToAsync(tenantId, connectionId, cancellationToken)) return null;
        var startedAt = timeProvider.GetUtcNow();
        var before = await sizes.SizeAsync(tenantId, connectionId, cancellationToken);
        var account = await authentication.LoadAsync(tenantId, connectionId, cancellationToken);
        if (account is null)
            return Logged(connectionId, new(NotRun, "Hepsiburada bağlantı bilgileri okunamadı. Deneme yapılmadı.", Used(before), Used(before), [], startedAt));

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ProbeBudget);
        var attempts = new List<HepsiburadaListingPageProbeAttempt>();
        IReadOnlyList<string>? baseline = null;
        int? baselineTotal = null;
        foreach (var size in Sizes)
        {
            if (size > Sizes[0] && baseline is null)
            {
                attempts.Add(new(size, NoAnswer, 0, null, null, null, 0, 0, "10'luk okuma tamamlanmadığı için denenmedi."));
                continue;
            }
            var (attempt, codes) = await ReadAsync(account, size, baseline, baselineTotal, budget.Token, cancellationToken);
            attempts.Add(attempt);
            if (size == Sizes[0] && attempt.Outcome == Accepted) (baseline, baselineTotal) = (codes, attempt.Total);
        }

        var after = Decide(attempts, before);
        // Only a probe that learned something is recorded; an unclear one leaves the earlier record as it is.
        var learned = attempts.Any(x => x.Size > HepsiburadaListingPageSizes.Safe && x.Outcome != NoAnswer);
        if (learned) await sizes.SaveAsync(tenantId, connectionId, after, HepsiburadaListingPageSizes.ProbeSource, string.Join("; ", attempts.Select(x => x.Line())), cancellationToken);
        var verdict = !learned ? Unclear : after > HepsiburadaListingPageSizes.Safe ? Proven : StaysAtTen;
        return Logged(connectionId, new(verdict, Summary(verdict, Used(after)), Used(before), Used(after), attempts, startedAt));
    }

    // False: not a Hepsiburada connection of this tenant.
    public async Task<bool> ResetAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await sizes.AppliesToAsync(tenantId, connectionId, cancellationToken)) return false;
        await sizes.SaveAsync(tenantId, connectionId, HepsiburadaListingPageSizes.Safe, HepsiburadaListingPageSizes.ResetSource, null, cancellationToken);
        return true;
    }

    // The largest size this probe accepted, or the size proven before when this probe got no answer about it.
    internal static int Decide(IReadOnlyList<HepsiburadaListingPageProbeAttempt> attempts, int before) =>
        attempts.Where(x => x.Outcome == Accepted || x.Outcome == NoAnswer && x.Size == before).Select(x => x.Size).DefaultIfEmpty(HepsiburadaListingPageSizes.Safe).Max();

    private int Used(int size) => Math.Clamp(Math.Min(size, options.Value.ListingPageSize), 1, HepsiburadaListingPageSizes.Largest);

    private async Task<(HepsiburadaListingPageProbeAttempt Attempt, IReadOnlyList<string> Codes)> ReadAsync(HepsiburadaRequestContext account, int size, IReadOnlyList<string>? baseline, int? baselineTotal,
        CancellationToken budget, CancellationToken caller)
    {
        var watch = Stopwatch.StartNew();
        var codes = new List<string>();
        var requests = 0;
        int? echoedLimit = null, total = null;
        HepsiburadaListingPageProbeAttempt Ended(string outcome, int? status, string? note) => new(size, outcome, requests, status, echoedLimit, total, codes.Count, watch.ElapsedMilliseconds, note);
        try
        {
            while (true)
            {
                var offset = codes.Count;
                requests++;
                var response = await HepsiburadaListingWalk.GetAsync(client, account, offset, size, budget);
                using var document = response.Value;
                if (!response.IsSuccess)
                    return (Ended(HepsiburadaListingWalk.SizeRefused(response.Error) ? Refused : NoAnswer, response.Error!.HttpStatus, response.Error.SafeMessage), codes);
                var root = document!.RootElement;
                var (items, answeredTotal) = HepsiburadaJsonMapper.ListingPage(root);
                var echo = HepsiburadaListingWalk.ListingEcho(root);
                echoedLimit = echo.Limit;
                if (answeredTotal is not { } count) return (Ended(NoAnswer, 200, "Yanıtta toplam ilan sayısı yok."), codes);
                if ((baselineTotal ?? total) is { } known && known != count)
                {
                    total = count;
                    return (Ended(NoAnswer, 200, "Liste deneme sırasında değişti; daha sonra yeniden deneyin."), codes);
                }
                total = count;
                if (echo.Offset is { } echoedOffset && echoedOffset != offset) return (Ended(Different, 200, $"{offset}. sıradan istendi, yanıt {echoedOffset}. sırayı söylüyor."), codes);
                if (size > HepsiburadaListingPageSizes.Safe && count < size) return (Ended(TooFew, 200, "Mağazadaki ilan sayısı bu boyutu sınamaya yetmiyor."), codes);
                codes.AddRange(items.Select(item => HepsiburadaJsonMapper.Product(item).ExternalVariantId ?? ""));
                if (size > HepsiburadaListingPageSizes.Safe && echoedLimit != size)
                    return (Ended(Capped, 200, $"{size} istendi, yanıt sayfa boyutunu {echoedLimit?.ToString(CultureInfo.InvariantCulture) ?? "yok"} olarak söylüyor."), codes);
                if (items.Count != Math.Min(size, count - offset)) return (Ended(Capped, 200, $"{size} istendi, {items.Count} ilan geldi."), codes);
                if (codes.Count >= Math.Min(Window, count)) break;
            }
        }
        catch (JsonException) { return (Ended(NoAnswer, 200, "Yanıt beklenen sayfa biçiminde değil."), codes); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { return (Ended(NoAnswer, null, "Denemenin toplam süresi doldu."), codes); }

        if (codes.Distinct(StringComparer.Ordinal).Count() != codes.Count) return (Ended(Different, 200, "Aynı ilan iki kez geldi."), codes);
        if (baseline is not null && !codes.SequenceEqual(baseline, StringComparer.Ordinal))
            return (Ended(Different, 200, codes.ToHashSet(StringComparer.Ordinal).SetEquals(baseline) ? "İlanlar aynı, sırası farklı." : "10'luk okumadan farklı ilanlar geldi."), codes);
        return (Ended(Accepted, 200, null), codes);
    }

    private static string Summary(string verdict, int used) => verdict switch
    {
        Proven => $"Hepsiburada büyük sayfayı kabul etti. Bundan sonra başlayan ilan okumaları {used} ilanlık sayfayla yapılır; süren okuma kendi boyutuyla biter.",
        StaysAtTen => "Hepsiburada büyük sayfayı doğru yanıtlamadı. İlan okuması 10'luk sayfayla sürer.",
        _ => $"Deneme sonuç vermedi; sayfa boyutu değişmedi ({used}). Daha sonra yeniden deneyin."
    };

    private HepsiburadaListingPageProbeResult Logged(Guid connectionId, HepsiburadaListingPageProbeResult result)
    {
        logger.LogInformation("HEPSIBURADA_LISTING_PAGE_PROBE ConnectionId: {ConnectionId}, {Result}", connectionId, result.AuditReason());
        return result;
    }
}

// The reads at one page size. Received: the listings read; EchoedLimit and Total as the last answer named them.
public sealed record HepsiburadaListingPageProbeAttempt(int Size, string Outcome, int Requests, int? HttpStatus, int? EchoedLimit, int? Total, int Received, long ElapsedMs, string? Note)
{
    internal string Line() => string.Create(CultureInfo.InvariantCulture,
        $"{Size}: {Outcome} HTTP {HttpStatus?.ToString(CultureInfo.InvariantCulture) ?? "-"}, istek {Requests}, limit {EchoedLimit?.ToString(CultureInfo.InvariantCulture) ?? "-"}, "
        + $"toplam {Total?.ToString(CultureInfo.InvariantCulture) ?? "-"}, ilan {Received}, {ElapsedMs} ms");
}

// PageSizeBefore / PageSize: what a listing walk asked for before the probe and asks for after it.
public sealed record HepsiburadaListingPageProbeResult(string Verdict, string Summary, int PageSizeBefore, int PageSize, IReadOnlyList<HepsiburadaListingPageProbeAttempt> Attempts, DateTimeOffset StartedAt)
{
    // The audit log line (512 characters at most).
    public string AuditReason()
    {
        var line = $"{Verdict} | sayfa {PageSizeBefore} > {PageSize} | {string.Join("; ", Attempts.Select(x => x.Line()))}";
        return line.Length <= 512 ? line : line[..511] + "…";
    }
}
