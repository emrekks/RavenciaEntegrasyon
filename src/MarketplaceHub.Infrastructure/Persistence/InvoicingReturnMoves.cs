using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    public const int MaximumReturnMoveBatch = InvoiceReturnMoveService.MaximumReturnMoveBatch;
    internal const string ReturnMovedAction = InvoiceReturnMoveService.ReturnMovedAction;
    internal const string ReturnMoveUndoneAction = InvoiceReturnMoveService.ReturnMoveUndoneAction;

    public Task<ServiceResult<InvoiceReturnMoveResult>> MoveToReturnsAsync(Guid tenantId, Guid userId, InvoiceReturnMoveCommand command, bool undo, string correlationId, CancellationToken cancellationToken) =>
        new InvoiceReturnMoveService(db, timeProvider).MoveToReturnsAsync(tenantId, userId, command, undo, correlationId, cancellationToken);
}
