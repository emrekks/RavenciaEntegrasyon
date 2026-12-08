namespace MarketplaceHub.Domain;

// A row whose Version column is its optimistic-concurrency token (AppDbContext: IsConcurrencyToken). The save that
// changes the row sends the version it read in its WHERE clause and writes the new one.
public interface IConcurrencyVersioned
{
    long Version { get; set; }
}

// The one way code moves a loaded row to its next version (P7 of the 9 Dec 2026 review; it was `row.Version++` in some
// five hundred places). It adds one, nothing else: it does not save, and it is called exactly where the increment stood,
// so which SaveChanges carries it and how many times a row moves per save stay as they were. An increment inside an
// ExecuteUpdate (SetProperty(x => x.Version, x => x.Version + 1)) runs in SQL and stays written out there.
// ConcurrencyVersionArchitectureTests keeps new code from writing the increment by hand.
public static class ConcurrencyVersion
{
    public static void BumpVersion(this IConcurrencyVersioned row) => row.Version++;
}
