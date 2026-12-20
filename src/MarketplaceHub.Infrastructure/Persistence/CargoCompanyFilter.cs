using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The cargo company choice of the order and return lists (CargoCompanies): "PTT Kargo" stands for every provider name the
// tenant's rows were stored under ("ptt", "PTT Kargo", "PTT Kargo Marketplace", "PTT Posta"). The names are read once
// before the queries filter, so the database compares stored values only; the order facets count each company once.
internal static class CargoCompanyFilter
{
    // The order options with the chosen company's stored package names; as given without a choice or once read.
    public static async Task<OrderListQuery> WithPackageNamesAsync(AppDbContext db, Guid tenantId, OrderListQuery options, CancellationToken cancellationToken)
    {
        if (Chosen(options.Cargo) is not { } cargo || options.CargoNames is not null) return options;
        var stored = await db.ShipmentPackages.AsNoTracking()
            .Where(package => package.TenantId == tenantId && package.CargoProviderExternalId != null && package.CargoProviderExternalId != "")
            .Select(package => package.CargoProviderExternalId).Distinct().ToListAsync(cancellationToken);
        return options with { CargoNames = CargoCompanies.StoredNames(cargo, stored) };
    }

    // The chosen company's stored claim names, for the return list's database filter; null without a choice.
    public static async Task<string[]?> ClaimNamesAsync(AppDbContext db, Guid tenantId, string? choice, CancellationToken cancellationToken)
    {
        if (Chosen(choice) is not { } cargo) return null;
        var stored = await db.ReturnClaims.AsNoTracking().Where(claim => claim.TenantId == tenantId && claim.CargoProviderName != null && claim.CargoProviderName != "")
            .Select(claim => claim.CargoProviderName).Distinct().ToListAsync(cancellationToken);
        return CargoCompanies.StoredNames(cargo, stored);
    }

    // The orders with a current package under one of the company's stored names (WithPackageNamesAsync); unread, the name
    // as given.
    public static IQueryable<Order> Orders(IQueryable<Order> query, OrderListQuery options, IQueryable<ShipmentPackage> currentPackages)
    {
        if (Chosen(options.Cargo) is not { } cargo) return query;
        var names = options.CargoNames ?? [cargo];
        return query.Where(x => currentPackages.Any(package => package.TenantId == x.TenantId && package.OrderId == x.Id
            && package.CargoProviderExternalId != null && names.Contains(package.CargoProviderExternalId)));
    }

    // The claims under one of the company's stored names (ClaimNamesAsync read them for this choice).
    public static IQueryable<ReturnClaim> Claims(IQueryable<ReturnClaim> query, string? choice, IReadOnlyCollection<string>? names)
    {
        if (Chosen(choice) is null) return query;
        var stored = names ?? throw new InvalidOperationException("The cargo choice's stored names were not read (CargoCompanyFilter.ClaimNamesAsync).");
        return query.Where(claim => claim.CargoProviderName != null && stored.Contains(claim.CargoProviderName));
    }

    // Orders per company over packages that name a provider: a company of one stored name takes that name's count; an order
    // whose packages hold two names of one company ("ptt", "PTT Posta") counts once. "***" is no company.
    public static async Task<Dictionary<string, int>> OrderCountsAsync(IQueryable<ShipmentPackage> packages, CancellationToken cancellationToken)
    {
        var byName = await packages.Select(package => new { package.OrderId, Cargo = package.CargoProviderExternalId! }).Distinct()
            .GroupBy(row => row.Cargo).Select(group => new { Cargo = group.Key, Count = group.Count() }).ToListAsync(cancellationToken);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var company in byName.GroupBy(row => CargoCompanies.Name(row.Cargo), StringComparer.OrdinalIgnoreCase))
        {
            if (company.Key is null) continue;
            var names = company.Select(row => row.Cargo).ToArray();
            counts[company.Key] = names.Length == 1 ? company.Single().Count
                : await packages.Where(package => names.Contains(package.CargoProviderExternalId!)).Select(package => package.OrderId).Distinct().CountAsync(cancellationToken);
        }
        return counts;
    }

    private static string? Chosen(string? choice) => choice?.Trim() is { Length: > 0 } cargo && cargo != "ALL" ? cargo : null;
}
