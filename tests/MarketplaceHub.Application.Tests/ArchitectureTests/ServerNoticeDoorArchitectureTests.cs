using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-020: the server's shared bell notices are written through one door (ServerNotices: dedupe, payload cap, store name clip,
// "unread again" and read rules in one place). A new notice kind calls the door; a new raw INSERT into ops.panel_notifications
// or a tracked Add is a second rule set and fails here. The named writers are the ones not moved yet, each for its reason
// (ServerNotices' header).
public sealed partial class ServerNoticeDoorArchitectureTests
{
    private const string Door = "src/MarketplaceHub.Infrastructure/Persistence/ServerNotices.cs";

    private static readonly string[] RawInsertWriters =
    [
        "src/MarketplaceHub.Infrastructure/Persistence/InvoiceProblemNotices.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/PanelNotificationService.cs",
    ];

    private static readonly string[] TrackedAddWriters =
    [
        "src/MarketplaceHub.Infrastructure/Persistence/BackgroundRuns.cs",
    ];

    [GeneratedRegex(@"INSERT\s+INTO\s+ops\.panel_notifications\b", RegexOptions.IgnoreCase)]
    private static partial Regex RawInsert();

    [GeneratedRegex(@"\.PanelNotifications\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync)\s*\(")]
    private static partial Regex TrackedAdd();

    private static List<(string File, string Code)> Sources() =>
        [.. ArchitectureSource.Files("src").Where(x => !x.File.Contains("/Migrations/", StringComparison.Ordinal))];

    // The SQL lives in strings, which ArchitectureSource blanks: this scan reads the files as written (the same files).
    private static List<(string File, string Text)> Texts()
    {
        var root = TestRepository.Root();
        return [.. Sources().Select(x => (x.File, File.ReadAllText(Path.Combine(root, x.File))))];
    }

    [Fact]
    public void Only_the_door_and_the_named_writers_insert_notices_with_sql()
    {
        var writers = Texts().Where(x => x.File != Door && RawInsert().IsMatch(x.Text)).Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(RawInsertWriters, writers);
    }

    [Fact]
    public void Only_the_named_writer_adds_a_tracked_notice()
    {
        var writers = Sources().Where(x => TrackedAdd().IsMatch(x.Code)).Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(TrackedAddWriters, writers);
    }

    [Theory]
    [InlineData("INSERT INTO ops.panel_notifications AS current (\"Id\")", true)]
    [InlineData("insert into ops.panel_notifications (\"Id\")", true)]
    [InlineData("INSERT INTO ops.panel_notification_user_states AS mark", false)]
    [InlineData("UPDATE ops.panel_notifications SET", false)]
    public void The_insert_scan_catches_each_shape(string line, bool caught) => Assert.Equal(caught, RawInsert().IsMatch(line));
}
