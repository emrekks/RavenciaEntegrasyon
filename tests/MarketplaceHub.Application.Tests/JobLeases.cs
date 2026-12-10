using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceHub.Application.Tests;

// The lease service as a test builds it by hand: the way the container builds it (a JobErrorMask over a data protection provider), with
// a throwaway protection provider, so a test that saved no credential masks nothing and every path through CompleteAsync is the real one.
internal static class JobLeases
{
    public static JobErrorMask Mask(IDataProtectionProvider? protection = null) => new(protection ?? new EphemeralDataProtectionProvider(), NullLogger<JobErrorMask>.Instance);

    public static JobLeaseService For(AppDbContext db, TokenHasher hasher, TimeProvider timeProvider, IDataProtectionProvider? protection = null) =>
        new(db, hasher, timeProvider, Mask(protection));
}
