using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Owner, 11 Dec 2026 (Shopify too since 22 Dec 2026): a webhook write obeys the external write switches, and the gate for it is in
// InstantNotificationService (WebhookWritesClosed). These scans keep it the only way in: the four port methods that
// change a registration at a marketplace are called only there (and forwarded by the port router to the adapters), and the
// exception that removes a webhook with the switches off, RemoveForDeletedConnectionAsync, is called only by Bağlantıyı Sil.
public sealed partial class WebhookWriteCallerArchitectureTests
{
    [GeneratedRegex(@"\.(?:Create|Delete|Activate|Deactivate)WebhookAsync\s*\(")]
    private static partial Regex WebhookWriteCall();

    [GeneratedRegex(@"\.RemoveForDeletedConnectionAsync\s*\(")]
    private static partial Regex DeletedConnectionRemovalCall();

    // The service with the gate (its calls and the decorator that clears the status cache) and the router that hands a
    // call on to the marketplace's adapter. A new caller would pass the gate by.
    private static readonly string[] WebhookWriteCallers =
    [
        "src/MarketplaceHub.Infrastructure/MarketplacePortRouter.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/InstantNotificationService.cs",
    ];

    // The connection deletion (CloseMarketplaceWebhookAsync), the one flow allowed to remove a webhook with writes off.
    private static readonly string[] DeletedConnectionRemovalCallers = ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs"];

    private static List<string> Callers(Regex pattern) =>
        ArchitectureSource.Files("src").Where(file => pattern.IsMatch(file.Code)).Select(file => file.File).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void Only_the_gated_service_and_the_port_router_call_the_webhook_write_methods() =>
        Assert.Equal(WebhookWriteCallers.Order(StringComparer.Ordinal), Callers(WebhookWriteCall()));

    [Fact]
    public void Only_the_connection_deletion_removes_a_webhook_past_the_write_switches() =>
        Assert.Equal(DeletedConnectionRemovalCallers, Callers(DeletedConnectionRemovalCall()));

    [Theory]
    [InlineData("var created = await marketplace.CreateWebhookAsync(context, url, user, password, ct);", true)]
    [InlineData("await port.DeactivateWebhookAsync (context, id, ct);", true)]
    [InlineData("public async Task<AdapterResult<bool>> DeleteWebhookAsync(AdapterContext context, string externalId, CancellationToken ct)", false)]
    [InlineData("var listed = await marketplace.ListWebhooksAsync(context, ct);", false)]
    public void The_call_pattern_catches_calls_and_not_declarations_or_reads(string line, bool caught) =>
        Assert.Equal(caught, WebhookWriteCall().IsMatch(line));
}
