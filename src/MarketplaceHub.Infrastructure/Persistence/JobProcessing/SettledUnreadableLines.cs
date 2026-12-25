using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The cancelled unreadable lines an order's count no longer holds (L03-2): a line counted as cancelled once is not taken off
// again when the same read, or another that repeats it, comes back. Kept as short hashes in Subject of the order's own
// unreadable-line issues (its packages' and the order's, whatever their state), which no screen shows for such an issue; every
// one of them carries the same list. A count without an issue has nowhere to remember, so a cancellation settles nothing there.
internal sealed class SettledUnreadableLines
{
    internal const string Prefix = "cancelled-lines:";
    // Subject holds 256 characters. Lines past that are not known one by one: from then on no older read settles a cancellation
    // (Full), only a current read, which counts the lines anew.
    internal const int Capacity = 26;
    private const string Full = "*";

    private readonly HashSet<string> settled;
    private readonly bool canRemember;

    private SettledUnreadableLines(HashSet<string> settled, bool canRemember) => (this.settled, this.canRemember) = (settled, canRemember);

    internal static SettledUnreadableLines Of(IReadOnlyCollection<string?> subjects) => new(
        subjects.Where(subject => subject?.StartsWith(Prefix, StringComparison.Ordinal) == true)
            .SelectMany(subject => subject![Prefix.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries)).ToHashSet(StringComparer.Ordinal),
        subjects.Count > 0);

    internal static async Task<SettledUnreadableLines> LoadAsync(AppDbContext db, Guid tenantId, string[] issueKeys, CancellationToken cancellationToken) =>
        Of([.. (await IssuesAsync(db, tenantId, issueKeys, cancellationToken)).Select(issue => issue.Subject)]);

    internal bool Holds(string? externalLineId) => externalLineId is not null && settled.Contains(Hash(externalLineId));

    // How many of the read's cancelled lines the count still holds.
    internal int NewlySettled(IReadOnlyCollection<RemoteUnreadableLine> cancelled) =>
        !canRemember || settled.Contains(Full) ? 0 : Marks(cancelled).Count(mark => !settled.Contains(mark));

    // counted: the lines a current read lists as missing, which the count holds again.
    internal async Task RememberAsync(AppDbContext db, Guid tenantId, string[] issueKeys, IReadOnlyCollection<RemoteUnreadableLine> cancelled,
        IReadOnlyCollection<RemoteUnreadableLine> counted, CancellationToken cancellationToken)
    {
        if (Subject(cancelled, counted) is not { } subject) return;
        foreach (var issue in await IssuesAsync(db, tenantId, issueKeys, cancellationToken))
            if (issue.Subject != subject) issue.Subject = subject;
    }

    // Null when there is nothing to remember and nothing was.
    internal string? Subject(IReadOnlyCollection<RemoteUnreadableLine> cancelled, IReadOnlyCollection<RemoteUnreadableLine> counted)
    {
        var marks = settled.Except(counted.Where(line => line.ExternalLineId is not null).Select(line => Hash(line.ExternalLineId!)))
            .Union(Marks(cancelled)).Order(StringComparer.Ordinal).ToArray();
        if (marks.Length == 0 && settled.Count == 0) return null;
        return Prefix + (marks.Length > Capacity || marks.Contains(Full) ? Full : string.Join(',', marks));
    }

    // A line without an id is known only by its place among such lines of one read: a read that lists two settles one more
    // than a read that listed one.
    private static HashSet<string> Marks(IReadOnlyCollection<RemoteUnreadableLine> cancelled) =>
        [.. cancelled.Where(line => line.ExternalLineId is not null).Select(line => Hash(line.ExternalLineId!)),
            .. cancelled.Where(line => line.ExternalLineId is null).Select((_, index) => $"#{index + 1}")];

    private static string Hash(string externalLineId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(externalLineId)))[..8];

    private static async Task<List<OperationalIssue>> IssuesAsync(AppDbContext db, Guid tenantId, string[] issueKeys, CancellationToken cancellationToken)
    {
        var issues = await db.OperationalIssues.Where(x => x.TenantId == tenantId && issueKeys.Contains(x.DedupeKey) && x.Code == UnreadableOrderLines.IssueCode).ToListAsync(cancellationToken);
        issues.AddRange(db.OperationalIssues.Local.Where(x => x.TenantId == tenantId && issueKeys.Contains(x.DedupeKey) && x.Code == UnreadableOrderLines.IssueCode).Except(issues).ToList());
        return issues;
    }
}
