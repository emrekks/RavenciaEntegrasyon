using MarketplaceHub.Infrastructure.Security;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Files;

// Reads a picture address for the archive. The tests give their own answers.
public interface IProductMediaSource
{
    Task<ImageFetch> FetchAsync(Uri uri, string? ifNoneMatch, DateTimeOffset? ifModifiedSince, CancellationToken cancellationToken);
}

// Through the public-only client (PublicNetwork.Handler: every address the host resolves to must be public, no proxy, no
// automatic redirects) with one connection per host, so the archive is one polite lane to the CDN.
public sealed class HttpProductMediaSource(IHttpClientFactory clients) : IProductMediaSource
{
    public const string ClientName = "ProductMediaArchive";

    public Task<ImageFetch> FetchAsync(Uri uri, string? ifNoneMatch, DateTimeOffset? ifModifiedSince, CancellationToken cancellationToken) =>
        PublicNetwork.FetchImageAsync(clients.CreateClient(ClientName), uri, ProductMediaArchivePolicy.MaxBytes, ProductMediaArchivePolicy.Accept, ifNoneMatch, ifModifiedSince, cancellationToken);
}

// ProductMediaArchive:* settings. Off unless Enabled is true: every backup set grows by the archive's size (a full copy of
// the files volume per set), so it is switched on once the owner chose how the backups carry it.
public sealed record ProductMediaArchiveOptions(
    bool Enabled,
    int ArchiveBatch,
    TimeSpan Pace,
    int VerifyFileBatch,
    int VerifySourceBatch,
    TimeSpan RunBudget)
{
    public static ProductMediaArchiveOptions Default { get; } = new(false, 300, TimeSpan.FromMilliseconds(500), 400, 100, TimeSpan.FromMinutes(8));

    public static ProductMediaArchiveOptions From(IConfiguration configuration) => new(
        configuration.GetValue("ProductMediaArchive:Enabled", Default.Enabled),
        Math.Clamp(configuration.GetValue("ProductMediaArchive:ArchiveBatch", Default.ArchiveBatch), 1, 1000),
        // At most a few requests a second: never below 250 ms between reads.
        TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue("ProductMediaArchive:PaceMilliseconds", (int)Default.Pace.TotalMilliseconds), 250, 10_000)),
        Math.Clamp(configuration.GetValue("ProductMediaArchive:VerifyFileBatch", Default.VerifyFileBatch), 0, 5000),
        Math.Clamp(configuration.GetValue("ProductMediaArchive:VerifySourceBatch", Default.VerifySourceBatch), 0, 1000),
        TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("ProductMediaArchive:RunBudgetMinutes", Default.RunBudget.TotalMinutes), 1, 30)));
}
