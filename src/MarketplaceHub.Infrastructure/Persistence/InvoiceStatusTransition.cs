using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-002 closing work (phase B, step a): the one door an invoice's state is written through. The state is its Status, its LastErrorCode
// and its ExternalReference, which the bell's invoice problem notices read (AppDbContext's InvoiceProblemCapture step compares them with
// the values the context read), and the delivery-retry counters (DeliveryRetryAttempts, DeliveryRetryNextAt), which the same step reads
// to tell an attempt being planned from its outcome. About 140 places in 13 files assigned them directly.
//
// This changes nothing about what a save does: every method assigns exactly the fields its name says, unconditionally, in the order
// of its parameters, and captures nothing and announces nothing; the SaveChanges steps are where they were. What it gives is the
// seam a later step needs: a transition of an invoice named at the place it happens (the compound methods are the ones the old code
// wrote together, in that order), so "the state before" can be taken, and the notice called, in one place instead of at ~140.
// InvoiceStatusWriterArchitectureTests fails when code outside this class sets one of the fields of an invoice (it reads the
// compiled assemblies, so it knows the type), except where a new invoice is built.
public static class InvoiceStatusTransition
{
    public static void SetStatus(Invoice invoice, InvoiceStatus status) => invoice.Status = status;

    public static void SetErrorCode(Invoice invoice, string? errorCode) => invoice.LastErrorCode = errorCode;

    // The error code is dropped (an earlier failure that a later success settles, or a retry that starts clean).
    public static void ClearError(Invoice invoice) => invoice.LastErrorCode = null;

    public static void SetExternalReference(Invoice invoice, string? externalReference) => invoice.ExternalReference = externalReference;

    public static void SetDeliveryRetryAttempts(Invoice invoice, int attempts) => invoice.DeliveryRetryAttempts = attempts;

    public static void CountDeliveryAttempt(Invoice invoice) => invoice.DeliveryRetryAttempts++;

    public static void SetDeliveryRetryNextAt(Invoice invoice, DateTimeOffset? nextAt) => invoice.DeliveryRetryNextAt = nextAt;

    // The status and the error code together, in that order (the places that wrote the two one after the other).
    public static void Move(Invoice invoice, InvoiceStatus status, string? errorCode)
    {
        invoice.Status = status;
        invoice.LastErrorCode = errorCode;
    }

    // The delivery-retry attempts and the next due time together, in that order.
    public static void SetDeliveryRetry(Invoice invoice, int attempts, DateTimeOffset? nextAt)
    {
        invoice.DeliveryRetryAttempts = attempts;
        invoice.DeliveryRetryNextAt = nextAt;
    }
}
