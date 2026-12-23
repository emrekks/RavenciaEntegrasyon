using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// The owner-facing words of the open-return scan's warnings.
internal static class ReturnLifecycleTexts
{
    // The marketplace answered "not found" for a return the panel still holds as open.
    public static string RemoteReturnNotFound(string? platformCode) =>
        $"{MarketplaceDisplayNames.Of(platformCode, "Pazaryeri")} açık iade talebini bulamadı; paneldeki iade durumu değiştirilmedi. İadeyi pazaryerinin kendi panelinden kontrol edin.";
}
