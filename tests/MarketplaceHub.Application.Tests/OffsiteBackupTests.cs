using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class OffsiteBackupRulesTests
{
    // The example recipient of the age documentation.
    internal const string Recipient = "age1ql3z7hjy54pw3hyww5ayyfg7zqgvc7w3j2elw8zmrj2kg5sfn9aqmcac8p";

    [Fact]
    public void AgeRecipient_OnlyAValidPublicKeyIsKept_APrivateKeyIsRefusedAndForgotten()
    {
        Assert.Null(OffsiteBackupRules.AgeRecipientError(Recipient, out var normalized));
        Assert.Equal(Recipient, normalized);
        Assert.Null(OffsiteBackupRules.AgeRecipientError("  " + Recipient.ToUpperInvariant() + " ", out normalized));
        Assert.Equal(Recipient, normalized);
        // One character changed breaks the checksum.
        Assert.NotNull(OffsiteBackupRules.AgeRecipientError(Recipient[..^1] + (Recipient[^1] == 'p' ? 'q' : 'p'), out _));
        Assert.NotNull(OffsiteBackupRules.AgeRecipientError("age1abc", out _));
        Assert.NotNull(OffsiteBackupRules.AgeRecipientError("", out _));
        var secret = OffsiteBackupRules.AgeRecipientError("AGE-SECRET-KEY-1GFPYYSJZGFPYYSJZGFPYYSJZGFPYYSJZGFPYYSJZGFPYYSJZGFPQ4EGAEX", out normalized);
        Assert.Contains("ÖZEL", secret, StringComparison.Ordinal);
        Assert.Equal(string.Empty, normalized);
    }

    [Fact]
    public void Folder_NameDefaultsToTheAppFolder_IdIsTakenFromADriveLink()
    {
        Assert.Null(OffsiteBackupRules.FolderError(null, "", out var mode, out var value));
        Assert.Equal((OffsiteBackupRules.FolderModeName, OffsiteBackupRules.DefaultFolderName), (mode, value));
        Assert.Null(OffsiteBackupRules.FolderError("id", "https://drive.google.com/drive/folders/1AbCdEfGhIjKlMnOp?usp=sharing", out mode, out value));
        Assert.Equal((OffsiteBackupRules.FolderModeId, "1AbCdEfGhIjKlMnOp"), (mode, value));
        Assert.NotNull(OffsiteBackupRules.FolderError("NAME", "a/b", out _, out _));
        Assert.NotNull(OffsiteBackupRules.FolderError("ID", "x y", out _, out _));
    }

    [Fact]
    public void Retention_KeepsTheLastDaysTheFirstCopyOfEachMonthAndTheNewest_AndNeverForeignFiles()
    {
        var now = new DateTimeOffset(2026, 11, 13, 9, 30, 0, TimeSpan.Zero);
        string[] names =
        [
            "20250801T085900Z.tar.age", // first of a month 15 months ago: outside the 12 months
            "20260901T085900Z.tar.age", // first of September: kept
            "20260915T085900Z.tar.age", // later in September: removed
            "20261001T205900Z.tar.age", // first of October: kept
            "20261002T085900Z.tar.age", // removed
            "20261031T085900Z.tar.age", // within 14 days: kept
            "20261113T085900Z.tar.age", // newest
            "notes.txt", "20261002T085900Z.tar", "ravencia.tar.age"
        ];
        var deleted = OffsiteBackupRules.SelectForDeletion(names, now, keepDays: 14, keepMonths: 12);
        Assert.Equal(["20250801T085900Z.tar.age", "20260915T085900Z.tar.age", "20261002T085900Z.tar.age"], deleted.Order(StringComparer.Ordinal));
        // Months 0: only the days and the newest stay; the newest stays even when older than the window.
        Assert.Equal(["20250801T085900Z.tar.age"], OffsiteBackupRules.SelectForDeletion(["20250801T085900Z.tar.age", "20250901T085900Z.tar.age"], now, 14, 0));
    }

    // Owner, 21 Dec 2026: seven days on Drive (the default), the monthly first copies as before; the newest and a monthly copy
    // are never deleted, only what lies beyond both rules.
    [Fact]
    public void Retention_SevenDays_DeletesOnlyBeyondTheRule_NeverTheNewestOrAMonthlyCopy()
    {
        Assert.Equal(7, OffsiteBackupRules.DefaultKeepDays);
        Assert.Equal(7, OffsiteBackupRules.ClampKeepDays(null));
        var now = new DateTimeOffset(2026, 12, 21, 21, 31, 0, TimeSpan.Zero);
        string[] names =
        [
            "20261101T205900Z.tar.age", // first of November: monthly, kept
            "20261120T205900Z.tar.age", // removed
            "20261201T205900Z.tar.age", // first of December: monthly, kept
            "20261210T205900Z.tar.age", // 11 days: removed
            "20261214T205900Z.tar.age", // 7 days and 1 hour: removed
            "20261215T205900Z.tar.age", // inside 7 days: kept
            "20261220T203006Z.tar.age", // kept
            "20261221T203006Z.tar.age", // newest: kept
        ];
        Assert.Equal(["20261120T205900Z.tar.age", "20261210T205900Z.tar.age", "20261214T205900Z.tar.age"],
            OffsiteBackupRules.SelectForDeletion(names, now, keepDays: 7, keepMonths: 12).Order(StringComparer.Ordinal));
        // Whatever the rule, the newest copy stays.
        Assert.DoesNotContain("20261221T203006Z.tar.age", OffsiteBackupRules.SelectForDeletion(names, now.AddDays(60), 3, 0));
    }

    [Fact]
    public void Schedule_RunsOnceANightAfterTheEveningBackup_RetriesWithGrowingWaits_AndStopsWhenGoogleRefuses()
    {
        // One slot a day (owner, 18 Dec 2026): 21:00 UTC = exactly 00:00 Istanbul, after the 20:30 UTC set. No morning copy.
        Assert.Equal([new TimeSpan(21, 0, 0)], OffsiteBackupRules.DailySlots);
        var now = new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero);
        var slot = new DateTimeOffset(2026, 11, 13, 21, 0, 0, TimeSpan.Zero);
        var done = new OffsiteBackupScheduleState(true, true, false, new DateTimeOffset(2026, 11, 12, 21, 31, 0, TimeSpan.Zero), 0, null);
        Assert.Equal(slot, OffsiteBackupRules.NextRunAt(done, now));
        // A copy made in the morning (Şimdi Gönder) waits for the same night's slot, not for 09:30.
        Assert.Equal(slot, OffsiteBackupRules.NextRunAt(done with { LastAttemptAt = new DateTimeOffset(2026, 11, 13, 9, 31, 0, TimeSpan.Zero) }, now));
        Assert.Equal(now, OffsiteBackupRules.NextRunAt(done with { LastAttemptAt = null }, now));
        Assert.Equal(now, OffsiteBackupRules.NextRunAt(done with { RequestedAt = now.AddMinutes(-1) }, now));
        // The day boundary: a copy at the slot or just before midnight UTC runs again the next night.
        Assert.Equal(slot.AddDays(1), OffsiteBackupRules.NextSlotAfter(slot));
        Assert.Equal(slot.AddDays(1), OffsiteBackupRules.NextRunAt(done with { LastAttemptAt = slot.AddMinutes(3) }, slot.AddHours(3)));
        Assert.Equal(slot.AddDays(1), OffsiteBackupRules.NextSlotAfter(new DateTimeOffset(2026, 11, 13, 23, 59, 0, TimeSpan.Zero)));
        Assert.Equal(slot, OffsiteBackupRules.NextSlotAfter(new DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero)));
        // A failed nightly run is retried after 15 min, 30 min, ..., also past midnight, never later than the next slot.
        Assert.Equal(slot.AddMinutes(15), OffsiteBackupRules.NextRunAt(done with { LastAttemptAt = slot, ConsecutiveFailures = 1 }, slot.AddMinutes(1)));
        Assert.Equal(slot.AddMinutes(30), OffsiteBackupRules.NextRunAt(done with { LastAttemptAt = slot, ConsecutiveFailures = 2 }, slot.AddMinutes(1)));
        Assert.Equal(slot.AddHours(4), OffsiteBackupRules.NextRunAt(done with { LastAttemptAt = slot, ConsecutiveFailures = 5 }, slot.AddMinutes(1)));
        // A long wait never skips the next slot.
        Assert.Equal(slot, OffsiteBackupRules.NextRunAt(done with { LastAttemptAt = new DateTimeOffset(2026, 11, 13, 19, 0, 0, TimeSpan.Zero), ConsecutiveFailures = 6 }, now));
        Assert.Null(OffsiteBackupRules.NextRunAt(done with { AuthorizationInvalid = true, RequestedAt = now }, now));
        Assert.Null(OffsiteBackupRules.NextRunAt(done with { Enabled = false }, now));
        Assert.Equal(slot.AddDays(-1), OffsiteBackupRules.LastSlotAtOrBefore(now));
        Assert.Equal(slot, OffsiteBackupRules.LastSlotAtOrBefore(slot));
        Assert.Equal(slot.AddDays(-1), OffsiteBackupRules.LastSlotAtOrBefore(slot.AddSeconds(-1)));
    }

    [Fact]
    public void Schedule_TheMidnightCopyWaitsAtMostAnHourForTonightsEveningSet()
    {
        var slot = new DateTimeOffset(2026, 11, 13, 21, 0, 0, TimeSpan.Zero);
        var morning = new DateTimeOffset(2026, 11, 13, 8, 59, 0, TimeSpan.Zero);
        var evening = new DateTimeOffset(2026, 11, 13, 20, 30, 2, TimeSpan.Zero);
        Assert.Equal(new TimeSpan(20, 30, 0), OffsiteBackupRules.EveningBackupTime);
        // At the slot only the morning set is there (the evening backup still runs): the copy waits.
        Assert.True(OffsiteBackupRules.AwaitsTonightsSet(slot, morning));
        Assert.True(OffsiteBackupRules.AwaitsTonightsSet(slot.AddMinutes(59), morning));
        Assert.True(OffsiteBackupRules.AwaitsTonightsSet(slot, DateTimeOffset.MinValue));
        // A deploy set made just before 20:30 is not tonight's evening set.
        Assert.True(OffsiteBackupRules.AwaitsTonightsSet(slot, new DateTimeOffset(2026, 11, 13, 20, 29, 59, TimeSpan.Zero)));
        // Tonight's set (or any later one) is there: it goes at once.
        Assert.False(OffsiteBackupRules.AwaitsTonightsSet(slot, evening));
        Assert.False(OffsiteBackupRules.AwaitsTonightsSet(slot.AddMinutes(5), new DateTimeOffset(2026, 11, 13, 21, 2, 0, TimeSpan.Zero)));
        // After an hour the copy takes the newest set there is; unknown never holds it; outside the slot's hour nothing waits.
        Assert.False(OffsiteBackupRules.AwaitsTonightsSet(slot.AddHours(1), morning));
        Assert.False(OffsiteBackupRules.AwaitsTonightsSet(slot, null));
        Assert.False(OffsiteBackupRules.AwaitsTonightsSet(new DateTimeOffset(2026, 11, 14, 10, 0, 0, TimeSpan.Zero), morning));
        // Past midnight UTC the slot is still the previous evening's.
        Assert.False(OffsiteBackupRules.AwaitsTonightsSet(new DateTimeOffset(2026, 11, 14, 0, 30, 0, TimeSpan.Zero), morning));
    }

    [Fact]
    public void BackupSets_NewestVerifiedSetTime_IsTheNewestMarkedSet_WithoutReadingIt()
    {
        using var root = new TempBackupRoot();
        Assert.Equal(DateTimeOffset.MinValue, new BackupSetDirectory(root.Path).NewestVerifiedSetTime());
        root.WriteSet("20261113T085900Z");
        root.WriteSet("20261113T203000Z", verified: false);
        Directory.CreateDirectory(Path.Combine(root.Path, ".incomplete-20261113T210000Z"));
        Assert.Equal(new DateTimeOffset(2026, 11, 13, 8, 59, 0, TimeSpan.Zero), new BackupSetDirectory(root.Path).NewestVerifiedSetTime());
        Assert.Null(new BackupSetDirectory(Path.Combine(root.Path, "missing")).NewestVerifiedSetTime());
    }

    [Fact]
    public async Task BackupSets_TheNewestVerifiedSetIsStreamedAsTar_AMismatchedOrIncompleteSetIsSkipped()
    {
        using var root = new TempBackupRoot();
        root.WriteSet("20261112T085900Z");
        root.WriteSet("20261113T085900Z");
        root.WriteSet("20261113T205900Z", corrupt: true);
        root.WriteSet("20261113T235900Z", verified: false); // checksums match, but backup.sh's own check did not pass
        Directory.CreateDirectory(Path.Combine(root.Path, "20261114T085900Z")); // being written: no SHA256SUMS yet
        var (set, notes) = await new BackupSetDirectory(root.Path).OpenNewestVerifiedAsync(CancellationToken.None);
        Assert.NotNull(set);
        await using (set)
        {
            Assert.Equal("20261113T085900Z", set.Name);
            Assert.Equal(3, notes.Count);
            Assert.Contains(notes, note => note.StartsWith("20261113T235900Z", StringComparison.Ordinal) && note.Contains(BackupSetDirectory.VerifiedMarker, StringComparison.Ordinal));
            Assert.Contains(notes, note => note.StartsWith("20261113T205900Z", StringComparison.Ordinal) && note.Contains("sağlama", StringComparison.Ordinal));
            using var tar = new MemoryStream();
            await set.WriteTarAsync(tar, CancellationToken.None);
            tar.Position = 0;
            var entries = new List<(string Name, string Content)>();
            await using var reader = new TarReader(tar);
            while (await reader.GetNextEntryAsync() is { } entry)
                entries.Add((entry.Name, entry.DataStream is null ? string.Empty : await new StreamReader(entry.DataStream).ReadToEndAsync()));
            Assert.Equal(["20261113T085900Z/", "20261113T085900Z/manifest.json", "20261113T085900Z/database.dump", "20261113T085900Z/private-volumes.tar.gz", "20261113T085900Z/SHA256SUMS"], entries.Select(x => x.Name));
            Assert.Equal("dump 20261113T085900Z", entries[2].Content);
        }
    }

    [Fact]
    public async Task ResumableUpload_SendsChunksInOrder_AndClosesAnExactChunkWithAnEmptyFinalRequest()
    {
        foreach (var size in new[] { GoogleDriveApi.ChunkSize + 10, GoogleDriveApi.ChunkSize })
        {
            var handler = new RecordingDriveHandler();
            var api = new GoogleDriveApi(new SingleClientFactory(new HttpClient(handler)));
            var payload = RandomNumberGenerator.GetBytes(size);
            var file = await api.UploadAsync("access", "folder-1", "20261113T085900Z.tar.age", (stream, token) => stream.WriteAsync(payload, token).AsTask(), CancellationToken.None);
            Assert.Equal(size, file.Size);
            Assert.Equal(payload, handler.Received.ToArray());
            var expected = size > GoogleDriveApi.ChunkSize
                ? new[] { $"bytes 0-{GoogleDriveApi.ChunkSize - 1}/*", $"bytes {GoogleDriveApi.ChunkSize}-{size - 1}/{size}" }
                : [$"bytes 0-{size - 1}/*", $"bytes */{size}"];
            Assert.Equal(expected, handler.Ranges);
            Assert.All(handler.Authorizations, value => Assert.Equal("Bearer access", value));
            Assert.Equal(Convert.ToHexStringLower(MD5.HashData(payload)), file.Md5);
        }
    }

    [Fact]
    public void PresentCopy_OnlyTheCopyRecordedAsSentLast_SameSizeAndMd5_CountsAsPresent()
    {
        const string name = "20261113T085900Z.tar.age";
        var state = new OffsiteBackupSettingsService.State { LastSet = "20261113T085900Z", LastSize = 10, LastMd5 = "abc" };
        Assert.Equal("ok", OffsiteBackupCopier.PresentCopy([new("bad", name, 10, "zzz"), new("ok", name, 10, "ABC")], name, state)?.Id);
        Assert.Null(OffsiteBackupCopier.PresentCopy([new("short", name, 9, "abc")], name, state));
        Assert.Null(OffsiteBackupCopier.PresentCopy([new("other", name, 10, "abc")], "20261113T205900Z.tar.age", state));
        // A state written before the MD5 was kept: the copy is sent again rather than trusted.
        Assert.Null(OffsiteBackupCopier.PresentCopy([new("old", name, 10, "abc")], name, new OffsiteBackupSettingsService.State { LastSet = "20261113T085900Z", LastSize = 10 }));
    }

    // Scan 25 Nov 2026 (E-5): a new escrow or WAL part on the host sends the newest set again instead of waiting for the
    // next set; unchanged extras, or a state from before they were recorded, keep the copy on Drive.
    [Fact]
    public void PresentCopy_IsSentAgain_WhenTheHostsExtrasChanged()
    {
        const string name = "20261113T085900Z.tar.age";
        var state = new OffsiteBackupSettingsService.State { LastSet = "20261113T085900Z", LastSize = 10, LastMd5 = "abc", LastExtras = "e1" };
        DriveObject[] remote = [new("ok", name, 10, "abc")];
        Assert.Equal("ok", OffsiteBackupCopier.PresentCopy(remote, name, state, "e1")?.Id);
        Assert.Null(OffsiteBackupCopier.PresentCopy(remote, name, state, "e2"));
        Assert.Equal("ok", OffsiteBackupCopier.PresentCopy(remote, name, new OffsiteBackupSettingsService.State { LastSet = "20261113T085900Z", LastSize = 10, LastMd5 = "abc" }, "e2")?.Id);
    }

    [Fact]
    public async Task ResumableUpload_ACopyWhoseMd5DiffersFromTheSentStreamIsDeletedAndFails()
    {
        var handler = new RecordingDriveHandler { Corrupt = true };
        var api = new GoogleDriveApi(new SingleClientFactory(new HttpClient(handler)));
        var payload = RandomNumberGenerator.GetBytes(1024);
        var failure = await Assert.ThrowsAsync<GoogleDriveException>(() => api.UploadAsync("access", "folder-1", "20261113T085900Z.tar.age", (stream, token) => stream.WriteAsync(payload, token).AsTask(), CancellationToken.None));
        Assert.Equal("DRIVE_UPLOAD_CHECKSUM_MISMATCH", failure.Code);
        Assert.Equal(["file-1"], handler.DeletedIds);
    }

    [Fact]
    public void IdToken_GivesTheAccountEmail()
    {
        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal("owner@gmail.com", GoogleDriveApi.EmailFromIdToken($"{Part("{\"alg\":\"RS256\"}")}.{Part("{\"email\":\"owner@gmail.com\",\"sub\":\"1\"}")}.sig"));
        Assert.Null(GoogleDriveApi.EmailFromIdToken("not-a-token"));
    }

    // Review B8: a listing longer than the ceiling fails; it is never returned in part.
    [Fact]
    public async Task Listing_FailsLoudly_InsteadOfReturningPartOfALongFolder()
    {
        var pages = 0;
        var handler = new PagingHandler(() =>
        {
            pages++;
            return new { nextPageToken = "next", files = new[] { new { id = $"a{pages}", name = $"x{pages}", size = "1" }, new { id = $"b{pages}", name = $"y{pages}", size = "1" } } };
        });
        var api = new GoogleDriveApi(new SingleClientFactory(new HttpClient(handler))) { MaxListedObjects = 5 };
        var failure = await Assert.ThrowsAsync<GoogleDriveException>(() => api.ListAsync("access", "folder-1", CancellationToken.None));
        Assert.Equal("DRIVE_LIST_TOO_LONG", failure.Code);
        // A listing that ends within the ceiling is whole.
        var short_ = new GoogleDriveApi(new SingleClientFactory(new HttpClient(new PagingHandler(() => new { nextPageToken = (string?)null, files = new[] { new { id = "a", name = "x", size = "1" } } }))));
        Assert.Single(await short_.ListAsync("access", "folder-1", CancellationToken.None));
    }

    // Drive's storage is asked of about.get with fields=storageQuota (the parameter is required) and the bearer token; the
    // int64 strings become numbers, no limit is unlimited storage.
    [Fact]
    public async Task StorageQuota_IsReadFromAboutWithItsFields()
    {
        var requests = new List<HttpRequestMessage>();
        var api = new GoogleDriveApi(new SingleClientFactory(new HttpClient(new PagingHandler(() => new { storageQuota = new { limit = "16106127360", usage = "13400000000", usageInDrive = "13300000000", usageInDriveTrash = "0" } }, requests))));
        var quota = await api.GetStorageQuotaAsync("access", CancellationToken.None);
        Assert.Equal((16_106_127_360L, 13_400_000_000L, 2_706_127_360L), (quota.Limit!.Value, quota.Usage, quota.Free!.Value));
        var request = Assert.Single(requests);
        Assert.Equal("https://www.googleapis.com/drive/v3/about?fields=storageQuota", request.RequestUri!.ToString());
        Assert.Equal("Bearer access", request.Headers.Authorization!.ToString());
        var unlimited = new GoogleDriveApi(new SingleClientFactory(new HttpClient(new PagingHandler(() => new { storageQuota = new { usage = "5" } }))));
        Assert.Null((await unlimited.GetStorageQuotaAsync("access", CancellationToken.None)).Limit);
    }

    private sealed class PagingHandler(Func<object> page, List<HttpRequestMessage>? requests = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests?.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(page()) });
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    // Google's resumable protocol: the start answers with a session Location, each chunk with 308 and the received
    // range, the last one with the file.
    private sealed class RecordingDriveHandler : HttpMessageHandler
    {
        public MemoryStream Received { get; } = new();
        public List<string> Ranges { get; } = [];
        public List<string> Authorizations { get; } = [];
        public List<string> DeletedIds { get; } = [];
        // Drive reports an MD5 of other bytes than were sent.
        public bool Corrupt { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorizations.Add(request.Headers.Authorization?.ToString() ?? string.Empty);
            if (request.Method == HttpMethod.Post)
            {
                var start = new HttpResponseMessage(HttpStatusCode.OK);
                start.Headers.Location = new Uri("https://upload.example.invalid/session/1");
                return start;
            }
            if (request.Method == HttpMethod.Delete)
            {
                DeletedIds.Add(request.RequestUri!.Segments[^1]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            var range = request.Content!.Headers.GetValues("Content-Range").Single();
            Ranges.Add(range);
            await request.Content.CopyToAsync(Received, cancellationToken);
            if (range.EndsWith("/*", StringComparison.Ordinal))
            {
                var partial = new HttpResponseMessage((HttpStatusCode)308);
                partial.Headers.TryAddWithoutValidation("Range", $"bytes=0-{Received.Length - 1}");
                return partial;
            }
            var stored = Corrupt ? [.. Received.ToArray(), (byte)1] : Received.ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "file-1", name = "20261113T085900Z.tar.age", size = Received.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), md5Checksum = Convert.ToHexStringLower(MD5.HashData(stored)) }) };
        }
    }
}

// A backup volume as backup.sh leaves it: sets named by time, SHA256SUMS with the container's absolute paths.
internal sealed class TempBackupRoot : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ravencia-offsite-tests", Guid.NewGuid().ToString("N"));

    public TempBackupRoot() => Directory.CreateDirectory(Path);

    public void WriteSet(string name, bool corrupt = false, bool verified = true)
    {
        var directory = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, "database.dump"), $"dump {name}");
        File.WriteAllText(System.IO.Path.Combine(directory, "private-volumes.tar.gz"), $"files {name}");
        File.WriteAllText(System.IO.Path.Combine(directory, "manifest.json"), $"{{\"createdAt\":\"{name}\"}}");
        string Sum(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(System.IO.Path.Combine(directory, file))));
        File.WriteAllText(System.IO.Path.Combine(directory, "SHA256SUMS"), $"{Sum("database.dump")}  /backup/{name}/database.dump\n{Sum("private-volumes.tar.gz")}  /backup/{name}/private-volumes.tar.gz\n{Sum("manifest.json")}  /backup/{name}/manifest.json\n");
        // backup.sh writes the marker only after its own check passed.
        if (verified) File.WriteAllText(System.IO.Path.Combine(directory, BackupSetDirectory.VerifiedMarker), Sum("SHA256SUMS"));
        if (corrupt) File.AppendAllText(System.IO.Path.Combine(directory, "database.dump"), "changed");
    }

    // A picture as backup.sh stores it: <root>/media-archive/<tenant>/media-archive/<asset>-<sha>.jpg. Returns its manifest line.
    public string StorePicture(string tenant, byte[] bytes)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var relative = $"{tenant}/media-archive/{Guid.NewGuid():N}-{sha}.jpg";
        var file = System.IO.Path.Combine(Path, "media-archive", relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
        return $"{sha}  {bytes.Length}  {relative}";
    }

    // A set as backup.sh writes it since the picture archive: media-archive.manifest listed in SHA256SUMS.
    public void WriteSetWithPictures(string name, IEnumerable<string> manifestLines)
    {
        WriteSet(name, verified: false);
        var directory = System.IO.Path.Combine(Path, name);
        File.WriteAllText(System.IO.Path.Combine(directory, BackupSetDirectory.MediaManifestFile), string.Concat(manifestLines.Select(line => line + "\n")));
        string Sum(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(System.IO.Path.Combine(directory, file))));
        File.AppendAllText(System.IO.Path.Combine(directory, "SHA256SUMS"), $"{Sum(BackupSetDirectory.MediaManifestFile)}  /backup/{name}/{BackupSetDirectory.MediaManifestFile}\n");
        File.WriteAllText(System.IO.Path.Combine(directory, BackupSetDirectory.VerifiedMarker), Sum("SHA256SUMS"));
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}

// Writes what the real age binary writes for one X25519 recipient, in size: a 168-byte header, a 16-byte nonce and the
// plain bytes in 64 KiB chunks with a 16-byte tag each (measured with age 1.2, 6 Dec 2026).
internal sealed class AgeSizedEncryptor : IBackupEncryptor
{
    public async Task EncryptAsync(string recipient, Func<Stream, CancellationToken, Task> writePlain, Stream output, CancellationToken cancellationToken)
    {
        using var plain = new MemoryStream();
        await writePlain(plain, cancellationToken);
        var header = new byte[168 + 16];
        "age-encryption.org/v1\n"u8.CopyTo(header);
        await output.WriteAsync(header, cancellationToken);
        var bytes = plain.ToArray();
        var chunks = Math.Max(1, (bytes.Length + 65535) / 65536);
        for (var chunk = 0; chunk < chunks; chunk++)
        {
            var start = chunk * 65536;
            await output.WriteAsync(bytes.AsMemory(start, Math.Min(65536, bytes.Length - start)), cancellationToken);
            await output.WriteAsync(new byte[16], cancellationToken);
        }
    }
}

internal sealed class OffsiteClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class FakeGoogleDrive : IGoogleDriveApi
{
    public GoogleTokenGrant Grant { get; set; } = new("refresh-token-1", "access-1", $"openid email {OffsiteBackupRules.DriveFileScope}", "owner@gmail.com");
    public List<(string Code, string Verifier, string RedirectUri)> Exchanges { get; } = [];
    public List<string> Revoked { get; } = [];
    public List<string> Deleted { get; } = [];
    public Dictionary<string, DriveObject> Files { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, byte[]> Uploaded { get; } = new(StringComparer.Ordinal);
    public string? Folder { get; set; }
    public bool AuthorizationInvalid { get; set; }
    private int uploads;

    public Task<GoogleTokenGrant> ExchangeCodeAsync(GoogleOAuthClient client, string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken)
    {
        Exchanges.Add((code, codeVerifier, redirectUri));
        return Task.FromResult(Grant);
    }

    public Task<string> RefreshAccessTokenAsync(GoogleOAuthClient client, string refreshToken, CancellationToken cancellationToken) =>
        ++Calls > 0 && AuthorizationInvalid ? throw new GoogleDriveException("GOOGLE_AUTH_INVALID", "Google yetkisi geçersiz.", authorization: true) : Task.FromResult("access-" + refreshToken);

    public Task RevokeAsync(string token, CancellationToken cancellationToken) { Revoked.Add(token); return Task.CompletedTask; }
    public Task<string?> FindFolderAsync(string accessToken, string name, CancellationToken cancellationToken) => Task.FromResult(Folder);
    public Task<bool> FolderExistsAsync(string accessToken, string folderId, CancellationToken cancellationToken) => Task.FromResult(folderId == Folder);
    public Task<string> CreateFolderAsync(string accessToken, string name, CancellationToken cancellationToken) => Task.FromResult(Folder = "folder-" + name.Replace(' ', '-'));
    // The picture archive's subfolder of the backup folder and what it holds.
    public string? MediaFolder { get; set; }
    public Dictionary<string, DriveObject> MediaFiles { get; } = new(StringComparer.Ordinal);
    public Exception? MediaListFails { get; set; }

    // Other subfolders of the backup folder by name (the WAL deltas' "wal-delta") and what they hold.
    public Dictionary<string, string> ChildFolders { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, DriveObject>> ChildFiles { get; } = new(StringComparer.Ordinal);
    public Exception? UploadFails { get; set; }
    public Action? BeforeUpload { get; set; }
    public TimeSpan UploadDelay { get; set; }
    // The backup folder's own listing fails (the set copies cannot be seen).
    public Exception? FolderListFails { get; set; }
    public int Calls { get; private set; }

    public Task<IReadOnlyList<DriveObject>> ListAsync(string accessToken, string folderId, CancellationToken cancellationToken) =>
        ++Calls > 0 && ChildFiles.TryGetValue(folderId, out var child) ? Task.FromResult<IReadOnlyList<DriveObject>>(child.Values.ToList()) :
        folderId == Folder && FolderListFails is { } listFailure ? Task.FromException<IReadOnlyList<DriveObject>>(listFailure) :
        folderId == MediaFolder && MediaFolder is not null
            ? MediaListFails is { } failure ? Task.FromException<IReadOnlyList<DriveObject>>(failure) : Task.FromResult<IReadOnlyList<DriveObject>>(MediaFiles.Values.ToList())
            : Task.FromResult<IReadOnlyList<DriveObject>>(Files.Values.ToList());

    public int ChildFolderCalls { get; private set; }
    public Task<string?> FindChildFolderAsync(string accessToken, string parentId, string name, CancellationToken cancellationToken)
    {
        ChildFolderCalls++;
        Calls++;
        return Task.FromResult(name == OffsiteBackupCopier.MediaFolderName ? MediaFolder : ChildFolders.GetValueOrDefault(name));
    }

    public Task<string> CreateChildFolderAsync(string accessToken, string parentId, string name, CancellationToken cancellationToken)
    {
        Calls++;
        if (name == OffsiteBackupCopier.MediaFolderName) return Task.FromResult(MediaFolder = $"{parentId}/{name}");
        var id = ChildFolders[name] = $"{parentId}/{name}";
        ChildFiles[id] = new(StringComparer.Ordinal);
        return Task.FromResult(id);
    }

    public async Task<DriveObject> UploadAsync(string accessToken, string folderId, string name, Func<Stream, CancellationToken, Task> writeContent, CancellationToken cancellationToken)
    {
        Calls++;
        BeforeUpload?.Invoke();
        if (UploadFails is { } failure) throw failure;
        if (UploadDelay > TimeSpan.Zero) await Task.Delay(UploadDelay, cancellationToken);
        using var buffer = new MemoryStream();
        await writeContent(buffer, cancellationToken);
        var file = new DriveObject("id-" + name + "-" + (++uploads), name, buffer.Length, Convert.ToHexStringLower(MD5.HashData(buffer.ToArray())));
        if (ChildFiles.TryGetValue(folderId, out var child)) child[name] = file;
        else if (folderId == MediaFolder && MediaFolder is not null) MediaFiles[name] = file;
        else Files[name] = file;
        Uploaded[name] = buffer.ToArray();
        return file;
    }

    // Drive's storage (about.storageQuota): unlimited unless a test sets it; QuotaFails makes the read throw. Not in Calls, so
    // the call counts the tests assert stay what they were.
    public DriveStorageQuota Quota { get; set; } = new(null, 0, 0, 0);
    public Exception? QuotaFails { get; set; }
    public int QuotaCalls { get; private set; }

    public Task<DriveStorageQuota> GetStorageQuotaAsync(string accessToken, CancellationToken cancellationToken)
    {
        QuotaCalls++;
        return QuotaFails is { } failure ? Task.FromException<DriveStorageQuota>(failure) : Task.FromResult(Quota);
    }

    public Task DeleteAsync(string accessToken, string fileId, CancellationToken cancellationToken)
    {
        Calls++;
        Deleted.Add(fileId);
        foreach (var child in ChildFiles.Values)
            foreach (var key in child.Where(pair => pair.Value.Id == fileId).Select(pair => pair.Key).ToList()) child.Remove(key);
        foreach (var key in Files.Where(pair => pair.Value.Id == fileId).Select(pair => pair.Key).ToList()) Files.Remove(key);
        foreach (var key in MediaFiles.Where(pair => pair.Value.Id == fileId).Select(pair => pair.Key).ToList()) MediaFiles.Remove(key);
        return Task.CompletedTask;
    }
}

// Stands in for the age binary: marks the stream so the test sees it went through the encryptor.
internal sealed class MarkingEncryptor : IBackupEncryptor
{
    public List<string> Recipients { get; } = [];

    public async Task EncryptAsync(string recipient, Func<Stream, CancellationToken, Task> writePlain, Stream output, CancellationToken cancellationToken)
    {
        Recipients.Add(recipient);
        await output.WriteAsync("age-encryption.org/v1\n"u8.ToArray(), cancellationToken);
        await writePlain(output, cancellationToken);
    }
}

internal sealed class RecordingAlertSender : IAlertEmailSender
{
    public List<string> Messages { get; } = [];
    public Task SendAsync(AlertEmailCredentials credentials, string message, CancellationToken cancellationToken) { Messages.Add(message); return Task.CompletedTask; }
}

// Another session holding the off-site copy's advisory lock (OFFSITE1), the way a running copy does; disposing releases it.
internal sealed class OffsiteLockHolder : IAsyncDisposable
{
    private readonly Npgsql.NpgsqlConnection connection;
    private OffsiteLockHolder(Npgsql.NpgsqlConnection connection) => this.connection = connection;

    public static async Task<OffsiteLockHolder> TakeAsync()
    {
        // Not pooled: disposing ends the session, so the lock goes at once.
        var connection = new Npgsql.NpgsqlConnection(new Npgsql.NpgsqlConnectionStringBuilder(PostgreSqlTenantIsolationFixture.ConnectionString()) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var take = new Npgsql.NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection);
        take.Parameters.AddWithValue("key", OffsiteBackupWorkerService.LockKey);
        await take.ExecuteScalarAsync();
        return new OffsiteLockHolder(connection);
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

[Collection("postgres-integration")]
public sealed class OffsiteBackupPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string ClientId = "123456789-abcdefghijklmnop.apps.googleusercontent.com";
    private const string ClientSecret = "GOCSPX-test-secret-0001";
    private const string RedirectUri = "https://panel.example.invalid/settings/google-drive-callback";
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();

    [PostgreSqlFact]
    public async Task GoogleConnection_StateIsOneTimeShortLivedAndBoundToTheUser_SecretsAreStoredEncryptedAndRevokedOnDisconnect()
    {
        await using var db = fixture.CreateContext();
        var tenantId = await NewTenantAsync(db);
        var owner = Guid.CreateVersion7();
        var clock = new OffsiteClock(new DateTimeOffset(2026, 11, 13, 9, 0, 0, TimeSpan.Zero));
        var google = new FakeGoogleDrive();
        var service = new OffsiteBackupSettingsService(db, protection, google, clock);

        var refused = await service.SaveAsync(tenantId, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, null, null, null, null, null, null), null, CancellationToken.None);
        Assert.Equal("OFFSITE_BACKUP_CLIENT_REQUIRED", refused.Error?.Code);
        var saved = await service.SaveAsync(tenantId, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "", 14, 12, ClientId, ClientSecret), null, CancellationToken.None);
        Assert.True(saved.View!.ClientSecretSaved);
        Assert.False(saved.View.Connected);
        Assert.Equal(OffsiteBackupRules.DefaultFolderName, saved.View.FolderValue);
        Assert.DoesNotContain(ClientSecret, await RowsAsync(db, tenantId), StringComparison.Ordinal);

        // Another user cannot finish what the owner started, and the state is spent by the attempt.
        var (url, _) = await service.BeginAuthorizationAsync(tenantId, owner, RedirectUri, "t", CancellationToken.None);
        var state = QueryValue(url!, "state");
        Assert.Contains("code_challenge_method=S256", url, StringComparison.Ordinal);
        Assert.Contains("access_type=offline", url, StringComparison.Ordinal);
        Assert.Equal("OFFSITE_BACKUP_STATE_INVALID", (await service.CompleteAuthorizationAsync(tenantId, Guid.CreateVersion7(), "code", state, null, "t", CancellationToken.None)).Error?.Code);
        Assert.Equal("OFFSITE_BACKUP_STATE_INVALID", (await service.CompleteAuthorizationAsync(tenantId, owner, "code", state, null, "t", CancellationToken.None)).Error?.Code);

        // An unknown state does not touch the pending one; an old one has expired.
        (url, _) = await service.BeginAuthorizationAsync(tenantId, owner, RedirectUri, "t", CancellationToken.None);
        Assert.Equal("OFFSITE_BACKUP_STATE_INVALID", (await service.CompleteAuthorizationAsync(tenantId, owner, "code", "forged-state", null, "t", CancellationToken.None)).Error?.Code);
        clock.Now = clock.Now.AddMinutes(11);
        Assert.Equal("OFFSITE_BACKUP_STATE_EXPIRED", (await service.CompleteAuthorizationAsync(tenantId, owner, "code", QueryValue(url!, "state"), null, "t", CancellationToken.None)).Error?.Code);
        Assert.Empty(google.Exchanges);

        // Drive left unticked at the consent: refused and the grant revoked.
        google.Grant = google.Grant with { Scope = "openid email", RefreshToken = "refresh-without-drive" };
        (url, _) = await service.BeginAuthorizationAsync(tenantId, owner, RedirectUri, "t", CancellationToken.None);
        Assert.Equal("OFFSITE_BACKUP_SCOPE_MISSING", (await service.CompleteAuthorizationAsync(tenantId, owner, "code-0", QueryValue(url!, "state"), null, "t", CancellationToken.None)).Error?.Code);
        Assert.Contains("refresh-without-drive", google.Revoked);

        google.Grant = new("refresh-token-1", "access-1", $"openid email {OffsiteBackupRules.DriveFileScope}", "owner@gmail.com");
        (url, _) = await service.BeginAuthorizationAsync(tenantId, owner, RedirectUri, "t", CancellationToken.None);
        var connected = await service.CompleteAuthorizationAsync(tenantId, owner, "code-1", QueryValue(url!, "state"), null, "t", CancellationToken.None);
        Assert.Null(connected.Error);
        Assert.True(connected.View!.Connected);
        Assert.Equal("owner@gmail.com", connected.View.Account);
        var exchange = google.Exchanges.Last();
        Assert.Equal(("code-1", RedirectUri), (exchange.Code, exchange.RedirectUri));
        // PKCE: the verifier sent to Google hashes to the challenge in the consent address.
        Assert.Equal(QueryValue(url!, "code_challenge"), Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.Verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        var rows = await RowsAsync(db, tenantId);
        Assert.DoesNotContain("refresh-token-1", rows, StringComparison.Ordinal);
        Assert.DoesNotContain(exchange.Verifier, rows, StringComparison.Ordinal);
        var (settings, stored) = await service.LoadAsync(tenantId, CancellationToken.None);
        var (context, problem) = service.RunContext(tenantId, settings, stored);
        Assert.Null(problem);
        Assert.Equal(("refresh-token-1", ClientSecret), (context!.RefreshToken, context.Client.ClientSecret));
        // A value copied to another tenant does not decrypt there.
        Assert.Null(service.Unprotect(Guid.CreateVersion7(), stored.RefreshTokenProtected!));

        var disconnected = await service.DisconnectAsync(tenantId, owner, "t", CancellationToken.None);
        Assert.False(disconnected.View!.Connected);
        Assert.Contains("refresh-token-1", google.Revoked);
        Assert.Null((await service.LoadAsync(tenantId, CancellationToken.None)).State.RefreshTokenProtected);
        Assert.True(await db.AuditLogs.AnyAsync(x => x.TenantId == tenantId && x.Action == "OFFSITE_BACKUP_GOOGLE_DISCONNECTED"));
    }

    [PostgreSqlFact]
    public async Task Save_WithoutRetentionValues_KeepsTheSavedOnes()
    {
        await using var db = fixture.CreateContext();
        var tenantId = await NewTenantAsync(db);
        var owner = Guid.CreateVersion7();
        var service = new OffsiteBackupSettingsService(db, protection, new FakeGoogleDrive(), new OffsiteClock(new DateTimeOffset(2026, 11, 13, 9, 0, 0, TimeSpan.Zero)));
        await service.SaveAsync(tenantId, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "", 30, 24, ClientId, ClientSecret), null, CancellationToken.None);
        var view = (await service.SaveAsync(tenantId, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "", null, null, ClientId, null), null, CancellationToken.None)).View!;
        Assert.Equal((30, 24), (view.KeepDays, view.KeepMonths));
    }

    [PostgreSqlFact]
    public async Task Copier_UploadsTheNewestVerifiedSetOnce_KeepsRetention_StopsOnAnInvalidAuthorizationWithOneAlertAndReportsTheRecovery()
    {
        await using var db = fixture.CreateContext();
        var tenantId = await NewTenantAsync(db);
        var owner = Guid.CreateVersion7();
        var clock = new OffsiteClock(new DateTimeOffset(2026, 11, 13, 9, 30, 0, TimeSpan.Zero));
        var google = new FakeGoogleDrive();
        var service = new OffsiteBackupSettingsService(db, protection, google, clock);
        await service.SaveAsync(tenantId, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, ClientSecret), null, CancellationToken.None);
        await ConnectAsync(service, tenantId, owner);
        var alerts = new AlertEmailSettingsService(db, protection, clock);
        await alerts.SaveAsync(tenantId, owner, "t", "ornek.alarm@gmail.com", ["owner@example.com"], "abcdefghijklmnop", null, CancellationToken.None);

        using var root = new TempBackupRoot();
        root.WriteSet("20261112T085900Z");
        root.WriteSet("20261113T085900Z");
        root.WriteSet("20261113T205900Z", corrupt: true);
        google.Files["20261001T085900Z.tar.age"] = new("old-1", "20261001T085900Z.tar.age", 10);
        google.Files["20261002T085900Z.tar.age"] = new("old-2", "20261002T085900Z.tar.age", 10);
        google.Files["notes.txt"] = new("note", "notes.txt", 10);
        // A same-named copy nobody recorded (a broken earlier upload): not trusted, sent again, then removed.
        google.Files["20261113T085900Z.tar.age"] = new("broken", "20261113T085900Z.tar.age", 5, "deadbeef");
        var encryptor = new MarkingEncryptor();
        var sender = new RecordingAlertSender();
        var copier = new OffsiteBackupCopier(service, google, encryptor, new BackupSetDirectory(root.Path), new PanelNotificationService(db, clock), alerts, sender, clock, NullLogger<OffsiteBackupCopier>.Instance);

        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal([OffsiteBackupRulesTests.Recipient], encryptor.Recipients);
        Assert.StartsWith("age-encryption.org/v1", Encoding.ASCII.GetString(google.Uploaded["20261113T085900Z.tar.age"]), StringComparison.Ordinal);
        Assert.Equal(["broken", "old-2"], google.Deleted);
        Assert.True(google.Files.ContainsKey("notes.txt"));
        var view = await service.GetAsync(tenantId, CancellationToken.None);
        Assert.Equal(("20261113T085900Z", 2, 0), (view.LastSet, view.RemoteCopies, view.ConsecutiveFailures));
        Assert.Equal("folder-Ravencia-Yedek", view.FolderId);
        Assert.Equal(new DateTimeOffset(2026, 11, 13, 21, 0, 0, TimeSpan.Zero), view.NextRunAt);
        // After the copy Drive's storage is read and kept (the space notice and the health watch judge it); unlimited here.
        var recorded = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal(((DateTimeOffset?)clock.Now, (long?)null, (DateTimeOffset?)null), (recorded.DriveQuotaCheckedAt, recorded.DriveQuotaLimit, recorded.DriveSpaceShortSince));
        Assert.Equal(1, google.QuotaCalls);

        clock.Now = clock.Now.AddHours(12);
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));

        // Google refuses the authorization: the copy stops, the owner gets one e-mail and a notice until reconnecting.
        google.AuthorizationInvalid = true;
        Assert.Equal(OffsiteBackupRunResult.AuthorizationInvalid, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(OffsiteBackupRunResult.AuthorizationInvalid, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Single(sender.Messages);
        view = await service.GetAsync(tenantId, CancellationToken.None);
        Assert.True(view.AuthorizationInvalid);
        Assert.Null(view.NextRunAt);
        var notices = await new AttentionNoticeService(db).ListAsync(tenantId, CancellationToken.None);
        Assert.Contains(notices, notice => notice.Code == AttentionNoticePolicy.OffsiteBackupFailingCode);
        Assert.Equal("GOOGLE_AUTH_INVALID", (await service.RequestRunAsync(tenantId, owner, "t", CancellationToken.None))?.Code);

        // Reconnected: the next copy works and the owner hears that it does.
        google.AuthorizationInvalid = false;
        await ConnectAsync(service, tenantId, owner);
        google.Files.Remove("20261113T085900Z.tar.age");
        // A storage read that fails after the copy never fails the copy.
        google.QuotaFails = new HttpRequestException("Google'a ulaşılamadı.");
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(0, (await service.GetAsync(tenantId, CancellationToken.None)).ConsecutiveFailures);
        Assert.Equal(2, sender.Messages.Count);
        Assert.Contains("yeniden çalışıyor", sender.Messages[1], StringComparison.Ordinal);
        Assert.DoesNotContain(await new AttentionNoticeService(db).ListAsync(tenantId, CancellationToken.None), notice => notice.Code == AttentionNoticePolicy.OffsiteBackupFailingCode);
        Assert.True(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenantId && x.UserId == null && x.ClientKey.StartsWith("offsite-backup:recovered:")));
    }

    // A backup set holds every tenant's data: only the tenant the server was bootstrapped with decides where it goes. Another
    // tenant's saved and connected settings are never used, and without the bootstrap marker nothing is sent.
    [PostgreSqlFact]
    public async Task Copier_SendsOnlyWithTheBootstrapTenantsSettings_NeverAnotherTenants_AndNothingWithoutTheMarker()
    {
        await using var db = fixture.CreateContext();
        // The marker row is one per database: changed only inside this transaction, rolled back at the end.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.BootstrapStates.Where(x => x.Key == OffsiteBackupSettingsService.HostBootstrapKey).ExecuteDeleteAsync();
        // The other tenant is the older one and the only one with settings: the earlier rule made it the destination.
        var other = await NewTenantAsync(db);
        var host = await NewTenantAsync(db);
        var owner = Guid.CreateVersion7();
        var clock = new OffsiteClock(new DateTimeOffset(2026, 11, 13, 9, 30, 0, TimeSpan.Zero));
        var google = new FakeGoogleDrive();
        var service = new OffsiteBackupSettingsService(db, protection, google, clock);
        await service.SaveAsync(other, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, ClientSecret), null, CancellationToken.None);
        await ConnectAsync(service, other, owner);

        using var root = new TempBackupRoot();
        root.WriteSet("20261113T085900Z");
        var copier = new OffsiteBackupCopier(service, google, new MarkingEncryptor(), new BackupSetDirectory(root.Path), new PanelNotificationService(db, clock),
            new AlertEmailSettingsService(db, protection, clock), new RecordingAlertSender(), clock, NullLogger<OffsiteBackupCopier>.Instance);

        // No marker: no host, nothing sent.
        Assert.Null(await service.HostTenantAsync(CancellationToken.None));
        Assert.Equal(OffsiteBackupRunResult.NotConfigured, await copier.RunIfDueAsync(CancellationToken.None));

        // The bootstrap tenant has no settings: still nothing sent, and the other tenant cannot ask for a run.
        // The marker names a real owner account (foreign key).
        var email = $"offsite-owner-{owner:N}@example.invalid";
        db.Users.Add(new ApplicationUser { Id = owner, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), DisplayName = "Offsite owner", SecurityStamp = Guid.NewGuid().ToString("N"), ForcePasswordChange = false, CreatedAt = clock.Now, UpdatedAt = clock.Now });
        db.BootstrapStates.Add(new BootstrapState { Key = OffsiteBackupSettingsService.HostBootstrapKey, CompletedAt = clock.Now, TenantId = host, OwnerUserId = owner, ConfigurationFingerprint = "test" });
        await db.SaveChangesAsync();
        Assert.Equal(host, await service.HostTenantAsync(CancellationToken.None));
        Assert.Equal(OffsiteBackupRunResult.NotConfigured, await copier.RunIfDueAsync(CancellationToken.None));
        Assert.Equal("OFFSITE_BACKUP_NOT_HOST", (await service.RequestRunAsync(other, owner, "t", CancellationToken.None))?.Code);
        Assert.Empty(google.Uploaded);

        // A disabled bootstrap tenant is no host either.
        await db.Tenants.Where(x => x.Id == host).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, RecordStatus.Disabled));
        Assert.Null(await service.HostTenantAsync(CancellationToken.None));

        // The bootstrap tenant's own settings: its copy goes.
        await db.Tenants.Where(x => x.Id == host).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, RecordStatus.Active));
        await service.SaveAsync(host, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, ClientSecret), null, CancellationToken.None);
        await ConnectAsync(service, host, owner);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunIfDueAsync(CancellationToken.None));
        Assert.Single(google.Uploaded);
        Assert.Null((await service.GetAsync(other, CancellationToken.None)).LastSet);
        Assert.Equal("20261113T085900Z", (await service.GetAsync(host, CancellationToken.None)).LastSet);

        // Midnight Istanbul (21:00 UTC): the evening backup (20:30 UTC) is still being written, so the copy waits for it
        // instead of sending the morning set again; once it is verified it goes, the same minute.
        clock.Now = new DateTimeOffset(2026, 11, 13, 21, 0, 0, TimeSpan.Zero);
        Directory.CreateDirectory(Path.Combine(root.Path, ".incomplete-20261113T203000Z"));
        Assert.Equal(OffsiteBackupRunResult.WaitingForSet, await copier.RunIfDueAsync(CancellationToken.None));
        clock.Now = clock.Now.AddMinutes(4);
        Assert.Equal(OffsiteBackupRunResult.WaitingForSet, await copier.RunIfDueAsync(CancellationToken.None));
        Assert.Single(google.Uploaded);
        root.WriteSet("20261113T203000Z");
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunIfDueAsync(CancellationToken.None));
        Assert.Equal("20261113T203000Z", (await service.GetAsync(host, CancellationToken.None)).LastSet);
        // A night whose backup never comes: after an hour the newest set there is goes (the failed backup alerts itself).
        clock.Now = new DateTimeOffset(2026, 11, 14, 21, 0, 0, TimeSpan.Zero);
        Assert.Equal(OffsiteBackupRunResult.WaitingForSet, await copier.RunIfDueAsync(CancellationToken.None));
        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunIfDueAsync(CancellationToken.None));

        await transaction.RollbackAsync();
    }

    // The minute tick decides "due" without the off-site lock (OFFSITE1) and takes it only to copy, asking again under it: a
    // tick with nothing due never touches the lock (so the WAL delta turn is not made to skip by a routine check), a due copy
    // that meets the lock held copies nothing and goes the next minute, and a copy another worker just made is not repeated.
    [PostgreSqlFact]
    public async Task WorkerTick_TakesTheLockOnlyForADueCopy_AndAsksAgainUnderIt()
    {
        await using var db = fixture.CreateContext();
        // The marker row is one per database: changed only inside this transaction, rolled back at the end.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.BootstrapStates.Where(x => x.Key == OffsiteBackupSettingsService.HostBootstrapKey).ExecuteDeleteAsync();
        var host = await NewTenantAsync(db);
        var owner = Guid.CreateVersion7();
        var clock = new OffsiteClock(new DateTimeOffset(2026, 11, 13, 9, 30, 0, TimeSpan.Zero));
        var email = $"offsite-owner-{owner:N}@example.invalid";
        db.Users.Add(new ApplicationUser { Id = owner, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), DisplayName = "Offsite owner", SecurityStamp = Guid.NewGuid().ToString("N"), ForcePasswordChange = false, CreatedAt = clock.Now, UpdatedAt = clock.Now });
        db.BootstrapStates.Add(new BootstrapState { Key = OffsiteBackupSettingsService.HostBootstrapKey, CompletedAt = clock.Now, TenantId = host, OwnerUserId = owner, ConfigurationFingerprint = "test" });
        await db.SaveChangesAsync();
        var google = new FakeGoogleDrive();
        var service = new OffsiteBackupSettingsService(db, protection, google, clock);
        await service.SaveAsync(host, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, ClientSecret), null, CancellationToken.None);
        await ConnectAsync(service, host, owner);
        using var root = new TempBackupRoot();
        root.WriteSet("20261113T085900Z");
        var copier = new OffsiteBackupCopier(service, google, new MarkingEncryptor(), new BackupSetDirectory(root.Path), new PanelNotificationService(db, clock),
            new AlertEmailSettingsService(db, protection, clock), new RecordingAlertSender(), clock, NullLogger<OffsiteBackupCopier>.Instance);
        await using var provider = new ServiceCollection()
            .AddScoped(_ => fixture.CreateContext())
            .AddScoped(_ => copier)
            .BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        // Due (never sent), the lock held by a WAL delta turn: nothing is copied, nothing recorded as an attempt.
        await using (await OffsiteLockHolder.TakeAsync())
            Assert.Null(await OffsiteBackupWorkerService.TickAsync(scopes, CancellationToken.None));
        Assert.Empty(google.Uploaded);
        Assert.Null((await service.LoadAsync(host, CancellationToken.None)).State.LastAttemptAt);

        // Lock free: the copy goes, once.
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await OffsiteBackupWorkerService.TickAsync(scopes, CancellationToken.None));
        Assert.Single(google.Uploaded);

        // Nothing due: the tick answers without the lock, even while someone else holds it, and leaves it free afterwards.
        clock.Now = clock.Now.AddMinutes(1);
        await using (await OffsiteLockHolder.TakeAsync())
            Assert.Equal(OffsiteBackupRunResult.NotDue, await OffsiteBackupWorkerService.TickAsync(scopes, CancellationToken.None));
        Assert.Equal(OffsiteBackupRunResult.NotDue, await OffsiteBackupWorkerService.TickAsync(scopes, CancellationToken.None));
        await using (var probe = await OffsiteBackupWorkerService.TryLockAsync(PostgreSqlTenantIsolationFixture.ConnectionString(), TimeSpan.Zero, CancellationToken.None))
            Assert.NotNull(probe);

        // Due again (Şimdi Gönder), but another worker sends it between this tick's look and its lock: asked again under the
        // lock, it is not due any more and nothing is sent twice.
        Assert.Null((await service.RequestRunAsync(host, owner, "t", CancellationToken.None))?.Code);
        Assert.Null((await copier.CheckDueAsync(CancellationToken.None)).NotRun);
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(OffsiteBackupRunResult.NotDue, await copier.RunIfDueAsync(CancellationToken.None));
        Assert.Single(google.Uploaded);

        await transaction.RollbackAsync();
    }

    // The picture archive off-site: each picture a set lists goes to Drive once as its own encrypted object; a second run sends
    // nothing again; a damaged store copy is never sent; a picture no set lists any more stays while a kept set copy could
    // list it and goes after; an older set without a manifest travels exactly as before.
    [PostgreSqlFact]
    public async Task Copier_SendsEachArchivedPictureOnce_NeverADamagedOne_AndRemovesItOnlyAfterEverySetThatCouldListItIsGone()
    {
        await using var db = fixture.CreateContext();
        var tenantId = await NewTenantAsync(db);
        var owner = Guid.CreateVersion7();
        var clock = new OffsiteClock(new DateTimeOffset(2026, 12, 6, 9, 30, 0, TimeSpan.Zero));
        var google = new FakeGoogleDrive();
        var service = new OffsiteBackupSettingsService(db, protection, google, clock);
        await service.SaveAsync(tenantId, owner, "t", new(true, OffsiteBackupRulesTests.Recipient, "NAME", "Ravencia Yedek", 14, 12, ClientId, ClientSecret), null, CancellationToken.None);
        await ConnectAsync(service, tenantId, owner);
        var alerts = new AlertEmailSettingsService(db, protection, clock);
        using var root = new TempBackupRoot();
        var copier = new OffsiteBackupCopier(service, google, new AgeSizedEncryptor(), new BackupSetDirectory(root.Path), new PanelNotificationService(db, clock), alerts, new RecordingAlertSender(), clock, NullLogger<OffsiteBackupCopier>.Instance);
        var tenant = Guid.NewGuid().ToString("N");
        var big = new byte[150_000];
        RandomNumberGenerator.Fill(big);
        var first = root.StorePicture(tenant, big);
        var second = root.StorePicture(tenant, "picture two"u8.ToArray());
        static string Path(string line) => line.Split("  ")[2];
        static string ObjectOf(string line) => OffsiteMediaArchive.ObjectName(Path(line));

        // An older set without a manifest: only the set goes.
        root.WriteSet("20261205T085900Z");
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.DoesNotContain(google.Uploaded.Keys, name => name.StartsWith(OffsiteMediaArchive.ObjectPrefix, StringComparison.Ordinal));
        // The archive switched off: the set lists no picture. No Drive call is made for pictures and no subfolder appears.
        root.WriteSetWithPictures("20261205T205900Z", []);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal((0, (string?)null), (google.ChildFolderCalls, google.MediaFolder));

        root.WriteSetWithPictures("20261206T085900Z", [first, second]);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.MediaFiles.ContainsKey(ObjectOf(first)));
        Assert.True(google.MediaFiles.ContainsKey(ObjectOf(second)));
        Assert.True(OffsiteMediaArchive.IsWholeEncryption(google.MediaFiles[ObjectOf(first)].Size, big.Length));
        var state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal((2, 2, 0, 0, (string?)null), (state.MediaListed, state.MediaOnDrive, state.MediaPending, state.MediaRefused, state.MediaLastError));

        // Nothing is sent again.
        var uploads = google.Uploaded.Count;
        clock.Now = clock.Now.AddHours(12);
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(uploads, google.Uploaded.Count);

        // A new set: the second picture left the panel, a third came, a fourth's store copy is damaged.
        var third = root.StorePicture(tenant, "picture three"u8.ToArray());
        var fourth = root.StorePicture(tenant, "picture four"u8.ToArray());
        File.WriteAllText(System.IO.Path.Combine(root.Path, "media-archive", Path(fourth)), "picture f0ur");
        root.WriteSetWithPictures("20261206T205900Z", [first, third, fourth]);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.MediaFiles.ContainsKey(ObjectOf(third)));
        Assert.False(google.MediaFiles.ContainsKey(ObjectOf(fourth)));
        Assert.True(google.MediaFiles.ContainsKey(ObjectOf(second)), "the older set copies on Drive still list the second picture");
        state = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal((3, 2, 1), (state.MediaListed, state.MediaOnDrive, state.MediaRefused));
        Assert.Equal(new DateTimeOffset(2026, 12, 6, 20, 59, 0, TimeSpan.Zero), state.MediaTombstones![ObjectOf(second)]);

        // While set copies from before the tombstone are on Drive, the picture stays; once retention removed them, it goes.
        clock.Now = clock.Now.AddHours(12);
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.MediaFiles.ContainsKey(ObjectOf(second)));
        foreach (var name in google.Files.Keys.Where(name => name is "20261205T085900Z.tar.age" or "20261205T205900Z.tar.age" or "20261206T085900Z.tar.age").ToList()) google.Files.Remove(name);
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.True(google.MediaFiles.ContainsKey(ObjectOf(second)), "the 20:59 set's own time is the tombstone: still not older than the oldest copy");
        google.Files.Remove("20261206T205900Z.tar.age");
        root.WriteSetWithPictures("20261207T085900Z", [first, third]);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.False(google.MediaFiles.ContainsKey(ObjectOf(second)));
        Assert.True(google.MediaFiles.ContainsKey(ObjectOf(first)));
        Assert.True(google.MediaFiles.ContainsKey(ObjectOf(third)));
        // The pictures are in their own subfolder: the backup folder's listing holds set copies (and that folder) only.
        Assert.DoesNotContain(google.Files.Keys, name => name.StartsWith(OffsiteMediaArchive.ObjectPrefix, StringComparison.Ordinal));

        // Review B7: whatever goes wrong with the pictures after the set is on Drive, the set's copy is recorded as sent and
        // is not sent again.
        google.MediaListFails = new InvalidCastException("unexpected");
        root.WriteSetWithPictures("20261207T205900Z", [first, third]);
        Assert.Equal(OffsiteBackupRunResult.Uploaded, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        var after = (await service.LoadAsync(tenantId, CancellationToken.None)).State;
        Assert.Equal(("20261207T205900Z", 0, "unexpected"), (after.LastSet, after.ConsecutiveFailures, after.MediaLastError));
        var sentCopy = google.Files["20261207T205900Z.tar.age"].Id;
        Assert.Equal(OffsiteBackupRunResult.AlreadyPresent, await copier.RunAsync(await ContextAsync(service, tenantId), CancellationToken.None));
        Assert.Equal(sentCopy, google.Files["20261207T205900Z.tar.age"].Id);
    }

    private async Task ConnectAsync(OffsiteBackupSettingsService service, Guid tenantId, Guid owner)
    {
        var (url, _) = await service.BeginAuthorizationAsync(tenantId, owner, RedirectUri, "t", CancellationToken.None);
        var result = await service.CompleteAuthorizationAsync(tenantId, owner, "code", QueryValue(url!, "state"), null, "t", CancellationToken.None);
        Assert.Null(result.Error);
    }

    private static async Task<OffsiteBackupRunContext> ContextAsync(OffsiteBackupSettingsService service, Guid tenantId)
    {
        var (settings, state) = await service.LoadAsync(tenantId, CancellationToken.None);
        return service.RunContext(tenantId, settings, state).Context!;
    }

    private static async Task<Guid> NewTenantAsync(AppDbContext db)
    {
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        db.Tenants.Add(new Tenant { Id = id, Code = $"offsite-{id:N}"[..30], DisplayName = "Offsite", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<string> RowsAsync(AppDbContext db, Guid tenantId) =>
        string.Join("\n", await db.TenantSettings.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.ValueJson).ToListAsync());

    private static string QueryValue(string url, string key) =>
        Uri.UnescapeDataString(new Uri(url).Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).Single(part => part[0] == key)[1]);
}

[Collection("postgres-integration")]
public sealed class OffsiteBackupEndToEndTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    [PostgreSqlFact]
    public async Task Settings_AreTheInstallationsAdministratorsAlone_TakeThePassword_AndNeverReturnTheSecret()
    {
        await fixture.AsHostAsync();
        var (admin, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        var (administrator, administratorCsrf, administratorSignIn) = await fixture.SignInAsync(MembershipRole.Administrator);
        var (operations, _, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations);
        using (admin)
        using (administrator)
        using (administratorSignIn)
        using (operations)
        using (operationsSignIn)
        {
            using var forbidden = await operations.GetAsync("/api/v1/settings/offsite-backup");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

            var body = new { enabled = false, ageRecipient = OffsiteBackupRulesTests.Recipient, folderMode = "NAME", folderValue = "", keepDays = 14, keepMonths = 12, clientId = "123456789-abcdefghijklmnop.apps.googleusercontent.com", clientSecret = "GOCSPX-e2e-secret-000001" };
            // A workspace's administrator neither reads the copy's state nor changes where it goes, even with the right password.
            using (var adminRead = await administrator.GetAsync("/api/v1/settings/offsite-backup"))
                Assert.Equal(HttpStatusCode.Forbidden, adminRead.StatusCode);
            using (var adminSave = await administrator.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/settings/offsite-backup", administratorCsrf, new { body.enabled, body.ageRecipient, body.folderMode, body.folderValue, body.keepDays, body.keepMonths, body.clientId, body.clientSecret, password = ApiEndToEndFixture.Password })))
                Assert.Equal(HttpStatusCode.Forbidden, adminSave.StatusCode);
            using (var adminConnect = await administrator.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/settings/offsite-backup/google/authorize", administratorCsrf, new { password = ApiEndToEndFixture.Password })))
                Assert.Equal(HttpStatusCode.Forbidden, adminConnect.StatusCode);

            using var withoutPassword = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/settings/offsite-backup", csrf, body));
            Assert.False(withoutPassword.IsSuccessStatusCode);

            using var saved = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/settings/offsite-backup", csrf, new { body.enabled, body.ageRecipient, body.folderMode, body.folderValue, body.keepDays, body.keepMonths, body.clientId, body.clientSecret, password = ApiEndToEndFixture.Password, recoveryCode = codes[0] }));
            var savedText = await saved.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.DoesNotContain("GOCSPX-e2e-secret-000001", savedText, StringComparison.Ordinal);
            var view = JsonDocument.Parse(savedText).RootElement;
            Assert.True(view.GetProperty("clientSecretSaved").GetBoolean());
            Assert.EndsWith("/settings/google-drive-callback", view.GetProperty("redirectUri").GetString(), StringComparison.Ordinal);

            using var authorize = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/settings/offsite-backup/google/authorize", csrf, new { password = ApiEndToEndFixture.Password, recoveryCode = codes[1] }));
            Assert.Equal(HttpStatusCode.OK, authorize.StatusCode);
            var url = JsonDocument.Parse(await authorize.Content.ReadAsStringAsync()).RootElement.GetProperty("url").GetString()!;
            Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?", url, StringComparison.Ordinal);
            Assert.DoesNotContain("GOCSPX", url, StringComparison.Ordinal);

            using var forged = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/settings/offsite-backup/google/complete", csrf, new { code = "x", state = "forged" }));
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            Assert.Equal("OFFSITE_BACKUP_STATE_INVALID", (await ApiTestHost.ProblemAsync(forged)).GetProperty("code").GetString());

            using var read = await admin.GetAsync("/api/v1/settings/offsite-backup");
            Assert.DoesNotContain("GOCSPX-e2e-secret-000001", await read.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.DoesNotContain(await db.TenantSettings.AsNoTracking().Where(x => x.TenantId == fixture.TenantId).Select(x => x.ValueJson).ToListAsync(), json => json.Contains("GOCSPX-e2e-secret-000001", StringComparison.Ordinal));
            // The new age key reached the owner as a shared notice.
            Assert.True(await db.PanelNotifications.AnyAsync(x => x.TenantId == fixture.TenantId && x.UserId == null && x.ClientKey.StartsWith("offsite-backup:destination:") && x.Message.Contains("age açık anahtarı")));
        }
    }
}
