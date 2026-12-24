using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L10-04: a copy whose worker died in the middle recorded no end.
public sealed class OffsiteBackupDeadRunTests
{
    [Fact]
    public void ARunThatNeverEnded_IsDueAgainTheSameNight_ButNeverWhileItMayStillRun()
    {
        var slot = new DateTimeOffset(2026, 12, 24, 21, 0, 0, TimeSpan.Zero);
        var dead = new OffsiteBackupScheduleState(true, true, false, slot, 0, null, RunningSince: slot);
        Assert.True(OffsiteBackupRules.DeadRunAfter > OffsiteBackupCopier.RunTimeout);
        var stillRunning = slot + OffsiteBackupCopier.RunTimeout;
        Assert.Equal(slot.AddDays(1), OffsiteBackupRules.NextRunAt(dead, stillRunning));
        var over = slot + OffsiteBackupRules.DeadRunAfter;
        Assert.Equal(over, OffsiteBackupRules.NextRunAt(dead, over));
        // One that ended waits for the next night, as before.
        Assert.Equal(slot.AddDays(1), OffsiteBackupRules.NextRunAt(dead with { RunningSince = null }, over));
        Assert.Null(OffsiteBackupRules.NextRunAt(dead with { AuthorizationInvalid = true }, over));
    }
}

[Collection("postgres-integration")]
public sealed class OffsiteBackupRepairPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string ClientId = "123456789-abcdefghijklmnop.apps.googleusercontent.com";
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();

    // L10-01: the folder whose id the panel kept was deleted (or lies in Drive's trash).
    [PostgreSqlFact]
    public async Task ADeletedDriveFolder_IsReplacedByANewOne_AndTheCopyGoesThere()
    {
        await using var db = fixture.CreateContext();
        var google = new FakeGoogleDrive();
        var clock = new OffsiteClock(new DateTimeOffset(2026, 11, 13, 22, 30, 0, TimeSpan.Zero));
        var (service, copier, tenantId, root, _) = await ConnectedAsync(db, google, clock);
        using var disposed = root;
        root.WriteSet("20261113T085900Z");
        await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None);
        var first = (await service.GetAsync(tenantId, CancellationToken.None)).FolderId;

        // The next folder made gets another id, as Drive's would.
        clock.Now = clock.Now.AddMinutes(5);
        google.Folder = null;
        google.Files.Clear();
        await service.SaveAsync(tenantId, Guid.CreateVersion7(), "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, null), null, CancellationToken.None);
        Assert.Equal(first, (await service.GetAsync(tenantId, CancellationToken.None)).FolderId);
        Assert.Null((await service.TestAsync(tenantId, Guid.CreateVersion7(), "t", CancellationToken.None)).Error);
        Assert.NotNull(google.Folder);
        Assert.True(await db.AuditLogs.AnyAsync(x => x.TenantId == tenantId && x.Action == "OFFSITE_BACKUP_FOLDER_GONE"));
        // Not at midnight: the full copy is due at once, and once only.
        Assert.Equal(clock.Now, (await service.GetAsync(tenantId, CancellationToken.None)).NextRunAt);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Contains("20261113T085900Z.tar.age", google.Files.Keys);
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.TenantId == tenantId && x.Action == "OFFSITE_BACKUP_FOLDER_GONE"));
        Assert.True((await service.GetAsync(tenantId, CancellationToken.None)).NextRunAt > clock.Now.AddHours(1));

        // The full copy that finds the folder gone itself fills the new one; it does not ask for another copy.
        google.Folder = null;
        google.Files.Clear();
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True((await service.GetAsync(tenantId, CancellationToken.None)).NextRunAt > clock.Now.AddHours(1));
    }

    // A folder chosen by its ID is the owner's choice: no new one is made. Said on the settings page, recorded once per loss.
    [PostgreSqlFact]
    public async Task ADeletedFolderChosenByItsId_IsRecordedOnce_AndSaidOnTheSettingsPage()
    {
        await using var db = fixture.CreateContext();
        var google = new FakeGoogleDrive { Folder = "folder-by-id-1" };
        var clock = new OffsiteClock(new DateTimeOffset(2026, 11, 13, 22, 30, 0, TimeSpan.Zero));
        var (service, copier, tenantId, root, _) = await ConnectedAsync(db, google, clock);
        using var disposed = root;
        root.WriteSet("20261113T085900Z");
        await service.SaveAsync(tenantId, Guid.CreateVersion7(), "t", new(true, OffsiteBackupRulesTests.Recipient, "ID", "folder-by-id-1", 14, 12, ClientId, null), null, CancellationToken.None);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Task<int> GoneAsync() => db.AuditLogs.CountAsync(x => x.TenantId == tenantId && x.Action == "OFFSITE_BACKUP_FOLDER_GONE");
        // What a 15-minute WAL delta turn does first.
        async Task TurnAsync()
        {
            clock.Now = clock.Now.AddMinutes(15);
            var context = await ContextAsync(service, tenantId);
            Assert.Equal("DRIVE_FOLDER_UNREACHABLE", (await Assert.ThrowsAsync<GoogleDriveException>(() => service.ResolveFolderAsync(context, "access", CancellationToken.None))).Code);
        }

        google.Folder = null;
        await TurnAsync();
        Assert.Equal(clock.Now, (await service.GetAsync(tenantId, CancellationToken.None)).NextRunAt);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal(OffsiteBackupRunResult.Failed, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        var view = await service.GetAsync(tenantId, CancellationToken.None);
        Assert.Contains("yedek klasörü bulunamadı", view.LastError, StringComparison.Ordinal);
        Assert.Contains("yeniden seçin", view.LastError, StringComparison.Ordinal);
        Assert.Equal((1, "ID", "folder-by-id-1"), (view.ConsecutiveFailures, view.FolderMode, view.FolderValue));
        await TurnAsync();
        await TurnAsync();
        // The turns do not bring the failed copy forward: its own retry times hold.
        Assert.Null((await service.LoadAsync(tenantId, CancellationToken.None)).State.RequestedAt is { } asked && asked > view.LastAttemptAt ? "asked again" : null);
        Assert.Equal(1, await GoneAsync());

        // Back from the trash: it works again, and another loss is another record.
        google.Folder = "folder-by-id-1";
        Assert.Equal("folder-by-id-1", await service.ResolveFolderAsync(await ContextAsync(service, tenantId), "access", CancellationToken.None));
        google.Folder = null;
        await TurnAsync();
        Assert.Equal(2, await GoneAsync());
    }

    // L10-02: under another age key the set is sent again; the copy only the old key opens is kept, also by a later send.
    [PostgreSqlFact]
    public async Task AnotherAgeKey_SendsTheSameSetAgain_AndKeepsTheCopyTheOldKeyOpens()
    {
        await using var db = fixture.CreateContext();
        var google = new FakeGoogleDrive();
        var (service, copier, tenantId, root, encryptor) = await ConnectedAsync(db, google);
        using var disposed = root;
        root.WriteSet("20261113T085900Z");
        var context = await ContextAsync(service, tenantId);
        await copier.RunAsync(context, CancellationToken.None);
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunAsync(context, CancellationToken.None));

        const string NewKey = "age1-the-owners-new-key";
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(context with { AgeRecipient = NewKey }, CancellationToken.None));
        Assert.Equal([OffsiteBackupRulesTests.Recipient, NewKey], encryptor.Recipients);
        Assert.Empty(google.Deleted);
        // Present again under the new key. The extras changed since: sent once more, and the old key's copy still stays.
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunAsync(context with { AgeRecipient = NewKey }, CancellationToken.None));
        var newCopy = google.Files["20261113T085900Z.tar.age"].Id;
        var (_, before) = await service.LoadAsync(tenantId, CancellationToken.None);
        Assert.Equal((NewKey, "id-20261113T085900Z.tar.age-1"), (before.LastRecipient, before.OtherKeyCopyId));
        await service.MutateStateAsync(tenantId, state => { state.LastExtras = "other extras"; return true; }, CancellationToken.None);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(context with { AgeRecipient = NewKey }, CancellationToken.None));
        Assert.Equal([newCopy], google.Deleted);
        Assert.Equal("id-20261113T085900Z.tar.age-1", (await service.LoadAsync(tenantId, CancellationToken.None)).State.OtherKeyCopyId);
    }

    // L10-13: a request kept while the backup is off would start a copy the day it is switched on.
    [PostgreSqlFact]
    public async Task ASwitchedOffBackup_RefusesARunRequest()
    {
        await using var db = fixture.CreateContext();
        var (service, _, tenantId, root, _) = await ConnectedAsync(db, new FakeGoogleDrive());
        using var disposed = root;
        await service.SaveAsync(tenantId, Guid.CreateVersion7(), "t", new(false, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, null), null, CancellationToken.None);
        Assert.Equal("OFFSITE_BACKUP_OFF", (await service.RequestRunAsync(tenantId, Guid.CreateVersion7(), "t", CancellationToken.None))?.Code);
        Assert.Null((await service.LoadAsync(tenantId, CancellationToken.None)).State.RequestedAt);
    }

    // L10-05: the settings page reads why the pictures did not go, in words, until a run without that failure.
    [PostgreSqlFact]
    public async Task PicturesThatDoNotReachDrive_AreNamedInTheView_UntilTheyDo()
    {
        await using var db = fixture.CreateContext();
        var google = new FakeGoogleDrive();
        var (service, copier, tenantId, root, _) = await ConnectedAsync(db, google);
        using var disposed = root;
        root.WriteSetWithPictures("20261113T085900Z", [root.StorePicture(Guid.NewGuid().ToString("N"), "picture"u8.ToArray())]);
        google.MediaListFails = new HttpRequestException("No such host is known.");
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal("Google'a ulaşılamadı.", (await service.GetAsync(tenantId, CancellationToken.None)).MediaLastError);

        // The archive switched off: nothing is left to send, and the old failure is not left on the page.
        root.WriteSetWithPictures("20261113T205900Z", []);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Null((await service.GetAsync(tenantId, CancellationToken.None)).MediaLastError);
    }

    private async Task<(OffsiteBackupSettingsService Service, OffsiteBackupCopier Copier, Guid TenantId, TempBackupRoot Root, MarkingEncryptor Encryptor)> ConnectedAsync(AppDbContext db, FakeGoogleDrive google, OffsiteClock? clock = null)
    {
        var tenantId = Guid.CreateVersion7();
        clock ??= new OffsiteClock(new DateTimeOffset(2026, 11, 13, 22, 30, 0, TimeSpan.Zero));
        db.Tenants.Add(new Tenant { Id = tenantId, Code = $"offsite-{tenantId:N}"[..30], DisplayName = "Offsite", CreatedAt = clock.Now, UpdatedAt = clock.Now });
        await db.SaveChangesAsync();
        var service = new OffsiteBackupSettingsService(db, protection, google, clock);
        var owner = Guid.CreateVersion7();
        await service.SaveAsync(tenantId, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, "GOCSPX-test-secret-0001"), null, CancellationToken.None);
        var (url, _) = await service.BeginAuthorizationAsync(tenantId, owner, "https://panel.example.invalid/settings/google-drive-callback", "t", CancellationToken.None);
        var state = System.Web.HttpUtility.ParseQueryString(new Uri(url!).Query)["state"];
        Assert.Null((await service.CompleteAuthorizationAsync(tenantId, owner, "code", state, null, "t", CancellationToken.None)).Error);
        var root = new TempBackupRoot();
        var encryptor = new MarkingEncryptor();
        var copier = new OffsiteBackupCopier(service, google, encryptor, new BackupSetDirectory(root.Path), new PanelNotificationService(db, clock),
            new AlertEmailSettingsService(db, protection, clock), new RecordingAlertSender(), clock, NullLogger<OffsiteBackupCopier>.Instance);
        return (service, copier, tenantId, root, encryptor);
    }

    private static async Task<OffsiteBackupRunContext> ContextAsync(OffsiteBackupSettingsService service, Guid tenantId)
    {
        var (settings, state) = await service.LoadAsync(tenantId, CancellationToken.None);
        return service.RunContext(tenantId, settings, state).Context!;
    }
}
