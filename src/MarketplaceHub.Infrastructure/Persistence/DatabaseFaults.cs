using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The failures a database round trip raises here (EF Core over Npgsql, no retrying execution strategy): the server's or the
// driver's (DbException: PostgresException, NpgsqlException carrying a timeout or a broken socket), a save the database refused
// (DbUpdateException, its concurrency form included) and EF's own state errors (InvalidOperationException, ObjectDisposedException
// among them: a closed or broken connection, a finished transaction). A catch around nothing but database work that must not fail
// its caller narrows to these instead of catching every exception, so a programming error (a null, a bad cast) still surfaces.
// Public so the API's handlers around database work use the same set. BroadCatchRatchetTests counts a catch filtered by
// IsStoreFault as narrow.
public static class DatabaseFaults
{
    public static bool IsStoreFault(Exception exception) => exception is DbException or DbUpdateException or InvalidOperationException;
}
