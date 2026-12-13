using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 (SyncCursorProgress): a sync cursor's progress stamps follow from its position, and every position write goes through one
// door (SyncCursorWrites, pinned by SyncCursorWriterArchitectureTests). This closes what that test does not see, so a writer cannot
// skip the rule without a red test:
//   - the rule stays with the door (SyncCursorProgressTracker.Settle) and AppDbContext only hands it the save's entries and clock;
//   - only the tracker sets the stamps (the door sets positions, never stamps);
//   - no cursor is built with a position or a stamp in its initializer (a position written past the door);
//   - the door's two bulk writes, which no save step sees, keep their two named callers (rows that are a state store or a close
//     time, HookBypassInventory); a new caller is a position that moves with no stamp.
public sealed partial class SyncCursorProgressDoorArchitectureTests
{
    private const string Context = "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs";
    private const string Tracker = "src/MarketplaceHub.Infrastructure/Persistence/SyncCursorProgressTracker.cs";
    private const string Positions = "OpaqueCursor|LastModifiedWatermark|LastSuccessAt";
    private const string Stamps = "LastCursorAdvancedAt|CursorStagnantSince";

    private static readonly string[] BulkCallers =
    [
        "src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.PttAvmPartialVariants.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReactivationCatchUpNotice.cs",
    ];

    [GeneratedRegex(@"(?<![\w.])(?:[A-Za-z_][\w.\[\]?!]*\.)?[A-Za-z_]\w*\.(?:" + Stamps + @")\s*(?:=(?![=>])|\?\?=)")]
    private static partial Regex StampAssignment();

    [GeneratedRegex(@"\bnew\s+(?:[\w.]+\.)?SyncCursor\s*(?:\(\s*\))?\s*\{")]
    private static partial Regex CursorInitializer();

    [GeneratedRegex(@"(?<![\w.])(?:" + Positions + "|" + Stamps + @")\s*=(?![=>])")]
    private static partial Regex InitializedField();

    [GeneratedRegex(@"\bSyncCursorWrites\s*\.\s*(?:TrySetCursorAtVersionAsync|MarkSuccessAsync)\s*\(")]
    private static partial Regex BulkDoorWrite();

    private static List<(string File, string Code)> Sources() =>
        [.. ArchitectureSource.Files("src").Where(x => !x.File.Contains("/Migrations/", StringComparison.Ordinal))];

    // The fields a `new SyncCursor { … }` initializer sets that only the door or the tracker may set.
    internal static IEnumerable<string> InitializedPositions(string code)
    {
        foreach (Match match in CursorInitializer().Matches(code))
        {
            var open = match.Index + match.Length - 1;
            var block = code[(open + 1)..ArchitectureSource.Closing(code, open)];
            foreach (Match field in InitializedField().Matches(block)) yield return field.Value;
        }
    }

    [Fact]
    public void The_rule_stays_with_the_door_and_the_context_only_hands_it_the_save()
    {
        var code = Sources().Single(x => x.File == Context).Code;
        Assert.DoesNotMatch(@"Entries\s*<\s*SyncCursor\s*>", code);
        Assert.DoesNotMatch(@"\b(?:" + Stamps + @"|TrackAddition|TrackModification)\b", code);
        Assert.Single(Regex.Matches(code, @"\bSyncCursorProgressTracker\s*\.\s*Settle\s*\(\s*ChangeTracker\b"));
    }

    [Fact]
    public void Only_the_tracker_sets_the_progress_stamps()
    {
        var offenders = Sources().Where(x => x.File != Tracker && StampAssignment().IsMatch(x.Code)).Select(x => x.File).ToList();
        Assert.True(offenders.Count == 0, $"Only SyncCursorProgressTracker sets LastCursorAdvancedAt and CursorStagnantSince: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void No_cursor_is_built_with_a_position_or_a_stamp()
    {
        var offenders = Sources().SelectMany(x => InitializedPositions(x.Code).Select(field => $"{x.File}: {field}")).ToList();
        Assert.True(offenders.Count == 0,
            $"Build the cursor bare and write its position through SyncCursorWrites (the stamps are the tracker's): {string.Join(", ", offenders)}");
    }

    [Fact]
    public void The_bulk_door_writes_keep_their_named_callers()
    {
        var callers = Sources().Where(x => !x.File.EndsWith("/SyncCursorWrites.cs", StringComparison.Ordinal) && BulkDoorWrite().IsMatch(x.Code))
            .Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(BulkCallers, callers);
    }

    [Theory]
    [InlineData("var c = new SyncCursor { Id = id, OpaqueCursor = x };", "OpaqueCursor =")]
    [InlineData("db.SyncCursors.Add(new SyncCursor() { LastSuccessAt = now, Version = 1 });", "LastSuccessAt =")]
    [InlineData("var c = new Domain.SyncCursor { CursorStagnantSince = now };", "CursorStagnantSince =")]
    [InlineData("var c = new SyncCursor { Id = id, ResourceType = \"X\", Version = 1 };", null)]
    [InlineData("var v = new SyncCursorView { OpaqueCursor = x };", null)]
    [InlineData("var c = new SyncCursor { Id = id }; var same = c.OpaqueCursor == x;", null)]
    public void The_initializer_scan_catches_each_shape(string line, string? caught) =>
        Assert.Equal(caught is null ? Array.Empty<string>() : new[] { caught }, InitializedPositions(line).ToArray());

    [Theory]
    [InlineData("cursor.LastCursorAdvancedAt = now;", true)]
    [InlineData("entry.Entity.CursorStagnantSince ??= now;", true)]
    [InlineData("var a = cursor.CursorStagnantSince == null;", false)]
    [InlineData("var a = cursor.LastCursorAdvancedAt;", false)]
    public void The_stamp_scan_catches_each_shape(string line, bool caught) => Assert.Equal(caught, StampAssignment().IsMatch(line));
}
