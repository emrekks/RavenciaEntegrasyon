using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-007 F3 review (10 Dec 2026): the secret values of one inline run (the keys typed in the credential form, the keys saved for the
// connection) and the mask that replaces them in what the run writes into the queue (InlineJobRunner: the job's and its attempt's
// error summary). A marketplace's refusal can quote what it was sent; the caller is still answered with the text as it came, but the
// queue's copy never holds a key. Values shorter than four characters are skipped (a mask over "a" or "1" would only blank out text).
//
// A key is masked in every form it can come back in: as typed, as the save normalises it (the same functions Rotate uses), URL-escaped,
// Base64, JSON-escaped, and inside the Basic pair the adapters send (Base64 of "first:second"; for Hepsiburada also with the store id,
// which it tries as the user name). Nothing is decoded and no pattern is matched: each form is an exact text, longest first.
internal static class InlineRunSecrets
{
    public const string Mask = "***";
    private const int MinimumLength = 4;

    // The secret forms of one run: the keys of the credential form (when it is a credential save) and the connection's saved ones.
    public static async Task<RunSecrets> ForRunAsync(
        AppDbContext db, IDataProtectionProvider protection, ILogger logger, Guid tenantId, Guid connectionId, CredentialCommand? typed, CancellationToken cancellationToken)
    {
        var values = new List<string?>();
        var pairs = new List<(string? First, string? Second)>();
        var storeId = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.ExternalStoreId).FirstOrDefaultAsync(cancellationToken);
        if (typed is not null) AddTyped(typed, values, pairs);
        var unreadable = await AddSavedAsync(db, protection, logger, tenantId, connectionId, values, pairs, cancellationToken);
        return new RunSecrets(Forms(values, pairs, storeId), unreadable);
    }

    // The secret forms of a run, and whether the connection has a saved credential that could not be read (the query failed, or its key ring
    // is broken). A connection without any saved credential is not unreadable: there is nothing to mask. When it is unreadable the keys are
    // unknown, so the text cannot be masked and is not written as it came (Masked).
    internal sealed record RunSecrets(IReadOnlyCollection<string> Forms, bool SavedUnreadable);

    // The error text a run writes into the queue: the text with every known secret masked, or, when the saved credential could not be read,
    // a fixed sentence (the error code stays with the caller).
    public static string? Masked(string? text, RunSecrets secrets) =>
        string.IsNullOrEmpty(text) ? text : secrets.SavedUnreadable ? JobErrorMask.Hidden : Masked(text, secrets.Forms);

    // The text with every secret replaced by the mask (longest first, so a key inside a longer key is masked whole).
    public static string? Masked(string? text, IReadOnlyCollection<string> secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets.Count == 0) return text;
        foreach (var secret in secrets.OrderByDescending(x => x.Length))
            text = text.Replace(secret, Mask, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    // The form's values as typed, and as the save normalises them: N11CredentialFormat for the n11, Pazarama and PttAVM user names,
    // PttAvmPasswordValue for the PttAVM password, a trim for the Hepsiburada, Shopify and E-Faturam values (MarketplaceConnectionService.RotateCredentialAsync).
    private static void AddTyped(CredentialCommand command, List<string?> values, List<(string? First, string? Second)> pairs)
    {
        var raw = new[] { command.ApiKey, command.ApiSecret, command.Email, command.Password, command.ShopifyAccessToken, command.ShopifyClientId, command.ShopifyClientSecret,
            command.HepsiburadaServiceKey, command.PttAvmUsername, command.PttAvmPassword };
        foreach (var value in raw)
        {
            values.Add(value);
            values.Add(value?.Trim());
            values.Add(N11CredentialFormat.Normalize(value));
            values.Add(MarketplaceConnectionService.PttAvmPasswordValue(value));
        }
        // The pairs the adapters build a Basic header from (Trendyol, Hepsiburada, Pazarama, PttAVM), as typed and as saved.
        foreach (var pair in new (string? First, string? Second)[]
        {
            (command.ApiKey, command.ApiSecret),
            (IntegratorIdentity.HepsiburadaUsername, command.HepsiburadaServiceKey ?? command.ApiSecret),
            (command.PttAvmUsername ?? command.ApiKey, command.PttAvmPassword ?? command.ApiSecret),
            (command.Email, command.Password)
        })
        {
            pairs.Add(pair);
            pairs.Add((pair.First?.Trim(), pair.Second));
            pairs.Add((N11CredentialFormat.Normalize(pair.First), N11CredentialFormat.Normalize(pair.Second)));
            pairs.Add((N11CredentialFormat.Normalize(pair.First), MarketplaceConnectionService.PttAvmPasswordValue(pair.Second)));
        }
    }

    // Every text value of the connection's saved credential, read the way the adapters read it; its first two values are the Basic pair.
    // A credential that cannot be read is no reason to stop the run, but its keys are then unknown: true is returned (the text is not
    // written as it came), and one warning says so (the connection and the kind of failure, never its message).
    private static async Task<bool> AddSavedAsync(
        AppDbContext db, IDataProtectionProvider protection, ILogger logger, Guid tenantId, Guid connectionId,
        List<string?> values, List<(string? First, string? Second)> pairs, CancellationToken cancellationToken)
    {
        string? stored;
        try
        {
            stored = await db.PlatformCredentials.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.RevokedAt == null)
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => x.ProtectedPayload)
                .FirstOrDefaultAsync(cancellationToken);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception)) { Warn(logger, connectionId, exception); return true; }
        if (stored is null) return false;
        try
        {
            var json = BoundSecret.UnprotectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), tenantId, connectionId, stored);
            using var document = JsonDocument.Parse(json);
            var leaves = new List<string?>();
            Collect(document.RootElement, leaves);
            values.AddRange(leaves);
            if (leaves.Count >= 2) pairs.Add((leaves[0], leaves[1]));
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { Warn(logger, connectionId, exception); return true; }
    }

    // A failing connection's every job would warn: at most one warning per connection and minute (the table holds one tick count per
    // connection that warned, so it stays as small as the number of connections).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> LastWarnedAt = new();
    private const long WarnIntervalMilliseconds = 60_000;

    internal static void Warn(ILogger logger, Guid connectionId, Exception exception)
    {
        var now = Environment.TickCount64;
        var last = LastWarnedAt.GetOrAdd(connectionId, now - WarnIntervalMilliseconds - 1);
        if (now - last < WarnIntervalMilliseconds || !LastWarnedAt.TryUpdate(connectionId, now, last)) return;
        logger.LogWarning(
            "The saved credential of connection {ConnectionId} could not be read ({ExceptionType}); the error text a run writes into the queue is not "
            + "written as it came. Further warnings for this connection are held back for a minute.",
            connectionId, exception.GetType().Name);
    }

    private static void Collect(JsonElement element, List<string?> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String: values.Add(element.GetString()); break;
            case JsonValueKind.Object: foreach (var property in element.EnumerateObject()) Collect(property.Value, values); break;
            case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) Collect(item, values); break;
        }
    }

    // Each value in each form it can be quoted in, and each pair as the Basic credential; short values and duplicates go.
    private static IReadOnlyCollection<string> Forms(IEnumerable<string?> values, IEnumerable<(string? First, string? Second)> pairs, string? storeId)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values.Select(x => x?.Trim()).Where(x => x is { Length: >= MinimumLength }).Select(x => x!).Distinct(StringComparer.Ordinal))
        {
            forms.Add(value);
            forms.Add(Uri.EscapeDataString(value));
            forms.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(value)));
            forms.Add(JsonEncodedText.Encode(value).ToString());
        }
        foreach (var (first, second) in pairs)
        {
            if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second) || second.Trim().Length < MinimumLength) continue;
            forms.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{first}:{second}")));
            // Hepsiburada tries the store id as the user name when the user name is refused.
            if (!string.IsNullOrEmpty(storeId)) forms.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{storeId}:{second}")));
        }
        return [.. forms.Where(x => x.Length >= MinimumLength)];
    }
}
