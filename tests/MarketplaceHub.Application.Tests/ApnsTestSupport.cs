using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Application.Tests;

// What a request to APNs carried, kept after the request is gone.
internal sealed record ApnsCall(Uri Address, HttpMethod Method, Version Version, HttpVersionPolicy VersionPolicy, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public string DeviceToken => Address.AbsolutePath.Split('/')[^1];
    public string Bearer => AuthenticationHeaderValue.Parse(Headers["authorization"]).Parameter!;
    public JsonElement Payload => JsonDocument.Parse(Body).RootElement;
    public string Text => Payload.GetProperty("aps").GetProperty("alert").GetProperty("body").GetString()!;
}

// APNs without a network: answers 200 until a test says otherwise.
internal sealed class FakeApns : HttpMessageHandler
{
    private readonly List<ApnsCall> calls = [];

    public Func<ApnsCall, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } = (_, _) => Task.FromResult(Reply(200));

    public IReadOnlyList<ApnsCall> Calls { get { lock (calls) return [.. calls]; } }

    public void Always(int status, string? reason = null, DateTimeOffset? timestamp = null) => Answer = (_, _) => Task.FromResult(Reply(status, reason, timestamp));

    public static HttpResponseMessage Reply(int status, string? reason = null, DateTimeOffset? timestamp = null)
    {
        var body = reason is null ? "" : timestamp is { } at ? $$"""{"reason":"{{reason}}","timestamp":{{at.ToUnixTimeMilliseconds()}}}""" : $$"""{"reason":"{{reason}}"}""";
        return new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.Concat(request.Content!.Headers).ToDictionary(x => x.Key.ToLowerInvariant(), x => string.Join(",", x.Value), StringComparer.Ordinal);
        var call = new ApnsCall(request.RequestUri!, request.Method, request.Version, request.VersionPolicy, headers, await request.Content.ReadAsStringAsync(cancellationToken));
        lock (calls) calls.Add(call);
        return await Answer(call, cancellationToken);
    }
}

// A key made for the test; the real one never enters the repository.
internal sealed class ApnsTestKey : IDisposable
{
    private readonly ECDsa key;

    public ApnsTestKey(ECCurve? curve = null)
    {
        key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
        Pem = key.ExportPkcs8PrivateKeyPem();
        PublicPem = key.ExportSubjectPublicKeyInfoPem();
    }

    public string Pem { get; }
    public string PublicPem { get; }

    public bool Verifies(string token)
    {
        var parts = token.Split('.');
        return key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), System.Buffers.Text.Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public void Dispose() => key.Dispose();
}

// What the installation's settings and key file say, for tests that are not about reading them.
internal static class ApnsInstallation
{
    public const string KeyId = "ABC123DEFG";
    public const string TeamId = "DEF123GHIJ";

    // PrivateKey null: no key file.
    public static ApnsKey Read(string? privateKey, TimeProvider clock, string? keyId = KeyId, string? teamId = TeamId)
    {
        var path = Path.Combine(Path.GetTempPath(), $"apns-test-{Guid.NewGuid():N}.txt");
        try
        {
            if (privateKey is not null) File.WriteAllText(path, privateKey);
            return new(Options.Create(new ApnsOptions { KeyId = keyId, TeamId = teamId, PrivateKeyPath = path }), clock);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public static ApnsKey Installed(TimeProvider clock)
    {
        using var key = new ApnsTestKey();
        return Read(key.Pem, clock);
    }

    public static ApnsKey None(TimeProvider clock) => Read(null, clock, "", "");
}

internal sealed class PushClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now.UtcTicks;
}
