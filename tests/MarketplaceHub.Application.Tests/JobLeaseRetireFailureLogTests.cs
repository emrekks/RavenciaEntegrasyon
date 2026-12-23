using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The reaper runs every 30 seconds: a retirement that keeps failing is logged at once, then at most once an hour.
// No database is used; the collection keeps it apart from QueuePhase4ResiliencePostgreSqlTests, which clears the same
// process-wide log marks.
[Collection("postgres-integration")]
public sealed class JobLeaseRetireFailureLogTests
{
    [Fact]
    public async Task A_retirement_that_keeps_failing_logs_once_an_hour_and_the_pass_still_returns_zero()
    {
        JobLeaseService.ForgetSkippedReapsForTests();
        var logger = new CountingLogger();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1").Options;
        await using var db = new AppDbContext(options);
        var leases = new JobLeaseService(db, new TokenHasher(new byte[32]), TimeProvider.System, JobLeases.Mask(), logger);
        var lease = new JobLeaseService.UnreapableLease(Guid.NewGuid(), Guid.NewGuid(), 1, 1, new InvalidOperationException("skipped"));
        var start = DateTimeOffset.UtcNow;

        Assert.Equal(0, await leases.RetireUnreapableAsync([lease], start, CancellationToken.None));
        Assert.Equal(0, await leases.RetireUnreapableAsync([lease], start.AddSeconds(30), CancellationToken.None));
        Assert.Equal(1, logger.Errors);

        Assert.Equal(0, await leases.RetireUnreapableAsync([lease], start.AddHours(1), CancellationToken.None));
        Assert.Equal(2, logger.Errors);
        JobLeaseService.ForgetSkippedReapsForTests();
    }

    private sealed class CountingLogger : ILogger<JobLeaseService>
    {
        public int Errors { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errors++;
        }
    }
}
