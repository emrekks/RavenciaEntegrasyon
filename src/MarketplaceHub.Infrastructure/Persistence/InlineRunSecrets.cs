using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-007 F3 review (10 Dec 2026): the secret values of one inline run (the keys typed in the credential form, the keys saved for the
// connection) and the mask that replaces them in what the run writes into the queue (InlineJobRunner: the job's and its attempt's
// error summary). A marketplace's refusal can quote what it was sent; the caller is still answered with the text as it came, but the
// queue's copy never holds a key. Values shorter than four characters are skipped (a mask over "a" or "1" would only blank out text).
internal static class InlineRunSecrets
{
    public const string Mask = "***";
    private const int MinimumLength = 4;

    // The keys of one credential form, whatever the platform filled.
    public static IReadOnlyCollection<string> Of(CredentialCommand command) =>
        Distinct([command.ApiKey, command.ApiSecret, command.Email, command.Password, command.ShopifyAccessToken, command.HepsiburadaServiceKey,
            command.HepsiburadaIntegratorUsername, command.PttAvmUsername, command.PttAvmPassword]);

    // Every text value of the connection's saved credential, read the way the adapters read it; nothing when there is none or it cannot be read.
    public static async Task<IReadOnlyCollection<string>> SavedAsync(AppDbContext db, IDataProtectionProvider protection, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        try
        {
            var stored = await db.PlatformCredentials.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.RevokedAt == null)
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => x.ProtectedPayload)
                .FirstOrDefaultAsync(cancellationToken);
            if (stored is null) return [];
            var json = BoundSecret.UnprotectForConnection(protection.CreateProtector("MarketplaceHub.PlatformCredential.v1"), tenantId, connectionId, stored);
            using var document = JsonDocument.Parse(json);
            var values = new List<string?>();
            Collect(document.RootElement, values);
            return Distinct(values);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { return []; }
    }

    public static IReadOnlyCollection<string> Join(IReadOnlyCollection<string> first, IReadOnlyCollection<string>? second) =>
        second is null || second.Count == 0 ? first : [.. first.Concat(second).Distinct(StringComparer.Ordinal)];

    // The text with every secret replaced by the mask (longest first, so a key inside a longer key is masked whole).
    public static string? Masked(string? text, IReadOnlyCollection<string> secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets.Count == 0) return text;
        foreach (var secret in secrets.OrderByDescending(x => x.Length))
            text = text.Replace(secret, Mask, StringComparison.OrdinalIgnoreCase);
        return text;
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

    private static IReadOnlyCollection<string> Distinct(IEnumerable<string?> values) =>
        [.. values.Select(x => x?.Trim()).Where(x => x is { Length: >= MinimumLength }).Select(x => x!).Distinct(StringComparer.Ordinal)];
}
