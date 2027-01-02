using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A marketplace copy that cannot be made leaves a trace (asset id, exception type) and says whether trying again can help.
public sealed class ProductMediaRenditionFailureTests
{
    private sealed class ListLogger : ILogger<ProductMediaRenditions>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public async Task A_failed_copy_is_logged_with_the_asset_and_the_exception_type_and_told_transient_from_corrupt()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-renditions", Guid.NewGuid().ToString("N"));
        try
        {
            var logger = new ListLogger();
            var renditions = new ProductMediaRenditions(root, logger);
            var tenant = Guid.NewGuid();

            var busy = Guid.NewGuid();
            Assert.Equal(RenditionOutcome.Transient, await renditions.EnsureMarketplaceOutcomeAsync(tenant, busy, _ => throw new IOException("busy"), CancellationToken.None));
            var gone = Guid.NewGuid();
            Assert.Equal(RenditionOutcome.Failed, await renditions.EnsureMarketplaceOutcomeAsync(tenant, gone, _ => throw new FileNotFoundException(), CancellationToken.None));
            var corrupt = Guid.NewGuid();
            Assert.Equal(RenditionOutcome.Failed, await renditions.EnsureMarketplaceOutcomeAsync(tenant, corrupt, _ => Task.FromResult(new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 }), CancellationToken.None));
            var fine = Guid.NewGuid();
            Assert.Equal(RenditionOutcome.Ready, await renditions.EnsureMarketplaceOutcomeAsync(tenant, fine, _ => Task.FromResult(ProductMediaRenditionTests.Png(600, 900)), CancellationToken.None));
            // The bool entry point still answers as before.
            Assert.False(await renditions.TryEnsureMarketplaceAsync(tenant, Guid.NewGuid(), _ => throw new IOException("busy"), CancellationToken.None));

            Assert.Equal(4, logger.Entries.Count);
            Assert.All(logger.Entries, entry => Assert.Equal(LogLevel.Warning, entry.Level));
            Assert.Contains(busy.ToString(), logger.Entries[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("IOException", logger.Entries[0].Message, StringComparison.Ordinal);
            Assert.Contains("transient", logger.Entries[0].Message, StringComparison.Ordinal);
            Assert.IsType<IOException>(logger.Entries[0].Exception);
            Assert.Contains("FileNotFoundException", logger.Entries[1].Message, StringComparison.Ordinal);
            Assert.Contains("missing or undecodable", logger.Entries[1].Message, StringComparison.Ordinal);
            Assert.Contains(corrupt.ToString(), logger.Entries[2].Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void The_refusal_text_says_try_again_only_for_a_transient_read_and_keeps_its_old_words_otherwise()
    {
        var corrupt = HepsiburadaProductPublicationComposer.CopyFailedMessage("SKU-1", 2);
        Assert.Equal(corrupt, HepsiburadaProductPublicationComposer.CopyFailedMessage("SKU-1", 2, transient: false));
        Assert.Contains("okunamıyor ya da bozuk", corrupt, StringComparison.Ordinal);
        var transient = HepsiburadaProductPublicationComposer.CopyFailedMessage("SKU-1", 2, transient: true);
        Assert.Contains("geçici olarak okunamadı, tekrar deneyin", transient, StringComparison.Ordinal);
        Assert.DoesNotContain("bozuk", transient, StringComparison.Ordinal);
        Assert.Contains("'SKU-1' için 2. görselin", transient, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_picture_over_the_pixel_limit_fails_for_good_and_existing_copies_are_kept()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-renditions", Guid.NewGuid().ToString("N"));
        try
        {
            var logger = new ListLogger();
            var renditions = new ProductMediaRenditions(root, logger);
            var (tenant, asset) = (Guid.NewGuid(), Guid.NewGuid());
            Task<byte[]> Large(CancellationToken _) => Task.FromResult(ProductMediaRenditionTests.PngHeader(10000, 6000));

            Assert.Equal(RenditionOutcome.Failed, await renditions.EnsureMarketplaceOutcomeAsync(tenant, Guid.NewGuid(), Large, CancellationToken.None));
            Assert.Contains("10000x6000", Assert.Single(logger.Entries).Exception!.Message, StringComparison.Ordinal);

            // A picture that already has its copies is served from them; its original is not read again.
            Assert.True(await renditions.TryEnsureEveryAsync(tenant, asset, _ => Task.FromResult(ProductMediaRenditionTests.Png(600, 900)), marketplace: true, CancellationToken.None));
            Assert.True(await renditions.TryEnsureEveryAsync(tenant, asset, Large, marketplace: true, CancellationToken.None));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
