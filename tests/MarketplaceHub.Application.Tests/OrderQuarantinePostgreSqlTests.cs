using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Sipariş karantinası (3 Dec 2026), against PostgreSQL: on every marketplace an order the intake refuses gets one row the
// owner sees, its bell notice is raised once, "Yeniden Oku" queues a read of it by its number whose run resolves the row;
// the row and its notice hold no customer data.
[Collection("postgres-integration")]
public sealed class OrderQuarantinePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Made-up customer values of the refused record: none of them may reach the row, its notice or the issues.
    private const string CustomerName = "Quarantine Testkişi";
    private const string CustomerPhone = "05009998877";
    private const string CustomerStreet = "Deneme Sokak 42";

    public static TheoryData<string> Platforms => ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];

    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task ARefusedOrderIsQuarantinedOnceAndTheOwnersQueuedReadImportsAndResolvesIt(string platform)
    {
        var (tenant, connection) = await SeedAsync(platform);
        var number = $"QRN-{platform}-{Guid.NewGuid():N}"[..40];
        var port = new AnswerPort(_ => Broken(number));

        // Read twice while the marketplace record has neither lines nor packages: refused, one row, one bell notice.
        for (var read = 0; read < 2; read++)
        {
            await using var db = fixture.CreateContext();
            await Processor(db, port).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.OrderSync),
                JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = number }), $"quarantine-{platform}-{read}", CancellationToken.None);
        }
        OrderQuarantineEntry entry;
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.Orders.AnyAsync(x => x.TenantId == tenant.Id));
            entry = await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal((connection.Id, platform, number, "ORDER_CONTRACT_INVALID", OrderQuarantinePolicy.Waiting), (entry.ConnectionId, entry.PlatformCode, entry.ExternalOrderId, entry.ReasonCode, entry.Status));
            var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix));
            Assert.Equal(OrderQuarantinePolicy.NoticeKey(entry.Id), notice.ClientKey);
            Assert.Contains(number, notice.Message, StringComparison.Ordinal);
            var list = await OrderQuarantineActions.ListAsync(db, tenant.Id, DateTimeOffset.UtcNow, includeResolved: false, CancellationToken.None);
            Assert.Equal((1, 1), (list.OpenCount, list.UnseenCount));
            Assert.Equal(OrderQuarantinePolicy.Reason("ORDER_CONTRACT_INVALID"), Assert.Single(list.Items).Reason);
            await AssertNoCustomerDataAsync(db, tenant.Id);
        }

        // The marketplace has completed the record: "Yeniden Oku" queues the store's read of the order by its number (no read
        // in the request); the worker's run of that job imports it and the import resolves the row.
        port.Answer = _ => Complete(number);
        port.Read.Clear();
        var jobId = await QueueRereadAsync(tenant.Id, entry.Id);
        Assert.Empty(port.Read);
        await RunJobAsync(tenant.Id, connection.Id, jobId, port);
        await using var verification = fixture.CreateContext();
        Assert.True(await verification.Orders.AnyAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == number));
        var resolved = await verification.OrderQuarantine.AsNoTracking().SingleAsync(x => x.Id == entry.Id);
        Assert.Equal(OrderQuarantinePolicy.Resolved, resolved.Status);
        Assert.NotNull(resolved.ResolvedAt);
        var counts = await OrderQuarantineActions.CountAsync(verification, tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal((0, 0), (counts.OpenCount, counts.UnseenCount));
        Assert.Equal(1, await verification.PanelNotifications.CountAsync(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix)));
    }

    // An order a mapper refused in a window read (AdapterPageIssue naming its number) is quarantined; the owner's "Görüldü"
    // takes it off the problem count; a queued read that still finds it refused counts the try and puts it back to waiting;
    // a row still asked for is read first by the next window read, which imports it.
    [PostgreSqlFact]
    public async Task AMapperRefusalIsQuarantinedSeenAndItsQueuedReadsAreRecordedOnTheRow()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        var number = $"PTT-QRN{Guid.NewGuid():N}"[..20];
        var page = new AdapterPageResult<RemoteOrder>([], null, false, Issues: [new AdapterPageIssue("ORDER_PACKAGE_INVALID", number, $"Sipariş {number} içeri alınmadı.", number)]);
        var port = new AnswerPort(_ => Broken(number), () => page);
        await RunWindowReadAsync(tenant.Id, connection.Id, port, "quarantine-mapper");
        Guid id;
        await using (var db = fixture.CreateContext())
        {
            var entry = await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            id = entry.Id;
            Assert.Equal("ORDER_PACKAGE_INVALID", entry.ReasonCode);
            var seen = await OrderQuarantineActions.MarkSeenAsync(db, tenant.Id, Guid.CreateVersion7(), new OrderQuarantineSeenCommand([id]), DateTimeOffset.UtcNow, "quarantine-seen", CancellationToken.None);
            Assert.Equal(1, seen.Value!.Marked);
            var count = await OrderQuarantineActions.CountAsync(db, tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal((1, 0), (count.OpenCount, count.UnseenCount));
            Assert.NotNull((await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ClientKey == OrderQuarantinePolicy.NoticeKey(id))).ReadAt);
        }
        // A queued read that still finds the record refused: one try more, waiting again.
        var firstJob = await QueueRereadAsync(tenant.Id, id);
        await using (var db = fixture.CreateContext())
            Assert.Equal(OrderQuarantinePolicy.RereadRequested, (await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.Id == id)).Status);
        await RunJobAsync(tenant.Id, connection.Id, firstJob, port);
        await using (var db = fixture.CreateContext())
        {
            var row = await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal((OrderQuarantinePolicy.Waiting, 1), (row.Status, row.AttemptCount));
            Assert.NotNull(row.LastAttemptAt);
        }
        // Asked for again; the job does not run before the next window read, which reads the row first and imports it.
        await QueueRereadAsync(tenant.Id, id);
        port.Answer = _ => Complete(number);
        page = new AdapterPageResult<RemoteOrder>([], null, false);
        port.Read.Clear();
        await RunWindowReadAsync(tenant.Id, connection.Id, port, "quarantine-next-read");
        Assert.Contains(number, port.Read);
        await using var verification = fixture.CreateContext();
        Assert.True(await verification.Orders.AnyAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == number));
        Assert.Equal(OrderQuarantinePolicy.Resolved, (await verification.OrderQuarantine.AsNoTracking().SingleAsync(x => x.Id == id)).Status);
    }

    public static TheoryData<string, bool> StoredOrderReads
    {
        get
        {
            var rows = new TheoryData<string, bool>();
            foreach (var platform in new[] { "SHOPIFY", "N11", "PAZARAMA", "TRENDYOL", "PTTAVM" })
            {
                rows.Add(platform, false);
                rows.Add(platform, true);
            }
            return rows;
        }
    }

    // A page refusal of an order the panel has (no quarantine row: the order is not lost) stays while the marketplace's record
    // is unreadable and closes with the read that takes the order again, from a page or by its number.
    [PostgreSqlTheory]
    [MemberData(nameof(StoredOrderReads))]
    public async Task APageRefusalOfAStoredOrderClosesWithTheNextGoodRead(string platform, bool byNumber)
    {
        var (tenant, connection) = await SeedAsync(platform);
        var number = $"QRN-{platform}-{Guid.NewGuid():N}"[..40];
        // n11 and Trendyol name the package, the others the order.
        var identity = platform is "N11" or "TRENDYOL" ? $"{number}-P1" : number;
        var refusal = new AdapterPageIssue("ORDER_PACKAGE_INVALID", identity, $"Sipariş {number} içeri alınmadı.", number);
        AdapterPageResult<RemoteOrder>? page = null;
        var answered = false;
        // One page an answer: a read that walks several windows sees the order in the first.
        var port = new AnswerPort(_ => Complete(number), () =>
        {
            if (answered || page is null) return new AdapterPageResult<RemoteOrder>([], null, false);
            answered = true;
            return page;
        });
        async Task<OperationalIssue> ReadAsync(string? externalOrderId, AdapterPageResult<RemoteOrder>? next)
        {
            (page, answered) = (next, false);
            await using (var db = fixture.CreateContext())
                await Processor(db, port).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.OrderSync),
                    externalOrderId is null ? JsonSerializer.Serialize(new { connectionId = connection.Id }) : JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId }),
                    $"refusal-{Guid.NewGuid():N}", CancellationToken.None);
            Assert.Equal(next is not null, answered);
            await using var verification = fixture.CreateContext();
            return (await verification.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant.Id && x.Code == "ORDER_PACKAGE_INVALID"))!;
        }

        Assert.Null(await ReadAsync(number, null));
        port.Answer = _ => Broken(number);
        Assert.Equal(IssueStatus.Open, (await ReadAsync(null, new([], null, false, Issues: [refusal]))).Status);
        // The page takes the order and refuses a part of it again: still open.
        Assert.Equal(IssueStatus.Open, (await ReadAsync(null, new([Complete(number)], null, false, Issues: [refusal]))).Status);

        if (byNumber) port.Answer = _ => Complete(number);
        var closed = byNumber ? await ReadAsync(number, null) : await ReadAsync(null, new([Complete(number)], null, false));
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (closed.Status, closed.ResolutionKind));
        Assert.NotNull(closed.ResolvedAt);
    }

    // Hepsiburada's paid-order page has a body of its own, but its orders are stored by the same step: a package status without
    // lines, or an order rebuilt from a return claim, is no read of what was refused; the order's own read closes it.
    [PostgreSqlFact]
    public async Task AHepsiburadaRefusalClosesOnlyWithARealReadOfTheOrder()
    {
        var (tenant, connection) = await SeedAsync("HEPSIBURADA");
        var number = $"QRN-HB-{Guid.NewGuid():N}"[..30];
        async Task<IssueStatus> StoreAsync(RemoteOrder order)
        {
            await using (var db = fixture.CreateContext())
            {
                await new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, new JobRunContext()).UpsertOrder(tenant.Id, connection.Id, order, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await using var verification = fixture.CreateContext();
            return await verification.OperationalIssues.Where(x => x.TenantId == tenant.Id && x.Code == "ORDER_PACKAGE_INVALID").Select(x => x.Status).SingleOrDefaultAsync();
        }
        var good = Complete(number);
        await StoreAsync(good);
        await using (var db = fixture.CreateContext())
        {
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = $"order-contract:{connection.Id}:{number}:ORDER_PACKAGE_INVALID", Code = "ORDER_PACKAGE_INVALID", Summary = "Test", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 });
            await db.SaveChangesAsync();
        }
        Assert.Equal(IssueStatus.Open, await StoreAsync(good with { Lines = [], Packages = [good.Packages[0] with { IsStatusObservation = true }] }));
        Assert.Equal(IssueStatus.Open, await StoreAsync(good with { CustomerSnapshotJson = """{"_ravenciaReadModelSource":"RETURN_CLAIM"}""" }));
        Assert.Equal(IssueStatus.Resolved, await StoreAsync(good));
    }

    // A row whose order another path stored counts as resolved at once, and the next order read writes it so.
    [PostgreSqlFact]
    public async Task ARowWhoseOrderIsStoredByAnotherPathIsResolved()
    {
        var (tenant, connection) = await SeedAsync("N11");
        var number = $"N11-QRN-{Guid.NewGuid():N}"[..24];
        await using var db = fixture.CreateContext();
        await OrderQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", number, "ORDER_PACKAGE_INVALID", CancellationToken.None);
        Assert.Equal(1, (await OrderQuarantineActions.CountAsync(db, tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None)).UnseenCount);
        db.Orders.Add(StoredOrder(tenant.Id, connection.Id, number));
        await db.SaveChangesAsync();
        Assert.Equal(0, (await OrderQuarantineActions.CountAsync(db, tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None)).OpenCount);
        Assert.Equal(OrderQuarantinePolicy.Resolved, Assert.Single((await OrderQuarantineActions.ListAsync(db, tenant.Id, DateTimeOffset.UtcNow, true, CancellationToken.None)).Items).Status);
        Assert.Equal(1, await OrderQuarantine.ResolveStoredAsync(db, tenant.Id, connection.Id, CancellationToken.None));
    }

    // A refusal of an order the panel already has (a later read of a stored order, or a mapper refusal naming it) opens
    // no row: the order is not lost.
    [PostgreSqlFact]
    public async Task ARefusalOfAnOrderThePanelHasOpensNoRow()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        var number = $"PTT-HAS{Guid.NewGuid():N}"[..20];
        var page = new AdapterPageResult<RemoteOrder>([], null, false, Issues: [new AdapterPageIssue("ORDER_PACKAGE_INVALID", number, $"Sipariş {number} içeri alınmadı.", number)]);
        var port = new AnswerPort(_ => Complete(number), () => page);
        await RunSingleReadAsync(tenant.Id, connection.Id, number, port, "quarantine-stored");
        port.Answer = _ => Broken(number);
        await RunSingleReadAsync(tenant.Id, connection.Id, number, port, "quarantine-stored-refused");
        await RunWindowReadAsync(tenant.Id, connection.Id, port, "quarantine-stored-window");
        await using var verification = fixture.CreateContext();
        Assert.True(await verification.Orders.AnyAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == number));
        Assert.False(await verification.OrderQuarantine.AnyAsync(x => x.TenantId == tenant.Id));
        Assert.False(await verification.PanelNotifications.AnyAsync(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix)));
    }

    // Orders refused before the quarantine existed (open ORDER_NOT_IMPORTED notices) get their rows on the next order read in
    // one statement, with one summary notice for the store, not one notice each; a later read adds no notice.
    [PostgreSqlFact]
    public async Task EarlierRefusalsAreListedWithOneSummaryNotice()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        var numbers = Enumerable.Range(1, 3).Select(i => $"PTT-OLD{i}{Guid.NewGuid():N}"[..20]).ToArray();
        await using (var db = fixture.CreateContext())
        {
            foreach (var number in numbers)
                db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = OrderIngestionService.OrderNotImportedKey(connection.Id, number), Code = OperationalIssueRetentionService.OrderNotImportedCode, Summary = "Test", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 });
            await db.SaveChangesAsync();
        }
        var port = new AnswerPort(_ => throw new InvalidOperationException("Not due yet."));
        await RunWindowReadAsync(tenant.Id, connection.Id, port, "quarantine-earlier-1");
        await RunWindowReadAsync(tenant.Id, connection.Id, port, "quarantine-earlier-2");
        await using var verification = fixture.CreateContext();
        var rows = await verification.OrderQuarantine.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        Assert.Equal(numbers.Order(StringComparer.Ordinal), rows.Select(x => x.ExternalOrderId).Order(StringComparer.Ordinal));
        Assert.All(rows, row => Assert.Equal((OperationalIssueRetentionService.OrderNotImportedCode, OrderQuarantinePolicy.Waiting), (row.ReasonCode, row.Status)));
        var notice = Assert.Single(await verification.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix)).ToListAsync());
        Assert.Equal((OrderQuarantinePolicy.EarlierNoticeKey(connection.Id), 3), (notice.ClientKey, notice.Count));
    }

    // A package number conflict is not read again by itself: its row needs the owner (NEEDS_REVIEW). An exhausted row
    // leaves the list and the count once seen or 30 days quiet; "include resolved" still shows it.
    [PostgreSqlFact]
    public async Task AConflictNeedsReviewAndAnExhaustedRowRetires()
    {
        var (tenant, connection) = await SeedAsync("N11");
        var conflict = $"N11-CNF-{Guid.NewGuid():N}"[..24];
        var quiet = $"N11-QUI-{Guid.NewGuid():N}"[..24];
        var seen = $"N11-SEE-{Guid.NewGuid():N}"[..24];
        var fresh = $"N11-FRE-{Guid.NewGuid():N}"[..24];
        await using var db = fixture.CreateContext();
        await OrderQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", conflict, "ORDER_PACKAGE_ID_CONFLICT", CancellationToken.None);
        foreach (var number in new[] { quiet, seen, fresh }) await OrderQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", number, "ORDER_PACKAGE_INVALID", CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        await db.OrderQuarantine.Where(x => x.TenantId == tenant.Id && x.ExternalOrderId != conflict).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, OrderQuarantinePolicy.Exhausted));
        await db.OrderQuarantine.Where(x => x.TenantId == tenant.Id && x.ExternalOrderId == quiet).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSeenAt, now.AddDays(-31)).SetProperty(x => x.LastAttemptAt, now.AddDays(-31)));
        await db.OrderQuarantine.Where(x => x.TenantId == tenant.Id && x.ExternalOrderId == seen).ExecuteUpdateAsync(set => set.SetProperty(x => x.SeenAt, now));
        var list = await OrderQuarantineActions.ListAsync(db, tenant.Id, now, includeResolved: false, CancellationToken.None);
        Assert.Equal(new[] { conflict, fresh }.Order(StringComparer.Ordinal), list.Items.Select(x => x.ExternalOrderId).Order(StringComparer.Ordinal));
        Assert.Equal((2, 2), (list.OpenCount, list.UnseenCount));
        var review = list.Items.Single(x => x.ExternalOrderId == conflict);
        Assert.Equal((OrderQuarantinePolicy.NeedsReview, "Elle İnceleme Gerekir"), (review.Status, review.StatusLabel));
        Assert.Contains("elle inceleme", review.Reason, StringComparison.Ordinal);
        Assert.Equal(4, (await OrderQuarantineActions.ListAsync(db, tenant.Id, now, includeResolved: true, CancellationToken.None)).Items.Count);
    }

    // A conflict row stays a manual review after a read of it: the owner's queued read that still does not store the order
    // counts the try and puts it back to NEEDS_REVIEW (no automatic read would bring it in), and so does an automatic re-read.
    [PostgreSqlFact]
    public async Task AConflictRowReadAgainStillNeedsReview()
    {
        var (tenant, connection) = await SeedAsync("N11");
        var conflict = $"N11-CNR-{Guid.NewGuid():N}"[..24];
        await using var db = fixture.CreateContext();
        await OrderQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", conflict, "ORDER_PACKAGE_ID_CONFLICT", CancellationToken.None);
        await db.OrderQuarantine.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, OrderQuarantinePolicy.RereadRequested));
        await OrderQuarantine.AfterRequestedReadAsync(db, tenant.Id, connection.Id, conflict, CancellationToken.None);
        var row = await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal((OrderQuarantinePolicy.NeedsReview, 1), (row.Status, row.AttemptCount));
        await OrderQuarantine.AfterRereadAsync(db, tenant.Id, connection.Id, conflict, spent: false, CancellationToken.None);
        Assert.Equal(OrderQuarantinePolicy.NeedsReview, (await db.OrderQuarantine.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Status);
    }

    // The bell's quarantine notices go to the roles that can act on them (owner, administrator), not to a read-only user.
    [PostgreSqlFact]
    public async Task TheBellShowsQuarantineNoticesToTheRolesThatCanAct()
    {
        var (tenant, connection) = await SeedAsync("N11");
        var now = DateTimeOffset.UtcNow;
        var users = new Dictionary<MembershipRole, Guid>();
        await using (var db = fixture.CreateContext())
        {
            foreach (var role in new[] { MembershipRole.Owner, MembershipRole.ReadOnly })
            {
                var email = $"q-{role}-{Guid.NewGuid():N}@example.test";
                var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = email, Email = email, DisplayName = $"Q {role}", ForcePasswordChange = false, CreatedAt = now, UpdatedAt = now };
                db.Users.Add(user);
                db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenant.Id, UserId = user.Id, Role = role, CreatedAt = now, UpdatedAt = now });
                users[role] = user.Id;
            }
            await db.SaveChangesAsync();
            await OrderQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", $"N11-BEL-{Guid.NewGuid():N}"[..24], "ORDER_PACKAGE_INVALID", CancellationToken.None);
        }
        try
        {
            await using var check = fixture.CreateContext();
            var service = new PanelNotificationService(check, TimeProvider.System);
            Assert.Contains(await service.NewOrdersAsync(tenant.Id, users[MembershipRole.Owner], CancellationToken.None), x => x.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix, StringComparison.Ordinal));
            Assert.DoesNotContain(await service.NewOrdersAsync(tenant.Id, users[MembershipRole.ReadOnly], CancellationToken.None), x => x.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix, StringComparison.Ordinal));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.TenantMemberships.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private async Task AssertNoCustomerDataAsync(AppDbContext db, Guid tenantId)
    {
        var texts = new List<string?>();
        texts.AddRange(await db.OrderQuarantine.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.ExternalOrderId + "|" + x.ReasonCode + "|" + x.PlatformCode).ToListAsync());
        texts.AddRange(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Title + "|" + x.Message + "|" + x.Payload + "|" + x.StoreName).ToListAsync());
        texts.AddRange(await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.DedupeKey + "|" + x.Summary).ToListAsync());
        var list = await OrderQuarantineActions.ListAsync(db, tenantId, DateTimeOffset.UtcNow, true, CancellationToken.None);
        texts.Add(JsonSerializer.Serialize(list));
        Assert.NotEmpty(texts);
        foreach (var text in texts)
            foreach (var secret in new[] { CustomerName, CustomerPhone, CustomerStreet })
                Assert.DoesNotContain(secret, text ?? "", StringComparison.OrdinalIgnoreCase);
    }

    // "Yeniden Oku" through the API's path: the row waits as REREAD_REQUESTED and a single-order read job is queued.
    private async Task<Guid> QueueRereadAsync(Guid tenantId, Guid entryId)
    {
        await using var db = fixture.CreateContext();
        var result = await OrderQuarantineActions.RereadAsync(db, Sales(db), tenantId, Guid.CreateVersion7(), entryId, DateTimeOffset.UtcNow, $"quarantine-reread-{Guid.NewGuid():N}", CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal((OrderQuarantinePolicy.Queued, OrderQuarantinePolicy.RereadRequested), (result.Value!.Outcome, result.Value.Entry.Status));
        return Assert.IsType<Guid>(result.Value.JobId);
    }

    // The worker's run of the queued job (its type and payload, as the lease hands them over).
    private async Task RunJobAsync(Guid tenantId, Guid connectionId, Guid jobId, IOrderPort port)
    {
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == jobId);
        Assert.Contains("externalOrderId", job.PayloadJson, StringComparison.Ordinal);
        await Processor(db, port).ProcessAsync(tenantId, connectionId, job.JobType, job.PayloadJson, $"quarantine-job-{jobId:N}", CancellationToken.None);
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
    }

    private async Task RunSingleReadAsync(Guid tenantId, Guid connectionId, string number, IOrderPort port, string correlationId)
    {
        await using var db = fixture.CreateContext();
        await Processor(db, port).ProcessAsync(tenantId, connectionId, MarketplaceJobTypes.PttAvmOrderSync,
            JsonSerializer.Serialize(new { connectionId, externalOrderId = number }), correlationId, CancellationToken.None);
    }

    private async Task RunWindowReadAsync(Guid tenantId, Guid connectionId, IOrderPort port, string correlationId)
    {
        await using var db = fixture.CreateContext();
        var result = await Processor(db, port).ProcessAsync(tenantId, connectionId, MarketplaceJobTypes.PttAvmOrderSync,
            JsonSerializer.Serialize(new { connectionId }), correlationId, CancellationToken.None);
        Assert.True(result.Succeeded, result.ErrorSummary);
    }

    private static string Customer => JsonSerializer.Serialize(new { name = CustomerName, phone = CustomerPhone, address = CustomerStreet });

    // Neither lines nor packages: refused by every marketplace's intake (ORDER_CONTRACT_INVALID).
    private RemoteOrder Broken(string number) =>
        new(number, number, fixture.Now.AddHours(-2), fixture.Now.AddHours(-1), "TRY", 100, 0, 100, Customer, Customer, Customer, [], [], "{}");

    private RemoteOrder Complete(string number) =>
        new(number, number, fixture.Now.AddHours(-2), fixture.Now.AddMinutes(-5), "TRY", 100, 0, 100, Customer, Customer, Customer,
            [new RemoteOrderLine($"{number}-L1", "QRN-SKU", "8690000000001", "Ürün", 1, 100, 20, "Created")],
            [new RemotePackage($"{number}-P1", null, "Created", fixture.Now.AddMinutes(-5), null, null, [new RemotePackageAllocation($"{number}-L1", 1, 0, 0, 0, 0)], 100, 0, 100)],
            "{}");

    private Order StoredOrder(Guid tenantId, Guid connectionId, string number) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = number,
        OrderNumber = number,
        Currency = "TRY",
        OrderedAt = fixture.Now,
        LastRemoteModifiedAt = fixture.Now,
        CustomerSnapshotJson = "{}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "NEW",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    }.Derived();

    private MarketplaceJobProcessor Processor(AppDbContext db, IOrderPort orders) =>
        new(db, null!, null!, null!, null!, orders, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);

    private MarketplaceSalesService Sales(AppDbContext db) =>
        new(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedAsync(string platformCode)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"quarantine-{Guid.NewGuid():N}", DisplayName = "quarantine", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = $"{platformCode} Mağaza", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenant, connection);
    }

    // Answers an order read by number with the order the test gives (and records it); a window read with the page given.
    private sealed class AnswerPort(Func<string, RemoteOrder> answer, Func<AdapterPageResult<RemoteOrder>>? windowPage = null) : IOrderPort
    {
        public Func<string, RemoteOrder> Answer { get; set; } = answer;
        public List<string> Read { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Success(windowPage?.Invoke() ?? new AdapterPageResult<RemoteOrder>([], null, false), null));
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken)
        {
            Read.Add(externalOrderId);
            return Task.FromResult(AdapterResult<RemoteOrder>.Success(Answer(externalOrderId), null));
        }
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
