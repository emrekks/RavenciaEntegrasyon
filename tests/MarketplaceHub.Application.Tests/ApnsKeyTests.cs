using System.Security.Cryptography;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The installation's APNs key as the processes read it at their start: usable, not installed (silent), or unusable (one warning).
public sealed class ApnsKeyTests
{
    private readonly PushClock clock = new(new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void AnInstalledKeyIsReadWholeAndPrintsNoSecret()
    {
        using var test = new ApnsTestKey();
        var key = ApnsInstallation.Read($"\r\n{test.Pem}\r\n", clock, " ABC123DEFG ");
        Assert.Equal(new ApnsCredentials("ABC123DEFG", ApnsInstallation.TeamId, test.Pem), key.Credentials);
        Assert.Null(key.Problem);
        Assert.Null(key.ProblemToLog());
        Assert.DoesNotContain("PRIVATE", key.Credentials!.ToString(), StringComparison.Ordinal);
    }

    // A server without a key: the file lib.sh keeps for Compose, an empty one, none, or no path at all (a developer's machine).
    [Fact]
    public void NoKeyIsNoProblem()
    {
        foreach (var file in new[] { ApnsKey.NotInstalled, ApnsKey.NotInstalled + "\n", "", " \n", null })
        {
            var key = ApnsInstallation.Read(file, clock, "", null);
            Assert.Null(key.Credentials);
            Assert.Null(key.Problem);
        }
        Assert.Null(new ApnsKey(Options.Create(new ApnsOptions()), clock).Problem);
    }

    [Fact]
    public void AnUnusableKeyIsOffWithAReasonThatNamesNoValue()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var rsa = RSA.Create(2048);
        using var p384 = new ApnsTestKey(ECCurve.NamedCurves.nistP384);
        using var brainpool = new ApnsTestKey(ECCurve.NamedCurves.brainpoolP256r1);
        var good = ec.ExportPkcs8PrivateKeyPem();
        foreach (var file in new[] { "not a key", p384.Pem, brainpool.Pem, rsa.ExportPkcs8PrivateKeyPem(), ec.ExportECPrivateKeyPem(), ec.ExportSubjectPublicKeyInfoPem(),
            "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----", new string('A', 100_000), null, ApnsKey.NotInstalled })
            Off(ApnsInstallation.Read(file, clock), file);
        foreach (var id in new[] { "", null, "ABCDE1234", "ABCDE123456", "abcde12345", "ABCDE1234-", "ABCDE1234İ" })
        {
            Off(ApnsInstallation.Read(good, clock, id), id);
            Off(ApnsInstallation.Read(good, clock, teamId: id), id);
        }
        // Not a file at all.
        Off(new(Options.Create(new ApnsOptions { KeyId = "ABCDE12345", TeamId = "TEAM567890", PrivateKeyPath = Path.GetTempPath() }), clock), Path.GetTempPath());

        static void Off(ApnsKey key, string? value)
        {
            Assert.Null(key.Credentials);
            Assert.NotNull(key.Problem);
            if (!string.IsNullOrEmpty(value)) Assert.DoesNotContain(value, key.Problem, StringComparison.Ordinal);
        }
    }

    // A curve the platform does not know must be the same refusal, whatever the platform throws for it.
    [Fact]
    public void AKeyOnACurveThePlatformDoesNotKnowIsRefused()
    {
        using var known = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var der = known.ExportPkcs8PrivateKey();
        byte[] p256 = [0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07];
        foreach (var last in new byte[] { 0x01, 0x05, 0x7F })
        {
            var other = der.ToArray();
            other[other.AsSpan().IndexOf(p256) + p256.Length - 1] = last;
            Assert.NotNull(ApnsInstallation.Read(PemEncoding.WriteString("PRIVATE KEY", other), clock).Problem);
        }
    }

    // As both processes register it: the settings by their names, one warning at the start, and the passes silent for 15 minutes after.
    [Fact]
    public async Task TheStartWarnsOnceAboutABrokenKeyAndIsSilentWithoutOne()
    {
        Assert.Empty(await Start([]));
        Assert.Empty(await Start(new() { ["Push:Apns:KeyId"] = "", ["Push:Apns:TeamId"] = "", ["Push:Apns:PrivateKeyPath"] = "/run/secrets/apns_key_that_is_not_there" }));
        var line = Assert.Single(await Start(new() { ["Push:Apns:KeyId"] = "ABCDE12345", ["Push:Apns:TeamId"] = "wrong" }));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.DoesNotContain("wrong", line.Message, StringComparison.Ordinal);

        async Task<IReadOnlyList<(LogLevel Level, string Message)>> Start(Dictionary<string, string?> settings)
        {
            var log = new StartLog();
            await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton<ILogger<ApnsKeyCheck>>(log)
                .AddApnsKey(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()).BuildServiceProvider();
            foreach (var hosted in services.GetServices<IHostedService>()) await hosted.StartAsync(CancellationToken.None);
            var key = services.GetRequiredService<ApnsKey>();
            Assert.Null(key.ProblemToLog());
            clock.Now += ApnsKey.WarnEvery;
            Assert.Equal(key.Problem, key.ProblemToLog());
            return log.Lines;
        }
    }

    private sealed class StartLog : ILogger<ApnsKeyCheck>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }
}
