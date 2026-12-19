using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-020: the bell's rows are written through one door (ServerNotices: dedupe, payload cap, store name clip, "unread again"
// and read rules in one place). Every writer goes through it since the second round (19 Dec 2026): the invoice problems'
// numbered notice, a background run's end notice and the browser's own notices included. A new notice kind calls the door;
// a new raw INSERT into ops.panel_notifications or a tracked Add of a notice is a second rule set and fails here.
public sealed partial class ServerNoticeDoorArchitectureTests
{
    private const string Door = "src/MarketplaceHub.Infrastructure/Persistence/ServerNotices.cs";

    [GeneratedRegex(@"INSERT\s+INTO\s+ops\.panel_notifications\b", RegexOptions.IgnoreCase)]
    private static partial Regex RawInsert();

    [GeneratedRegex(@"\.PanelNotifications\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync)\s*\(")]
    private static partial Regex TrackedAdd();

    [GeneratedRegex(@"UPDATE\s+ops\.panel_notifications\b", RegexOptions.IgnoreCase)]
    private static partial Regex RawUpdate();

    private static List<(string File, string Code)> Sources() =>
        [.. ArchitectureSource.Files("src").Where(x => !x.File.Contains("/Migrations/", StringComparison.Ordinal))];

    // The SQL lives in strings, which ArchitectureSource blanks: this scan reads the files as written (the same files).
    private static List<(string File, string Text)> Texts()
    {
        var root = TestRepository.Root();
        return [.. Sources().Select(x => (x.File, File.ReadAllText(Path.Combine(root, x.File))))];
    }

    [Fact]
    public void Only_the_door_inserts_notices_with_sql()
    {
        var writers = Texts().Where(x => x.File != Door && RawInsert().IsMatch(x.Text)).Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Empty(writers);
        Assert.True(RawInsert().IsMatch(Texts().Single(x => x.File == Door).Text), "The door's own insert is no longer seen: the scan reads nothing.");
    }

    [Fact]
    public void No_code_adds_a_tracked_notice()
    {
        var writers = Sources().Where(x => TrackedAdd().IsMatch(x.Code)).Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Empty(writers);
    }

    // A notice's text is rewritten with SQL only by the door too (the numbered notice's close); the read marks go through
    // EF (ServerNotices.ReadAsync and the bell's own marks).
    [Fact]
    public void Only_the_door_rewrites_notices_with_sql()
    {
        var writers = Texts().Where(x => x.File != Door && RawUpdate().IsMatch(x.Text)).Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Empty(writers);
    }

    [Theory]
    [InlineData("INSERT INTO ops.panel_notifications AS current (\"Id\")", true)]
    [InlineData("insert into ops.panel_notifications (\"Id\")", true)]
    [InlineData("INSERT INTO ops.panel_notification_user_states AS mark", false)]
    [InlineData("UPDATE ops.panel_notifications SET", false)]
    public void The_insert_scan_catches_each_shape(string line, bool caught) => Assert.Equal(caught, RawInsert().IsMatch(line));

    [Theory]
    [InlineData("db.PanelNotifications.Add(row);", true)]
    [InlineData("db.PanelNotifications .AddRange(rows)", true)]
    [InlineData("db.PanelNotifications.AsNoTracking().AnyAsync(x => x.Id == id)", false)]
    public void The_tracked_add_scan_catches_each_shape(string line, bool caught) => Assert.Equal(caught, TrackedAdd().IsMatch(line));
}
