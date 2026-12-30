using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// G5: the settings that decide what the panel does on the marketplace's side (writing to it, creating invoices), whether the
// store's orders count as waiting for an invoice, and which
// store or environment it talks to. A value sent back unchanged is not a change, so an edit form that posts every field
// still works for operations users.
internal static class ConnectionSettingsChangePolicy
{
    // The environment and store are no setting at all: they cannot be changed (MarketplaceConnectionService.ScopeImmutable).
    public static bool TouchesProtectedSettings(UpdateConnectionCommand command, bool currentExternalWrites, bool currentInvoiceCreation, bool currentInvoiceTracking) =>
        command.ExternalWritesEnabled is { } writes && writes != currentExternalWrites
        || command.InvoiceCreationEnabled is { } invoices && invoices != currentInvoiceCreation
        || command.InvoiceTrackingEnabled is { } tracking && tracking != currentInvoiceTracking;
}

internal static class ConnectionActivationPolicy
{
    // A disabled connection comes back only on a connection test newer than
    // the moment it was disabled; connections disabled before the time was
    // kept (DisabledAt null) keep the earlier rule.
    public static bool HasTestSinceDisabled(DateTimeOffset? lastSuccessAt, DateTimeOffset? disabledAt) =>
        disabledAt is null || lastSuccessAt > disabledAt;
}
