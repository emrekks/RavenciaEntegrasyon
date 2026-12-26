using System.Globalization;
using System.Text.RegularExpressions;

namespace MarketplaceHub.Application;

/// <summary>
/// What an adapter's error says to someone who waits for the answer. The adapters' texts are written for the queue: "işlem yeniden
/// denenecek" is true of a job, which runs again by itself. A call made inside a request is made once and nothing repeats it, so
/// the promise is replaced there by what the caller can do. Jobs keep AdapterError.SafeMessage. A sentence about the panel's own
/// reads ("Okumalar 15 dakika sonra yeniden denenir") is true wherever it is read and stays.
/// </summary>
public static partial class InlineAdapterMessages
{
    public const string OutcomeUnknown = "Sonuç kesinleşmedi; yeniden göndermeden önce güncel durumu kontrol edin.";

    /// <summary>The error for the caller of an inline call. outcomeUnknown: a write that may have reached the marketplace, where
    /// "try again" would be wrong advice.</summary>
    public static string InlineMessage(this AdapterError error, bool outcomeUnknown = false) => Translate(error.SafeMessage, error.RetryAfter, outcomeUnknown);

    /// <summary>The reason alone, for a sentence that says itself what follows.</summary>
    public static string WithoutRetryPromise(this AdapterError error) => Promise().Replace(error.SafeMessage, ".");

    /// <summary>The same for a text already in either form (a job's summary), where the sentence around it gives its own advice.</summary>
    public static string WithoutRetryPromise(this string message) => Advice().Replace(Promise().Replace(message, "."), "");

    public static string Translate(string message, TimeSpan? retryAfter, bool outcomeUnknown = false) =>
        Promise().Replace(message, match => $". {(outcomeUnknown ? OutcomeUnknown : $"Şimdi tamamlanamadı; {When(match.Groups["when"].Value, retryAfter)} yeniden deneyin.")}");

    // The wait the text names, or the one the marketplace asked for when it is long enough to matter.
    private static string When(string promised, TimeSpan? retryAfter)
    {
        if (NamedWait().Match(promised) is { Success: true } named) return named.Value.ToLower(CultureInfo.GetCultureInfo("tr-TR"));
        return retryAfter is { } wait && wait >= TimeSpan.FromMinutes(2)
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Ceiling(wait.TotalMinutes):0} dakika sonra")
            : "birazdan";
    }

    // The last clause up to "yeniden denenecek." or "yeniden denenir.", with the mark or the "ve" that joins it to the reason.
    [GeneratedRegex(@"(?:\s+ve|[;.,])\s+(?![Oo]kumalar\b)(?<when>(?:(?!\sve\s)[^;.,])*?)\byeniden denen(?:ecek|ir)\.", RegexOptions.CultureInvariant)]
    private static partial Regex Promise();

    // What Translate puts in the promise's place.
    [GeneratedRegex(@"\s*Şimdi tamamlanamadı; [^.]*?yeniden deneyin\.", RegexOptions.CultureInvariant)]
    private static partial Regex Advice();

    [GeneratedRegex(@"\d+ dakika sonra|[Ss]üre dolunca", RegexOptions.CultureInvariant)]
    private static partial Regex NamedWait();
}
