using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Api.Catalog;

// Which stored answers can quote a connection's keys (72-2), and whose: a refusal (4xx) or a finished run's result that carries an error
// text, or an invoice of Fatura Kes that carries an error code beside its message, can hold a marketplace's own words. A plain success
// carries none and is stored as it is.
public static class IdempotentAnswerSecrets
{
    public static bool MayQuote(int status, string body) => status >= 400
        || body.Contains("\"errorSummary\":\"", StringComparison.OrdinalIgnoreCase) || body.Contains("\"errorCode\":\"", StringComparison.OrdinalIgnoreCase);

    // The connection a request names in its path, and the keys typed in a credential save. No connection: the keys of all of them.
    public static (Guid? ConnectionId, CredentialCommand? Typed) Of(string path, byte[] body)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4 || !segments[2].Equals("connections", StringComparison.OrdinalIgnoreCase) || !Guid.TryParse(segments[3], out var connectionId)) return (null, null);
        if (segments.Length != 5 || !segments[4].Equals("credential", StringComparison.OrdinalIgnoreCase)) return (connectionId, null);
        try { return (connectionId, JsonSerializer.Deserialize<CredentialCommand>(body, JsonSerializerOptions.Web)); }
        // A body that cannot be read never reached the marketplace: the endpoint refused it.
        catch (JsonException) { return (connectionId, null); }
    }
}
