using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace MarketplaceHub.Infrastructure.Persistence;

// A link to a tenant's row carries the tenant (TenantId, X), so that the database refuses another tenant's row. EF would give each such key
// an index of its own beside the one that already begins with X. X is one row's id, so that index finds the same rows and the second
// would only cost every write of a job. For the links below EF adds none; the entity's configuration names the index that serves it.
internal sealed class TenantLinkIndexConvention(ProviderConventionSetBuilderDependencies dependencies) : ForeignKeyIndexConvention(dependencies)
{
    private static readonly HashSet<(Type Entity, string Property)> ServedById =
    [
        (typeof(JobAttempt), nameof(JobAttempt.JobId)),
        (typeof(JobVariantResult), nameof(JobVariantResult.JobId)),
        (typeof(JobReadSummary), nameof(JobReadSummary.JobId)),
        (typeof(IntegrationJobAcknowledgement), nameof(IntegrationJobAcknowledgement.JobId)),
        (typeof(PanelNotificationUserState), nameof(PanelNotificationUserState.NotificationId)),
        (typeof(PushClaim), nameof(PushClaim.NotificationId)),
        (typeof(PushDelivery), nameof(PushDelivery.NotificationId)),
        (typeof(PushDelivery), nameof(PushDelivery.DeviceId)),
        (typeof(CommissionTariffPick), nameof(CommissionTariffPick.RowId)),
        (typeof(ProductMedia), nameof(ProductMedia.FileAssetId)),
        (typeof(ProductSizeChart), nameof(ProductSizeChart.FileAssetId)),
        (typeof(ProductSizeChart), nameof(ProductSizeChart.LastGeneratedAssetId)),
        (typeof(ProductModelSizeChart), nameof(ProductModelSizeChart.FileAssetId)),
        (typeof(ShipmentDocument), nameof(ShipmentDocument.FileAssetId)),
        (typeof(ReturnEvidence), nameof(ReturnEvidence.FileAssetId)),
    ];

    protected override IConventionIndex? CreateIndex(IReadOnlyList<IConventionProperty> properties, bool unique, IConventionEntityTypeBuilder entityTypeBuilder) =>
        properties is [{ Name: "TenantId" }, var link] && ServedById.Contains((entityTypeBuilder.Metadata.ClrType, link.Name)) ? null : base.CreateIndex(properties, unique, entityTypeBuilder);
}
