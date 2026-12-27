using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// AppendOnlyRows.Check (the AppendOnlyGuard step), rule by rule: which tracked state of which append-only or immutable row is refused, with
// which message, and which message wins when one save breaks several rules (the order of the rules). Written against the guard as
// it stood before its single-pass rewrite (17 Dec 2026) and kept as the proof that the rewrite refuses exactly what it refused.
// The context has no database: the guard runs before anything is sent.
public sealed class AppendOnlyGuardTests
{
    // The rules in the order the guard checks them, with the message each throws.
    private static readonly (Type Type, string Message)[] Rules =
    [
        (typeof(AuditLog), "Audit log is append-only."),
        (typeof(OrderStatusHistory), "Order status history is append-only."),
        (typeof(ProductChangeEntry), "Product change entries are append-only."),
        (typeof(InvoiceLine), "Invoice lines are immutable snapshots."),
        (typeof(InvoicePartySnapshot), "Invoice party snapshots are immutable."),
        (typeof(InvoiceDocument), "Invoice documents are immutable."),
        (typeof(InvoiceSubmissionAttempt), "Invoice submission attempts are append-only."),
        (typeof(MarketplaceDelivery), "Marketplace delivery attempts are append-only."),
        (typeof(MarketplaceInvoiceReferenceHistory), "Marketplace invoice reference history is append-only."),
    ];

    private static AppDbContext ModelOnlyContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);

    private static object NewKey(Type type) =>
        type == typeof(Guid) ? Guid.CreateVersion7()
        : type == typeof(long) ? Random.Shared.NextInt64(1, long.MaxValue)
        : type == typeof(int) ? Random.Shared.Next(1, int.MaxValue)
        : type == typeof(string) ? Guid.NewGuid().ToString("N")
        : throw new NotSupportedException($"No test key for {type.Name}");

    // A row of the type with its key set (an attached row with an unset key would be taken as new). A submission attempt carries
    // an outcome: the guard reads its original value.
    private static object Row(AppDbContext db, Type type, string outcome = "SUCCEEDED")
    {
        var row = Activator.CreateInstance(type)!;
        foreach (var key in db.Model.FindEntityType(type)!.FindPrimaryKey()!.Properties)
            key.PropertyInfo!.SetValue(row, NewKey(key.ClrType));
        if (row is InvoiceSubmissionAttempt attempt) attempt.Outcome = outcome;
        if (row is InvoiceDocument document) document.DocumentType = "PDF";
        return row;
    }

    private static object Track(AppDbContext db, Type type, EntityState state, string outcome = "SUCCEEDED")
    {
        var row = Row(db, type, outcome);
        if (state == EntityState.Added) db.Add(row);
        else db.Entry(row).State = state;
        return row;
    }

    // What the guard does with one row of the type in the state: the message it throws, or null.
    private static string? Expected(Type type, EntityState state) => state switch
    {
        EntityState.Added or EntityState.Unchanged => null,
        EntityState.Deleted when type == typeof(ProductChangeEntry) => null,
        _ => Rules.Single(x => x.Type == type).Message,
    };

    public static TheoryData<int, EntityState> EveryTypeAndState()
    {
        var data = new TheoryData<int, EntityState>();
        for (var rule = 0; rule < Rules.Length; rule++)
            foreach (var state in new[] { EntityState.Added, EntityState.Unchanged, EntityState.Modified, EntityState.Deleted })
                data.Add(rule, state);
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryTypeAndState))]
    public void Each_type_in_each_state_is_refused_or_let_through_as_its_rule_says(int rule, EntityState state)
    {
        using var db = ModelOnlyContext();
        var type = Rules[rule].Type;
        // Every column marked changed: for an invoice document that is more than its one allowed change.
        Track(db, type, state);
        var expected = Expected(type, state);
        if (expected is null)
            AppendOnlyRows.Check(db.ChangeTracker);
        else
            Assert.Equal(expected, Assert.Throws<InvalidOperationException>(() => AppendOnlyRows.Check(db.ChangeTracker)).Message);
    }

    [Fact]
    public async Task A_refused_row_fails_the_save_itself_with_the_guards_message()
    {
        await using var db = ModelOnlyContext();
        Track(db, typeof(AuditLog), EntityState.Modified);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        Assert.Equal("Audit log is append-only.", failure.Message);
    }

    [Fact]
    public void A_product_change_entry_may_be_deleted_but_not_changed()
    {
        using var db = ModelOnlyContext();
        var entry = (ProductChangeEntry)Track(db, typeof(ProductChangeEntry), EntityState.Deleted);
        AppendOnlyRows.Check(db.ChangeTracker);
        db.Entry(entry).State = EntityState.Modified;
        Assert.Equal("Product change entries are append-only.", Assert.Throws<InvalidOperationException>(() => AppendOnlyRows.Check(db.ChangeTracker)).Message);
    }

    [Fact]
    public void An_attempt_still_started_takes_its_outcome_once_and_is_fixed_afterwards()
    {
        using var db = ModelOnlyContext();
        var started = (InvoiceSubmissionAttempt)Track(db, typeof(InvoiceSubmissionAttempt), EntityState.Unchanged, "STARTED");
        started.Outcome = "SUCCEEDED";
        // The guard finds the change itself (the tracker is not told).
        AppendOnlyRows.Check(db.ChangeTracker);
        Assert.Equal(EntityState.Modified, db.Entry(started).State);

        using var done = ModelOnlyContext();
        var finished = (InvoiceSubmissionAttempt)Track(done, typeof(InvoiceSubmissionAttempt), EntityState.Unchanged, "SUCCEEDED");
        finished.Outcome = "FAILED";
        Assert.Equal("Invoice submission attempts are append-only.", Assert.Throws<InvalidOperationException>(() => AppendOnlyRows.Check(done.ChangeTracker)).Message);

        // A started attempt is never deleted.
        using var deleted = ModelOnlyContext();
        Track(deleted, typeof(InvoiceSubmissionAttempt), EntityState.Deleted, "STARTED");
        Assert.Equal("Invoice submission attempts are append-only.", Assert.Throws<InvalidOperationException>(() => AppendOnlyRows.Check(deleted.ChangeTracker)).Message);
    }

    [Fact]
    public void An_invoice_document_takes_its_missing_link_and_nothing_else()
    {
        using var db = ModelOnlyContext();
        var document = (InvoiceDocument)Track(db, typeof(InvoiceDocument), EntityState.Unchanged);
        document.PermanentUrl = "https://documents.example.test/fetched.pdf";
        AppendOnlyRows.Check(db.ChangeTracker);
        Assert.Equal(EntityState.Modified, db.Entry(document).State);

        document.Sha256 = "DDEEFF";
        Assert.Equal("Invoice documents are immutable.", Assert.Throws<InvalidOperationException>(() => AppendOnlyRows.Check(db.ChangeTracker)).Message);
    }

    // first: the rule whose message must win. Every rule from it to the last is broken, the rows tracked last rule first, so the
    // message follows the order of the rules and not the order of the tracker.
    public static TheoryData<int> FirstBrokenRule()
    {
        var data = new TheoryData<int>();
        for (var rule = 0; rule < Rules.Length; rule++) data.Add(rule);
        return data;
    }

    [Theory]
    [MemberData(nameof(FirstBrokenRule))]
    public void When_several_rules_are_broken_the_first_rule_speaks(int first)
    {
        using var db = ModelOnlyContext();
        for (var rule = Rules.Length - 1; rule >= first; rule--)
        {
            // Rows the guard lets through stand between them.
            Track(db, Rules[rule].Type, EntityState.Added);
            Track(db, Rules[rule].Type, EntityState.Unchanged);
            Track(db, Rules[rule].Type, EntityState.Modified);
        }
        Assert.Equal(Rules[first].Message, Assert.Throws<InvalidOperationException>(() => AppendOnlyRows.Check(db.ChangeTracker)).Message);
    }

    [Fact]
    public void Rows_of_other_types_are_never_refused()
    {
        using var db = ModelOnlyContext();
        Track(db, typeof(Order), EntityState.Modified);
        Track(db, typeof(Product), EntityState.Deleted);
        Track(db, typeof(IntegrationJob), EntityState.Modified);
        AppendOnlyRows.Check(db.ChangeTracker);
    }

    // The cost (17 Dec 2026): the guard ran one Entries<T>() per rule, and each ran a change detection over every tracked row
    // (nine full scans per save, up to 338 ms on live in a worker save tracking thousands of rows). Counted, not timed: one
    // detection per run of the guard, however many rows and rules.
    [Fact]
    public void One_run_of_the_guard_detects_changes_once()
    {
        using var db = ModelOnlyContext();
        for (var row = 0; row < 2_000; row++)
            Track(db, Rules[row % Rules.Length].Type, EntityState.Unchanged);
        Track(db, typeof(Order), EntityState.Modified);
        var detections = 0;
        db.ChangeTracker.DetectingAllChanges += (_, _) => detections++;
        AppendOnlyRows.Check(db.ChangeTracker);
        Assert.Equal(1, detections);

        // A refused save as well: the pass ends before it throws.
        Track(db, typeof(MarketplaceInvoiceReferenceHistory), EntityState.Deleted);
        detections = 0;
        Assert.Throws<InvalidOperationException>(() => AppendOnlyRows.Check(db.ChangeTracker));
        Assert.Equal(1, detections);
    }

    // The save detects the changes once, in its ChangeDetection step, and the guard and the three checks read that result with
    // automatic detection off: a change the tracker was not told of is still refused, one detection is all the refused save pays,
    // and the context detects again afterwards.
    [Fact]
    public async Task A_save_detects_changes_once_before_the_guard_and_switches_detection_back()
    {
        await using var db = ModelOnlyContext();
        for (var row = 0; row < 500; row++)
            Track(db, Rules[row % Rules.Length].Type, EntityState.Unchanged);
        var log = (AuditLog)Track(db, typeof(AuditLog), EntityState.Unchanged);
        log.Reason = "changed without telling the tracker";
        var detections = 0;
        db.ChangeTracker.DetectingAllChanges += (_, _) => detections++;
        db.SaveHookTrace = [];

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.Equal("Audit log is append-only.", failure.Message);
        Assert.Equal(1, detections);
        Assert.Equal(["ChangeDetection", "AppendOnlyGuard"], db.SaveHookTrace);
        Assert.True(db.ChangeTracker.AutoDetectChangesEnabled);
    }

    [Fact]
    public async Task A_context_set_to_detect_nothing_is_left_so()
    {
        await using var db = ModelOnlyContext();
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        Track(db, typeof(OrderStatusHistory), EntityState.Deleted);
        var detections = 0;
        db.ChangeTracker.DetectingAllChanges += (_, _) => detections++;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.Equal("Order status history is append-only.", failure.Message);
        Assert.Equal(0, detections);
        Assert.False(db.ChangeTracker.AutoDetectChangesEnabled);
    }

    // The last check (OrderCustomerSearchNameCheck) still runs inside the block with automatic detection off: a save it
    // refuses has paid one detection, so a check moved out of the block (and detecting again) fails here.
    [Fact]
    public async Task A_save_refused_by_the_last_check_detects_changes_once()
    {
        await using var db = ModelOnlyContext();
        for (var row = 0; row < 500; row++)
            Track(db, Rules[row % Rules.Length].Type, EntityState.Unchanged);
        var order = (Order)Row(db, typeof(Order));
        order.BuyerType = OrderBuyerTypes.Resolve(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson);
        order.CustomerSearchName = "not the name its snapshots give";
        order.CustomerSearchStamp = Guid.CreateVersion7();
        db.Add(order);
        var detections = 0;
        db.ChangeTracker.DetectingAllChanges += (_, _) => detections++;
        db.SaveHookTrace = [];

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());

        Assert.Contains("customer search name", failure.Message, StringComparison.Ordinal);
        Assert.Equal(["ChangeDetection", "AppendOnlyGuard", "TenantWriteGuard", "IntegrationJobMetadataCheck", "OrderBuyerTypeCheck", "OrderCustomerSearchNameCheck"], db.SaveHookTrace);
        Assert.Equal(1, detections);
        Assert.True(db.ChangeTracker.AutoDetectChangesEnabled);
    }
}
