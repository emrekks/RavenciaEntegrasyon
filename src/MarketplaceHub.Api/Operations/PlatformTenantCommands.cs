using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Operations;

// The platform endpoints' work from the server's own console, for when the panel does not answer: run inside the API container with
// MARKETPLACEHUB_BREAK_GLASS_AUTHORIZED=true (BreakGlassService).
//   tenant list
//   tenant disable <code> "<reason>"
//   tenant enable <code> "<reason>"
public static class PlatformTenantCommands
{
    // Whether the arguments were a tenant command; an incomplete one never gets here (CommandLine.Refusal). A closing or reopening that is
    // refused ends the process with an error.
    public static async Task<bool> RunAsync(string[] args, IServiceProvider services, TextWriter output, CancellationToken cancellationToken)
    {
        if (args is not ["tenant", ..]) return false;
        await using var scope = services.CreateAsyncScope();
        var tenants = scope.ServiceProvider.GetRequiredService<PlatformTenantService>();
        if (args is ["tenant", "list"])
        {
            BreakGlassService.EnsureAuthorized("list");
            foreach (var row in (await tenants.ListAsync(cancellationToken)).Items)
                await output.WriteLineAsync($"{row.Code}\t{row.State}{(row.Own ? " (own)" : "")}\tstores={row.Stores} failing={row.FailingStores} waiting={row.WaitingJobs}\tlast order read={row.LastOrderReadAt:u}");
            return true;
        }
        if (args is not ["tenant", "disable" or "enable", var code, var reason]) throw new ArgumentException("Not a tenant command.");
        BreakGlassService.EnsureAuthorized(reason);
        if (await tenants.FindAsync(code, cancellationToken) is not { } id) throw new InvalidOperationException("Tenant not found.");
        var correlation = Guid.NewGuid().ToString("N");
        var outcome = args[1] == "disable"
            ? await tenants.CloseAsync(id, null, reason, correlation, cancellationToken)
            : await tenants.ReopenAsync(id, null, reason, correlation, cancellationToken);
        await output.WriteLineAsync($"tenant {args[1]} {code}: {outcome}");
        if (outcome is PlatformTenantChange.Own) throw new InvalidOperationException("The platform administrator works in this tenant; it cannot be closed.");
        if (outcome is PlatformTenantChange.StillRunning) throw new InvalidOperationException("A send that began before the closing is not over yet; try again in a few minutes.");
        if (outcome is PlatformTenantChange.BeingDeleted) throw new InvalidOperationException("The tenant is to be deleted for good, or was; the platform administrator can take the request back until it begins.");
        return true;
    }
}
