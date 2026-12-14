using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The hourly mirror scan's line is read by the owner's F1 -> F2 checks: up to "ms" (and the mirror note) it stays the line of
// 10 Dec 2026 byte for byte; the third number of 11 Dec 2026 (lanes stuck AMBIGUOUS or UNKNOWN) and the "Kod Yok" count of F2
// slice 3 (ACTIVE offers without a marketplace code) only follow at its very end.
public sealed class OfferWriteMirrorAuditLineTests
{
    private sealed class Capture : ILogger
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }

    private static readonly OfferWriteMirrorAudit.Row[] Rows = [new("SHOPIFY", 120, 0, 0, 6), new("TRENDYOL", 3930, 0, 0, 28)];
    private const string OldDetail = "SHOPIFY 120 offers: 0 stock / 0 price parted, TRENDYOL 3930 offers: 0 stock / 0 price parted";
    private const string Suffix = ", 34 lanes stuck uncertain (SHOPIFY 6, TRENDYOL 28), 0 offers without a code (SHOPIFY 0, TRENDYOL 0)";

    private static (LogLevel Level, string Text) Line(OfferWriteMirrorAudit.Row[] rows, bool mirrorOn)
    {
        var log = new Capture();
        OfferWriteMirrorAuditor.Report(log, rows, 41, mirrorOn);
        return Assert.Single(log.Lines);
    }

    [Fact]
    public void The_line_of_10_Dec_stays_byte_for_byte_and_the_stuck_count_follows_at_its_end()
    {
        Assert.Equal((LogLevel.Information, $"Offer write shadow mirror scan: 0 lanes parted from LastSent* ({OldDetail}) in 41 ms (the mirror is on){Suffix}"), Line(Rows, mirrorOn: true));
        Assert.Equal((LogLevel.Information, $"Offer write shadow mirror scan: 0 lanes parted from LastSent* ({OldDetail}) in 41 ms (the mirror is off: measured only){Suffix}"), Line(Rows, mirrorOn: false));
        OfferWriteMirrorAudit.Row[] parted = [new("TRENDYOL", 3930, 1, 2, 0)];
        Assert.Equal((LogLevel.Warning, "Offer write shadow mirror scan: 3 lanes parted from LastSent* (TRENDYOL 3930 offers: 1 stock / 2 price parted) in 41 ms, 0 lanes stuck uncertain (TRENDYOL 0), 0 offers without a code (TRENDYOL 0)"),
            Line(parted, mirrorOn: true));
    }

    // Stuck lanes alone never raise the line to a warning: they are not the F1 -> F2 gate.
    [Fact]
    public void Stuck_lanes_alone_never_make_a_warning()
    {
        OfferWriteMirrorAudit.Row[] stuck = [new("TRENDYOL", 3930, 0, 0, 40)];
        Assert.Equal(LogLevel.Information, Line(stuck, mirrorOn: true).Level);
    }

    // F2 slice 3: the offers without a code (live 14 Dec 2026: Hepsiburada 9, PTT AVM 3) are a figure at the end, never a warning.
    [Fact]
    public void Offers_without_a_code_are_counted_at_the_end_and_never_make_a_warning()
    {
        OfferWriteMirrorAudit.Row[] rows = [new("HEPSIBURADA", 3178, 0, 0, 0, 9), new("PTTAVM", 3023, 0, 0, 0, 3)];
        var (level, text) = Line(rows, mirrorOn: true);
        Assert.Equal(LogLevel.Information, level);
        Assert.EndsWith(", 0 lanes stuck uncertain (HEPSIBURADA 0, PTTAVM 0), 12 offers without a code (HEPSIBURADA 9, PTTAVM 3)", text, StringComparison.Ordinal);
    }
}
