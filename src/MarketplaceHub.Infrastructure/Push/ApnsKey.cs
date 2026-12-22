using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Push;

/// <summary>What the pushes are signed with (the private key as PKCS#8 PEM). Never logged: ToString names the Key ID only.</summary>
public sealed record ApnsCredentials(string KeyId, string TeamId, string PrivateKeyPem)
{
    public override string ToString() => $"ApnsCredentials {{ KeyId = {KeyId} }}";
}

// The installation's one APNs key: it belongs to the iOS app, so every tenant's pushes are signed with it and no tenant sees it. Read
// once at the start from the settings and the key file (ApnsOptions; deploy/scripts/install-apns-key.sh puts them on the server).
// Nothing set, or a key that cannot be used, leaves push off and never stops the process.
public sealed class ApnsKey
{
    // What deploy/scripts/lib.sh writes to the key file of a server without a key: Compose needs the file to be there.
    internal const string NotInstalled = "not-configured";
    internal static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(15);
    private const string KeyLabel = "PRIVATE KEY";
    // Apple's .p8 file is about 250 bytes.
    private const int MaximumKeyText = 2_000;
    // The DER form of P-256's object identifier (1.2.840.10045.3.1.7), as a public key names its curve.
    private static readonly byte[] P256Parameters = [0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07];

    private readonly TimeProvider timeProvider;
    private readonly Lock gate = new();
    private DateTimeOffset? warnedAt;

    public ApnsKey(IOptions<ApnsOptions> options, TimeProvider timeProvider)
    {
        this.timeProvider = timeProvider;
        (Credentials, Problem) = Read(options.Value);
    }

    // Null: push is off.
    public ApnsCredentials? Credentials { get; }

    // Why a key that was set cannot be used, without any of its values; null when it can, or when none was set.
    public string? Problem { get; }

    // The problem when it is time to log it: at the start and then once in a quarter of an hour.
    public string? ProblemToLog()
    {
        lock (gate)
        {
            var now = timeProvider.GetUtcNow();
            if (Problem is null || warnedAt is { } at && now - at < WarnEvery) return null;
            warnedAt = now;
            return Problem;
        }
    }

    private static (ApnsCredentials?, string?) Read(ApnsOptions options)
    {
        var (keyId, teamId) = (options.KeyId?.Trim() ?? "", options.TeamId?.Trim() ?? "");
        var (text, unreadable) = ReadFile(options.PrivateKeyPath);
        if (keyId.Length == 0 && teamId.Length == 0 && text is null && !unreadable) return (null, null);
        if (!IsAppleId(keyId)) return (null, "the Key ID is not 10 capital letters and digits");
        if (!IsAppleId(teamId)) return (null, "the Team ID is not 10 capital letters and digits");
        if (unreadable) return (null, "the private key file cannot be read");
        if (text is null) return (null, "the private key file is missing or empty");
        return Normalize(text) is { } pem ? (new(keyId, teamId, pem), null) : (null, "the private key file does not hold a P-256 PKCS#8 key");
    }

    // Text null: no key in the file, or no file. Only as much is read as shows that the text is too long. The reason of a failed read is
    // not kept: it could name the path and more.
    private static (string? Text, bool Unreadable) ReadFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return (null, false);
        try
        {
            using var reader = new StreamReader(path);
            var buffer = new char[MaximumKeyText + 1];
            var text = new string(buffer, 0, reader.ReadBlock(buffer)).Trim();
            return (text is "" or NotInstalled ? null : text, false);
        }
        catch (FileNotFoundException) { return (null, false); }
        catch (DirectoryNotFoundException) { return (null, false); }
        catch (IOException) { return (null, true); }
        catch (UnauthorizedAccessException) { return (null, true); }
        catch (SecurityException) { return (null, true); }
        catch (ArgumentException) { return (null, true); }
        catch (NotSupportedException) { return (null, true); }
    }

    private static bool IsAppleId(string value) => value.Length == 10 && value.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c));

    // The key alone, written again as PEM (nothing else of the file is kept); null when it is not one PKCS#8 P-256 private key.
    private static string? Normalize(string text)
    {
        if (text.Length > MaximumKeyText || !PemEncoding.TryFind(text, out var fields) || text[fields.Label] != KeyLabel) return null;
        try
        {
            var der = Convert.FromBase64String(text[fields.Base64Data]);
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(der, out var read);
            // The curve's id is read from the exported public key: the platforms name an imported curve differently.
            return read == der.Length && new PublicKey(key).EncodedParameters?.RawData.AsSpan().SequenceEqual(P256Parameters) == true ? PemEncoding.WriteString(KeyLabel, der) : null;
        }
        catch (CryptographicException) { return null; }
        // A curve this platform does not support (PlatformNotSupportedException).
        catch (NotSupportedException) { return null; }
    }
}

// Says at the start that the installed key cannot be used (the worker's passes repeat it). No key at all is no fault.
public sealed class ApnsKeyCheck(ApnsKey key, ILogger<ApnsKeyCheck> logger) : IHostedService
{
    internal const string Message = "Push notifications are off: {Problem}. Install the APNs key again with deploy/scripts/install-apns-key.sh";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (key.ProblemToLog() is { } problem) logger.LogWarning(Message, problem);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
