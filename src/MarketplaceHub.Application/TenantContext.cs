namespace MarketplaceHub.Application;

// The signed-in user of a request and the tenant it works for.
public sealed record TenantContext(Guid UserId, Guid TenantId, string Role);

public interface ITenantContextAccessor
{
    TenantContext? Current { get; }
}
