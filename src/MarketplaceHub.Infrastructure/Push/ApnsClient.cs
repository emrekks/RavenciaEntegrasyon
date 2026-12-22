using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MarketplaceHub.Infrastructure.Push;

// NotificationId: the notice the push tells (ops.panel_notifications), for the app; DeliveryId names the push to APNs.
public sealed record ApnsMessage(string DeviceToken, string Environment, Guid DeliveryId, string Body, string Href, string ThreadId, int Badge, Guid NotificationId);

public enum ApnsOutcome { Sent, DeviceGone, Retry, Rejected, ProviderProblem }

// Reason: Apple's own error string, or NetworkReason / TimeoutReason; never a token. InvalidSince: when APNs saw the device token end (410).
public sealed record ApnsResult(ApnsOutcome Outcome, string? Reason, DateTimeOffset? InvalidSince);

// Sends one push over HTTP/2. One client belongs to one key: APNs ties a connection to the team and key of its first push, so another
// key needs connections of its own. It writes no log line, and its handler (NewHandler) takes part in no HTTP log or trace: the device
// token is in the request's path. Sources: "Sending notification requests to APNs", "Handling notification responses from APNs".
public sealed class ApnsClient : IDisposable
{
    public const string NetworkReason = "NETWORK";
    public const string TimeoutReason = "TIMEOUT";
    private const string SandboxEnvironment = "SANDBOX";
    private const int MaximumReasonLength = 64;
    private static readonly Uri ProductionHost = new("https://api.push.apple.com");
    private static readonly Uri SandboxHost = new("https://api.sandbox.push.apple.com");
    private static readonly TimeSpan Validity = TimeSpan.FromHours(24);

    // Turkish letters stay one or two bytes; the payload's limit is 4096 bytes.
    private static readonly JsonSerializerOptions PayloadJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly ApnsTokenSource tokens;
    private readonly string topic;
    private readonly TimeProvider timeProvider;
    private readonly HttpClient http;

    public ApnsClient(ApnsTokenSource tokens, string topic, TimeProvider timeProvider, HttpMessageHandler handler)
    {
        (this.tokens, this.topic, this.timeProvider) = (tokens, topic, timeProvider);
        http = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public bool IsConfigured => tokens.IsConfigured;

    // Without a propagator SocketsHttpHandler starts no activity, so no trace ever holds the request's address.
    public static HttpMessageHandler NewHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        PooledConnectionLifetime = TimeSpan.FromHours(1)
    };

    public async Task<ApnsResult> SendAsync(ApnsMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var token = tokens.Token();
        var result = await SendOnceAsync(message, token, ct);
        if (result is { Outcome: ApnsOutcome.ProviderProblem, Reason: "ExpiredProviderToken" } && tokens.TryRenew(token))
            result = await SendOnceAsync(message, tokens.Token(), ct);
        return result;
    }

    private async Task<ApnsResult> SendOnceAsync(ApnsMessage message, string token, CancellationToken ct)
    {
        using var request = Request(message, token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RequestTimeout);
        try
        {
            using var response = await http.SendAsync(request, limit.Token);
            return response.StatusCode == HttpStatusCode.OK ? new(ApnsOutcome.Sent, null, null) : Refusal(response.StatusCode, await response.Content.ReadAsByteArrayAsync(limit.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(ApnsOutcome.Retry, TimeoutReason, null);
        }
        catch (HttpRequestException)
        {
            return new(ApnsOutcome.Retry, NetworkReason, null);
        }
        // The connection broke while the answer was read.
        catch (IOException)
        {
            return new(ApnsOutcome.Retry, NetworkReason, null);
        }
    }

    private HttpRequestMessage Request(ApnsMessage message, string token)
    {
        var host = message.Environment == SandboxEnvironment ? SandboxHost : ProductionHost;
        var id = message.DeliveryId.ToString("D");
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
            new Payload(new(new(message.Body), message.Badge, "default", message.ThreadId), message.Href, message.NotificationId.ToString("D")), PayloadJson));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host, $"/3/device/{Uri.EscapeDataString(message.DeviceToken)}"))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = content
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("bearer", token);
        request.Headers.Add("apns-push-type", "alert");
        request.Headers.Add("apns-priority", "10");
        request.Headers.Add("apns-topic", topic);
        request.Headers.Add("apns-id", id);
        // The same on every attempt: a repeat after an unclear network failure replaces the first push instead of showing twice.
        request.Headers.Add("apns-collapse-id", id);
        request.Headers.Add("apns-expiration", (timeProvider.GetUtcNow() + Validity).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        return request;
    }

    private static ApnsResult Refusal(HttpStatusCode status, byte[] body)
    {
        var (reason, since) = Read(body);
        var outcome = ((int)status, reason) switch
        {
            (410, _) => ApnsOutcome.DeviceGone,
            (400, "BadDeviceToken" or "DeviceTokenNotForTopic") => ApnsOutcome.DeviceGone,
            (403, _) or (_, "TooManyProviderTokenUpdates") => ApnsOutcome.ProviderProblem,
            (429 or >= 500, _) => ApnsOutcome.Retry,
            _ => ApnsOutcome.Rejected
        };
        return new(outcome, reason ?? $"HTTP_{(int)status}", outcome == ApnsOutcome.DeviceGone ? since : null);
    }

    // { "reason": "Unregistered", "timestamp": 1437179036000 }; the timestamp is in milliseconds and comes with 410 only.
    private static (string? Reason, DateTimeOffset? Since) Read(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);
            var reason = root.TryGetProperty("reason", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
            if (reason is not { Length: > 0 and <= MaximumReasonLength } || !reason.All(char.IsAsciiLetterOrDigit)) reason = null;
            DateTimeOffset? since = root.TryGetProperty("timestamp", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var milliseconds)
                && milliseconds is >= 0 and <= 253_402_300_799_999 ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
            return (reason, since);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    public void Dispose() => http.Dispose();

    private sealed record Payload([property: JsonPropertyName("aps")] Aps Aps, [property: JsonPropertyName("href")] string Href, [property: JsonPropertyName("notificationId")] string NotificationId);

    private sealed record Aps([property: JsonPropertyName("alert")] Alert Alert, [property: JsonPropertyName("badge")] int Badge, [property: JsonPropertyName("sound")] string Sound,
        [property: JsonPropertyName("thread-id")] string ThreadId);

    private sealed record Alert([property: JsonPropertyName("body")] string Body);
}
