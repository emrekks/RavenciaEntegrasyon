using System.Buffers.Binary;
using System.Globalization;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Security;

// The code an invited person types to join. An invitation goes to an account, and the account may be in somebody else's hands: the
// administrator of the workspace that made it keeps its first password and can reset it. So the inviter reads the code to the person, and
// signing in to the account alone opens nothing. Derived from the invitation with the server's key, never stored; a renewed one has a new code.
public static class InvitationCode
{
    // Without I, L, O, 0 and 1, which are read wrong over the phone.
    private const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int Half = 4;

    // As it is shown: "ABCD-EFGH".
    public static string Of(TokenHasher hasher, TenantInvitation invitation) => Of(hasher, invitation.Id, invitation.CreatedAt);

    public static string Of(TokenHasher hasher, Guid id, DateTimeOffset invitedAt)
    {
        // The database keeps microseconds.
        var digest = Convert.FromHexString(hasher.Hash(string.Create(CultureInfo.InvariantCulture, $"invitation-code|{id:N}|{invitedAt.UtcTicks / TimeSpan.TicksPerMicrosecond}")));
        var number = BinaryPrimitives.ReadUInt64BigEndian(digest);
        Span<char> code = stackalloc char[Half + 1 + Half];
        for (var place = 0; place < code.Length; place++)
        {
            if (place == Half) { code[place] = '-'; continue; }
            code[place] = Letters[(int)(number % (ulong)Letters.Length)];
            number /= (ulong)Letters.Length;
        }
        return code.ToString();
    }

    // Typed in small letters, with spaces or without the hyphen it is the same code.
    public static bool Matches(TokenHasher hasher, TenantInvitation invitation, string? typed) =>
        typed is { Length: <= 64 } && hasher.Verify(Plain(typed), hasher.Hash(Plain(Of(hasher, invitation))));

    private static string Plain(string code) => string.Concat(code.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
}
