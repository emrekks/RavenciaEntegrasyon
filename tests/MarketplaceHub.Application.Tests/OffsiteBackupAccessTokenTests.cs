using System.Net;
using System.Net.Http.Json;
using MarketplaceHub.Infrastructure.Backups;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L10-03: Google's access token lasts an hour and a run may take two.
public sealed class OffsiteBackupAccessTokenTests
{
    private static readonly GoogleOAuthClient Client = new("123456789-abcdefghijklmnop.apps.googleusercontent.com", "GOCSPX-test-secret-0001");

    [Fact]
    public async Task AnUploadLongerThanTheTokensHour_GoesOnWithARenewedToken()
    {
        var clock = new OffsiteClock(new DateTimeOffset(2026, 12, 24, 21, 0, 0, TimeSpan.Zero));
        // Every chunk takes forty minutes.
        var google = new HourlyTokenGoogle(clock, TimeSpan.FromMinutes(40));
        var api = new GoogleDriveApi(new OneClientFactory(google), clock);
        var token = await api.RefreshAccessTokenAsync(Client, "refresh-1", CancellationToken.None);

        var file = await api.UploadAsync(token, "folder-1", "20261224T203000Z.tar.age", (stream, cancellation) => stream.WriteAsync(new byte[GoogleDriveApi.ChunkSize * 2 + 10], cancellation).AsTask(), CancellationToken.None);
        // The calls after the upload still carry the run's first token.
        await api.DeleteAsync(token, "old-1", CancellationToken.None);

        Assert.Equal(GoogleDriveApi.ChunkSize * 2 + 10, file.Size);
        Assert.Equal(["refresh-1", "refresh-1"], google.RefreshTokens.Take(2));
        Assert.Equal(0, google.Refused);
    }

    [Fact]
    public async Task ATokenDriveRefuses_IsAPassingFailure_OnlyTheTokenEndpointEndsTheConnection()
    {
        var clock = new OffsiteClock(new DateTimeOffset(2026, 12, 24, 21, 0, 0, TimeSpan.Zero));
        var google = new HourlyTokenGoogle(clock, TimeSpan.Zero);
        var api = new GoogleDriveApi(new OneClientFactory(google), clock);

        var refused = await Assert.ThrowsAsync<GoogleDriveException>(() => api.DeleteAsync("unknown-token", "old-1", CancellationToken.None));
        Assert.Equal(("DRIVE_ACCESS_TOKEN_REFUSED", false), (refused.Code, refused.Authorization));

        google.Revoked = true;
        var revoked = await Assert.ThrowsAsync<GoogleDriveException>(() => api.RefreshAccessTokenAsync(Client, "refresh-1", CancellationToken.None));
        Assert.True(revoked.Authorization);
    }

    private sealed class OneClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    // Google with tokens that end after an hour: a Drive call with one past its end (or never issued) is a 401.
    private sealed class HourlyTokenGoogle(OffsiteClock clock, TimeSpan perChunk) : HttpMessageHandler
    {
        private readonly Dictionary<string, DateTimeOffset> issued = new(StringComparer.Ordinal);
        private readonly MemoryStream received = new();
        public List<string> RefreshTokens { get; } = [];
        public int Refused { get; private set; }
        public bool Revoked { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "oauth2.googleapis.com")
            {
                if (Revoked) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "invalid_grant" }) };
                RefreshTokens.Add(System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken))["refresh_token"]!);
                var token = $"access-{RefreshTokens.Count}";
                issued[token] = clock.Now.AddHours(1);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = token, expires_in = 3600 }) };
            }
            if (!issued.TryGetValue(request.Headers.Authorization?.Parameter ?? "", out var end) || clock.Now >= end)
            {
                Refused++;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
            if (request.Method == HttpMethod.Post)
            {
                var start = new HttpResponseMessage(HttpStatusCode.OK);
                start.Headers.Location = new Uri("https://upload.example.invalid/session/1");
                return start;
            }
            if (request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
            await request.Content!.CopyToAsync(received, cancellationToken);
            clock.Now += perChunk;
            if (request.Content.Headers.GetValues("Content-Range").Single().EndsWith("/*", StringComparison.Ordinal))
            {
                var partial = new HttpResponseMessage((HttpStatusCode)308);
                partial.Headers.TryAddWithoutValidation("Range", $"bytes=0-{received.Length - 1}");
                return partial;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id = "file-1", name = "copy", size = $"{received.Length}", md5Checksum = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(received.ToArray())) })
            };
        }
    }
}
