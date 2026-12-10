using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 (big job 7, before F4): the position and times of a sync cursor are written through one door, SyncCursorWrites (the
// SyncCursorProgress SaveChanges hook reads them in the tracker). Before it, ~120 places in ~25 files assigned them directly. No file in
// src may assign OpaqueCursor, LastModifiedWatermark or LastSuccessAt of a cursor, or the two fields the progress tracker owns
// (LastCursorAdvancedAt, CursorStagnantSince), except the helper and the tracker; no bulk update or raw SQL may write a cursor row's
// fields (the helper has the two bulk writes). Other entities have fields of the same names (a connection's LastSuccessAt, a sync
// state's): a receiver named `connection` or `state` is one of those and is not a cursor. A new cursor writer calls SyncCursorWrites;
// a new method it needs is added there, with the existing ones as the pattern.
public sealed partial class SyncCursorWriterArchitectureTests
{
    private static readonly string[] Allowed =
    [
        "src/MarketplaceHub.Infrastructure/Persistence/SyncCursorProgressTracker.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/SyncCursorWrites.cs",
    ];

    private const string Fields = "OpaqueCursor|LastModifiedWatermark|LastSuccessAt|LastCursorAdvancedAt|CursorStagnantSince";

    // `receiver.Field = …` / `receiver.Field ??= …` where the receiver's last name is not `connection` or `state`.
    [GeneratedRegex(@"(?<![\w.])(?:[A-Za-z_][\w.\[\]?!]*\.)?(?<receiver>[A-Za-z_]\w*)\.(?:" + Fields + @")\s*(?:=(?![=>])|\?\?=)")]
    private static partial Regex DirectAssignment();

    // A bulk update setting a field, the change tracker's property entry assigned, or raw SQL writing the cursor table.
    [GeneratedRegex(@"SetProperty\(\s*\w+\s*=>\s*\w+\.(?:" + Fields + @")\b"
        + @"|\.Property\(\s*(?:nameof\(\s*\w+\.(?:" + Fields + @")\s*\)|""(?:" + Fields + @")""|\w+\s*=>\s*\w+\.(?:" + Fields + @"))\s*\)\s*\.(?:CurrentValue|IsModified)\s*="
        + @"|(?:UPDATE|INSERT\s+INTO)\s+integration\.sync_cursors")]
    private static partial Regex OtherWrite();

    private static readonly string[] NotCursors = ["connection", "state"];

    private static List<(string File, string Code)> Sources()
    {
        var root = TestRepository.Root();
        return [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (File: Path.GetRelativePath(root, path).Replace('\\', '/'), Code: File.ReadAllText(path)))];
    }

    private static IEnumerable<string> DirectWrites(string code) =>
        DirectAssignment().Matches(code).Where(m => !NotCursors.Contains(m.Groups["receiver"].Value, StringComparer.Ordinal)).Select(m => m.Value);

    [Fact]
    public void No_file_but_the_helper_and_the_tracker_assigns_a_cursor_field()
    {
        var offenders = Sources().Where(x => !Allowed.Contains(x.File) && (DirectWrites(x.Code).Any() || OtherWrite().IsMatch(x.Code)))
            .Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.True(offenders.Count == 0, $"Write a cursor through SyncCursorWrites (add a method there if none fits): {string.Join(", ", offenders)}");
    }

    [Fact]
    public void The_helper_is_the_door_the_writers_use()
    {
        // The door is used: the files that moved to it call it (a guard that matched nothing would pass on an empty scan).
        var users = Sources().Count(x => x.Code.Contains("SyncCursorWrites.", StringComparison.Ordinal));
        Assert.True(users >= 20, $"Only {users} files call SyncCursorWrites.");
    }

    [Theory]
    [InlineData("cursor.OpaqueCursor = x;", true)]
    [InlineData("catchUp.Cursor.LastModifiedWatermark = null;", true)]
    [InlineData("row.LastSuccessAt = now;", true)]
    [InlineData("entry.Entity.LastCursorAdvancedAt = now;", true)]
    [InlineData("cursor.CursorStagnantSince ??= now;", true)]
    [InlineData("connection.LastSuccessAt = now;", false)]
    [InlineData("state.LastSuccessAt = null;", false)]
    [InlineData("var a = cursor.OpaqueCursor == x;", false)]
    [InlineData("var a = cursor.LastSuccessAt;", false)]
    public void The_assignment_pattern_catches_each_shape(string line, bool caught) => Assert.Equal(caught, DirectWrites(line).Any());

    [Theory]
    [InlineData("db.SyncCursors.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSuccessAt, now));", true)]
    [InlineData("entry.Property(x => x.OpaqueCursor).CurrentValue = json;", true)]
    [InlineData("entry.Property(nameof(SyncCursor.LastModifiedWatermark)).IsModified = true;", true)]
    [InlineData("UPDATE integration.sync_cursors SET \"OpaqueCursor\" = NULL", true)]
    [InlineData("DELETE FROM integration.sync_cursors WHERE \"TenantId\"=1", false)]
    [InlineData("var m = entry.Property(nameof(SyncCursor.OpaqueCursor)).IsModified;", false)]
    public void The_other_write_pattern_catches_each_shape(string line, bool caught) => Assert.Equal(caught, OtherWrite().IsMatch(line));
}
