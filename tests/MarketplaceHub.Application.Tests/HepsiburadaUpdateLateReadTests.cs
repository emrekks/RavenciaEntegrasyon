using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 13 Dec 2026: three SLR007 picture updates were answered "MEDIA ... REJECTED" at the +2 min poll, yet Hepsiburada showed
// the pictures (the owner did not upload them by hand). The refused line now keeps its raw answer as codes, and a late
// re-read changes a variant only on positive evidence. Synthetic data only.
public sealed class HepsiburadaUpdateLateReadTests
{
    private static RemoteOperationLine OneLine(string productStatus, string fieldsJson)
    {
        using var document = JsonDocument.Parse($$"""
            { "data": [ { "merchantId": "m", "items": [ { "hbSku": "HBV1", "productStatus": "{{productStatus}}", "updateResults": {{fieldsJson}} } ] } ] }
            """);
        return Assert.Single(HepsiburadaJsonMapper.ProductUpdateStatus(document.RootElement, "trk").Lines);
    }

    [Fact]
    public void ARefusalKeepsWhetherItCameCompletedOrUncompleted()
    {
        const string fields = """[ { "fieldName": "MEDIA", "fieldResult": "REJECTED", "rejectReason": "3. görsel için verilen linkte geçerli bir görsel yer almalıdır" }, { "fieldName": "NAME", "fieldResult": "APPROVED" } ]""";
        var completed = OneLine("COMPLETED", fields);
        var uncompleted = OneLine("UNCOMPLETED", fields);

        // Both are read as a refusal, as before; only the recorded codes tell them apart.
        Assert.Equal(("UPDATE_REJECTED", false), (completed.Status, completed.Succeeded));
        Assert.Equal(("UPDATE_REJECTED", false), (uncompleted.Status, uncompleted.Succeeded));
        Assert.Equal("productStatus=COMPLETED; MEDIA=REJECTED, NAME=APPROVED", completed.ResultCodes);
        Assert.Equal("productStatus=UNCOMPLETED; MEDIA=REJECTED, NAME=APPROVED", uncompleted.ResultCodes);
        Assert.Equal(["MEDIA"], HepsiburadaJsonMapper.FieldsWithResult(completed.ResultCodes, "REJECTED"));
    }

    [Fact]
    public void AnAcceptedOrReviewedLineCarriesNoCodes()
    {
        Assert.Null(OneLine("COMPLETED", """[ { "fieldName": "MEDIA", "fieldResult": "APPROVED" } ]""").ResultCodes);
        Assert.Null(OneLine("UNCOMPLETED", """[ { "fieldName": "MEDIA", "fieldResult": "IN_PROGRESS" } ]""").ResultCodes);
    }

    [Fact]
    public void TheCodesNameFieldsOnlyNeverAReasonText()
    {
        var line = OneLine("COMPLETED", """[ { "fieldName": "ATTRIBUTE", "attributes": [ { "attributeId": "renk", "displayName": "Renk", "fieldResult": "REJECTED", "rejectReason": "Renk listede yok 0532" } ] } ]""");
        Assert.Equal("productStatus=COMPLETED; ATTRIBUTE_RENK=REJECTED", line.ResultCodes);
        Assert.DoesNotContain("0532", line.ResultCodes);
    }

    // Review of 14 Dec 2026 (D5): the recorded codes are cut at twelve entries; a refused field is always among them, first.
    [Fact]
    public void ARefusedFieldIsNeverCutFromTheCodes()
    {
        var approved = string.Join(", ", Enumerable.Range(1, 14).Select(index => $$"""{ "fieldName": "ALAN{{index}}", "fieldResult": "APPROVED" }"""));
        var line = OneLine("COMPLETED", $$"""[ {{approved}}, { "fieldName": "MEDIA", "fieldResult": "REJECTED", "rejectReason": "3. görsel" } ]""");
        Assert.StartsWith("productStatus=COMPLETED; MEDIA=REJECTED, ALAN1=APPROVED", line.ResultCodes);
        Assert.Equal(["MEDIA"], HepsiburadaJsonMapper.FieldsWithResult(line.ResultCodes, "REJECTED"));
        Assert.Equal(12, line.ResultCodes!.Split("; ")[1].Split(", ").Length);
    }

    // Review of 14 Dec 2026 (D2): an answer still in review is told apart from a refusal answered again and a failed read.
    [Fact]
    public void ALateAnswerIsCountedAsRefusedAgainInReviewOrNothing()
    {
        var late = new HepsiburadaUpdateLateRead(Guid.NewGuid(), Guid.NewGuid(), "POLL_CONTENT", DateTimeOffset.UnixEpoch, [Guid.NewGuid()]);
        RemoteOperationLine refused = new("S", false, "H", "MEDIA", false, "UPDATE_REJECTED");
        RemoteOperationLine review = new("S", true, "H", null, false, "UPDATE_IN_REVIEW");
        Assert.Equal((1, 0), Counts(ProductJobService.CountLateAnswer(late, new("t", "COMPLETED", [refused]), [refused])));
        Assert.Equal((0, 1), Counts(ProductJobService.CountLateAnswer(late, new("t", "COMPLETED", [review]), [review])));
        Assert.Equal((0, 1), Counts(ProductJobService.CountLateAnswer(late, new("t", "IN_PROGRESS", []), [])));
        Assert.Equal((0, 0), Counts(ProductJobService.CountLateAnswer(late, null, [])));
        Assert.Equal((0, 0), Counts(ProductJobService.CountLateAnswer(late, new("t", "COMPLETED", []), [null])));
        static (int, int) Counts(HepsiburadaUpdateLateRead read) => (read.ReadsAnswered, read.ReadsInReview);
    }

    private const string RefusedMedia = "productStatus=COMPLETED; MEDIA=REJECTED, NAME=APPROVED";

    public static TheoryData<string, bool, string?, string[]?, bool> Evidence() => new()
    {
        // Completed with every field approved: the refusal no longer stands.
        { "approved", true, "UPDATE_APPROVED", ["MEDIA", "NAME"], true },
        // Partly approved: only when the refused field is among the approved ones.
        { "partly, media approved", true, "UPDATE_PARTIALLY_APPROVED", ["MEDIA"], true },
        { "partly, media not approved", true, "UPDATE_PARTIALLY_APPROVED", ["NAME"], false },
        // In review, refused again or anything else: no evidence.
        { "in review", true, "UPDATE_IN_REVIEW", null, false },
        { "refused again", false, "UPDATE_REJECTED", null, false },
        { "import line", true, "MATCHED", null, false }
    };

    [Theory]
    [MemberData(nameof(Evidence))]
    public void OnlyPositiveEvidenceConfirmsARefusedLine(string label, bool succeeded, string? status, string[]? approved, bool confirms)
    {
        var line = new RemoteOperationLine("SKU-1", succeeded, "HBV1", succeeded ? null : "MEDIA: 3. görsel", false, status, ApprovedFields: approved);
        Assert.True(confirms == ProductJobService.ConfirmsRefusedLine(line, RefusedMedia), label);
    }

    [Fact]
    public void NoLineIsNoEvidence() => Assert.False(ProductJobService.ConfirmsRefusedLine(null, RefusedMedia));

    [Fact]
    public void TheReadsAreDueAtFifteenMinutesAndOneHourAfterTheRefusal()
    {
        var refusedAt = new DateTimeOffset(2026, 12, 13, 13, 44, 0, TimeSpan.Zero);
        var late = new HepsiburadaUpdateLateRead(Guid.NewGuid(), Guid.NewGuid(), "POLL_CONTENT", refusedAt, [Guid.NewGuid()]);
        Assert.Equal(2, ProductJobService.LateReadMaxReads);
        Assert.Equal(TimeSpan.FromMinutes(45), ProductJobService.NextLateReadDelay(late with { ReadsDone = 1 }, refusedAt.AddMinutes(15)));
        // A read held back past its time is due at once (one minute).
        Assert.Equal(TimeSpan.FromMinutes(1), ProductJobService.NextLateReadDelay(late with { ReadsDone = 1 }, refusedAt.AddHours(2)));
    }

    [Fact]
    public void TheWaitBetweenTheReadsIsACheckNotAFailure() =>
        Assert.True(JobWaitingPolicy.IsWaitingCode(ProductJobService.LateReadPendingCode));
}
