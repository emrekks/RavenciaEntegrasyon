using System.Net;
using System.Text;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The unauthenticated ways in of the 7 Dec 2026 review (B14B-W02, W03, W04), without a database.
public sealed class WebhookHardeningTests(ApiPipelineHost fixture) : IClassFixture<ApiPipelineHost>
{
    // W03: an authenticated Hepsiburada body the mappers cannot read is a contract refusal (null: 422), never an exception
    // the endpoint turns into a 500 that counts against the feed.
    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"claimNumber\":\"c-1\"}]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    [InlineData("{\"packageNumber\":\"HB-P-1\",\"claims\":[]}")]
    [InlineData("{\"packageNumber\":\"HB-P-1\",\"claims\":[42]}")]
    public void A_hepsiburada_body_the_mappers_cannot_read_is_refused_without_an_exception(string body)
    {
        var raw = Encoding.UTF8.GetBytes(body);
        Assert.Null(HepsiburadaWebhookIdentity.Create(raw));
        // On a claim event path an unreadable claim is a trigger to read the claims again (as before), an unreadable claim
        // package a refusal: never an exception.
        Assert.Null(Record.Exception(() => HepsiburadaWebhookIdentity.Create(raw, "claims/accepted")));
    }

    // W02: a Trendyol body whose newest package changed more than a week before it arrives is a replay, not a delivery
    // Trendyol makes (it retries for minutes); a body without the field is taken as before.
    [Fact]
    public void A_trendyol_delivery_older_than_a_week_is_stale_and_a_fresh_or_undated_one_is_not()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        static string Body(params DateTimeOffset[] modified) =>
            "{\"content\":[" + string.Join(",", modified.Select(at => $"{{\"id\":1,\"supplierId\":5,\"lastModifiedDate\":{at.ToUnixTimeMilliseconds()}}}")) + "]}";

        Assert.False(MarketplaceWebhookService.IsStaleTrendyolDelivery(Body(now.AddSeconds(-30)), now));
        Assert.False(MarketplaceWebhookService.IsStaleTrendyolDelivery(Body(now.AddDays(-7).AddMinutes(1)), now));
        Assert.True(MarketplaceWebhookService.IsStaleTrendyolDelivery(Body(now.AddDays(-7).AddMinutes(-1)), now));
        Assert.True(MarketplaceWebhookService.IsStaleTrendyolDelivery(Body(now.AddDays(-40)), now));
        // The newest package decides: one fresh package keeps the delivery.
        Assert.False(MarketplaceWebhookService.IsStaleTrendyolDelivery(Body(now.AddDays(-40), now.AddMinutes(-2)), now));
        Assert.False(MarketplaceWebhookService.IsStaleTrendyolDelivery("{\"content\":[{\"id\":1}]}", now));
        Assert.False(MarketplaceWebhookService.IsStaleTrendyolDelivery("not json", now));
        Assert.Equal(TimeSpan.FromDays(7), MarketplaceWebhookService.TrendyolDeliveryMaxAge);
    }

    // W01 review: wrong-token calls to a known address are counted in memory; a record is due only after Threshold calls
    // within Window, then at most once per RecordEvery; a delivery that gets through starts the count over.
    [Fact]
    public void Wrong_token_calls_make_a_record_due_only_after_the_threshold_and_at_most_hourly()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        var signal = new WebhookWrongTokenSignal(clock);
        var connection = Guid.NewGuid();
        var other = Guid.NewGuid();

        // Spread out wider than the window: never due.
        for (var call = 0; call < 10; call++) { Assert.False(signal.CountAndDue(connection)); clock.Now += TimeSpan.FromMinutes(4); }
        clock.Now += TimeSpan.FromHours(1);
        for (var call = 1; call < WebhookWrongTokenSignal.Threshold; call++) Assert.False(signal.CountAndDue(connection));
        Assert.True(signal.CountAndDue(connection));
        // Further calls within the hour: not again; another connection counts on its own.
        for (var call = 0; call < 20; call++) Assert.False(signal.CountAndDue(connection));
        Assert.False(signal.CountAndDue(other));
        // The calls going on an hour later make it due again, once.
        clock.Now += WebhookWrongTokenSignal.RecordEvery - TimeSpan.FromMinutes(1);
        for (var call = 0; call < WebhookWrongTokenSignal.Threshold; call++) Assert.False(signal.CountAndDue(connection));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.True(signal.CountAndDue(connection));
        Assert.False(signal.CountAndDue(connection));
        // A delivery that got through starts over.
        signal.Reset(connection);
        for (var call = 1; call < WebhookWrongTokenSignal.Threshold; call++) Assert.False(signal.CountAndDue(connection));
        Assert.True(signal.CountAndDue(connection));
    }

    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // W04: without a signed-in workspace session the realtime hub is refused at its negotiate step and at its connection,
    // before the hub, with the 401 an expired session gets on /api. No database is reached.
    [Theory]
    [InlineData("POST", "/hubs/operations/negotiate?negotiateVersion=1")]
    [InlineData("GET", "/hubs/operations?id=abc")]
    [InlineData("POST", "/HUBS/Operations/negotiate")]
    public async Task The_realtime_hub_refuses_a_visitor_at_negotiate(string method, string path)
    {
        using var client = fixture.Host.CreateClient();
        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("AUTHENTICATION_REQUIRED", (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }
}
