using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// ARC-014 (audit 6 Dec 2026): the states of a platform connection (PlatformConnection.Status, a string column), named
// once. New code compares with these instead of a literal, and asks IsOperational instead of writing "ACTIVE or
// VERIFIED" again; constants also work inside an EF query, the helper only on a loaded connection. Existing literals
// are not rewritten (ConnectionStatusArchitectureTests keeps their number from growing).
public static class ConnectionStatus
{
    // Created, not tested yet (also after credentials change).
    public const string Draft = "DRAFT";
    // A Stage connection whose test passed: operational for manual work, not for automatic Production writes.
    public const string Verified = "VERIFIED";
    // Activated by the owner: reads and (with the write switches) writes run.
    public const string Active = "ACTIVE";
    // Switched off by the owner; may still be tested to be reactivated.
    public const string Disabled = "DISABLED";
    // Kept but hidden from the lists.
    public const string Hidden = "HIDDEN";
    // Removed; the row stays for history.
    public const string Deleted = "DELETED";

    // Active or verified: the states in which the panel works with the connection (reads, manual actions). Automatic
    // Production writes need more (IntegrationRuntimePolicy.AllowsExternalWrite).
    public static bool IsOperational(PlatformConnection connection) => IsOperational(connection.Status);

    public static bool IsOperational(string? status) =>
        string.Equals(status, Active, StringComparison.OrdinalIgnoreCase) || string.Equals(status, Verified, StringComparison.OrdinalIgnoreCase);
}
