using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one way the error text of a finished job reaches the queue's rows (the job's LastErrorSummary, its attempt's ErrorSummary and what is
// derived from them): the saved keys of the job's connection, in every form a marketplace's refusal can quote them (InlineRunSecrets), are
// replaced by a mask. An adapter's message can quote what it was sent; the worker's own runs (scheduled reads, the automatic connection
// test, the sends) used to write it as it came.
//
// The saved credential is read only when there is an error text and a connection: a run that ended without a summary, or a job without a
// connection, reads none, so a healthy queue costs nothing. Nothing is cached: a decrypted key lives only as long as the one call. When the
// keys cannot be read (the lookup fails, or the saved credential exists but cannot be decrypted) they are unknown, so the text is not written
// as it came: it is replaced by a fixed sentence, the error code stays, and one warning per connection and minute says so (never the
// exception's message). A connection with no saved credential at all has nothing to mask and its text is written as it is.
public sealed class JobErrorMask(IDataProtectionProvider protection, ILogger<JobErrorMask> logger)
{
    internal const string Hidden = "Hata metni gizlendi: kayıtlı kimlik okunamadığı için pazaryeri yanıtı saklanmadı.";

    public async Task<string?> MaskedAsync(AppDbContext db, Guid tenantId, Guid? connectionId, string? summary, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(summary) || connectionId is not { } id) return summary;
        try
        {
            var secrets = await InlineRunSecrets.ForRunAsync(db, protection, logger, tenantId, id, null, cancellationToken);
            // A saved credential that exists but could not be read gives the fixed sentence here too (its keys are unknown).
            return InlineRunSecrets.Masked(summary, secrets);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
        {
            InlineRunSecrets.Warn(logger, id, exception);
            return Hidden;
        }
    }

    // The answer of a keyed request as its idempotency record keeps it for a day: a marketplace's refusal inside it can quote the keys it
    // was sent, so every text in it is masked the way the queue's copy is (the caller got the answer as it came). connectionId: the
    // connection the request names, or null for the saved keys of all the tenant's connections; typed: the keys of a credential save, which
    // a refused save does not store. Null when a saved credential cannot be read: the answer is then not kept.
    public async Task<string?> MaskedAnswerAsync(AppDbContext db, Guid tenantId, Guid? connectionId, CredentialCommand? typed, string json, CancellationToken cancellationToken)
    {
        Guid[] connections = connectionId is { } named ? [named] : await db.PlatformCredentials.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RevokedAt == null).Select(x => x.ConnectionId).Distinct().ToArrayAsync(cancellationToken);
        var forms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connection in connections)
        {
            var secrets = await InlineRunSecrets.ForRunAsync(db, protection, logger, tenantId, connection, typed, cancellationToken);
            if (secrets.SavedUnreadable) return null;
            forms.UnionWith(secrets.Forms);
        }
        return MaskedJson(json, forms);
    }

    // Masks the string values, however the writer escaped them; an answer that quotes no key stays byte for byte as it was.
    private static string MaskedJson(string json, IReadOnlyCollection<string> forms)
    {
        if (forms.Count == 0) return json;
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return InlineRunSecrets.Masked(json, forms)!; }
        var changed = false;
        JsonNode? Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject item:
                    foreach (var (name, value) in item.ToList())
                        if (Walk(value) is { } replaced) item[name] = replaced;
                    return null;
                case JsonArray list:
                    for (var index = 0; index < list.Count; index++)
                        if (Walk(list[index]) is { } replaced) list[index] = replaced;
                    return null;
                case JsonValue text when text.TryGetValue<string>(out var value) && InlineRunSecrets.Masked(value, forms) is { } masked && masked != value:
                    changed = true;
                    return JsonValue.Create(masked);
                default:
                    return null;
            }
        }
        var top = Walk(root);
        return changed ? (top ?? root)!.ToJsonString() : json;
    }
}
