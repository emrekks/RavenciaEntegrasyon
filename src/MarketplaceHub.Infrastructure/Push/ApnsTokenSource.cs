using System.Security.Cryptography;
using System.Text.Json;

namespace MarketplaceHub.Infrastructure.Push;

// The provider token of one APNs key: a JSON web token signed with ES256 that every request carries. Apple refuses a token older than
// one hour and answers TooManyProviderTokenUpdates to one renewed more than once in 20 minutes, so a token serves 45 minutes.
// Source: "Establishing a token-based connection to APNs".
public sealed class ApnsTokenSource
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(45);
    internal static readonly TimeSpan ShortestLifetime = TimeSpan.FromMinutes(20);
    private const int IdLength = 10;
    private const int SignatureLength = 64;

    private readonly string keyId, teamId, privateKeyPem;
    private readonly TimeProvider timeProvider;
    private readonly Lock gate = new();
    private string? current;
    private DateTimeOffset issuedAt;
    private bool renewWhenAllowed;

    public ApnsTokenSource(string keyId, string teamId, string privateKeyPem, TimeProvider timeProvider)
    {
        (this.keyId, this.teamId, this.privateKeyPem, this.timeProvider) = (keyId, teamId, privateKeyPem, timeProvider);
        IsConfigured = IsId(keyId) && IsId(teamId) && CanSign(privateKeyPem);
    }

    // False for ids or a key that can sign nothing; such a key sends nothing and is not an error.
    public bool IsConfigured { get; }

    public string Token()
    {
        lock (gate)
        {
            var age = timeProvider.GetUtcNow() - issuedAt;
            if (current is null || age >= Lifetime || renewWhenAllowed && age > ShortestLifetime) Issue();
            return current!;
        }
    }

    // After APNs called this token expired. False when it is too young to be renewed (Apple's 20 minutes).
    public bool TryRenew(string refused)
    {
        lock (gate)
        {
            // Another request already renewed it.
            if (current is not null && current != refused) return true;
            if (current is not null && timeProvider.GetUtcNow() - issuedAt <= ShortestLifetime) return false;
            Issue();
            return true;
        }
    }

    // After APNs refused the key: the token is replaced as soon as Apple allows it, never before.
    public void RenewWhenAllowed()
    {
        lock (gate) renewWhenAllowed = true;
    }

    private void Issue()
    {
        if (!IsConfigured) throw new InvalidOperationException("The APNs key is not usable.");
        var now = timeProvider.GetUtcNow();
        var header = Part(new Dictionary<string, object> { ["alg"] = "ES256", ["kid"] = keyId });
        var claims = Part(new Dictionary<string, object> { ["iss"] = teamId, ["iat"] = now.ToUnixTimeSeconds() });
        var signature = Sign(privateKeyPem, System.Text.Encoding.ASCII.GetBytes($"{header}.{claims}"));
        (renewWhenAllowed, current, issuedAt) = (false, $"{header}.{claims}.{System.Buffers.Text.Base64Url.EncodeToString(signature)}", now);
    }

    private static string Part(Dictionary<string, object> values) => System.Buffers.Text.Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(values));

    // The two 32-byte numbers one after the other, as ES256 wants them.
    private static byte[] Sign(string pem, byte[] data)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(pem);
        return key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static bool IsId(string? id) => id is { Length: IdLength } && id.All(char.IsAsciiLetterOrDigit);

    // The message of a failed import is not kept: nothing about the key is logged.
    private static bool CanSign(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem)) return false;
        try
        {
            return Sign(pem, [1]).Length == SignatureLength;
        }
        // No key in the text.
        catch (ArgumentException)
        {
            return false;
        }
        // A broken key, or one that is no private key of this kind.
        catch (CryptographicException)
        {
            return false;
        }
    }
}
