namespace MarketplaceHub.Application;

// An account whose sign-in is refused for a while after wrong passwords or codes. The API keeps the blocks per sending network in memory
// (Api SignInThrottle); a process without them (the worker, a server command) has none to tell of.
public sealed record SignInBlock(DateTimeOffset Since, DateTimeOffset Until);

public interface ISignInBlocks
{
    // The block of the account that ends last, or null: no network is blocked for it.
    SignInBlock? Of(Guid userId);
    // Every network may try the account again. The next block of each is as long as it would have been, and the networks it signed in from stay trusted.
    void Clear(Guid userId);
}
