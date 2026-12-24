using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class JobReadRecorderTests
{
    [Fact]
    public void Every_record_counts_once_and_the_counts_add_up()
    {
        var recorder = new JobReadRecorder();
        recorder.Add("RETURN", new("C-1", "1001", "Accepted", JobReadOutcomes.Unchanged));
        recorder.Add("RETURN", new("C-1", "1001", "Accepted", JobReadOutcomes.Updated));
        recorder.Add("RETURN", new("C-1", "1001", "Accepted", JobReadOutcomes.Unchanged));
        recorder.Add("RETURN", new("C-2", "1002", "Accepted", JobReadOutcomes.New));
        recorder.Add("RETURN", new("C-3", "1003", null, JobReadOutcomes.Failed, "Bağlı sipariş panelde bulunamadı"));
        recorder.Add("RETURN", new("", null, null, JobReadOutcomes.New));

        var counts = recorder.Counts();
        Assert.Equal(new JobReadCounts(3, 1, 1, 0, 0, 1), counts);
        Assert.Equal(counts.Received, counts.Inserted + counts.Updated + counts.Unchanged + counts.Skipped + counts.Failed);
        Assert.Equal("RETURN", recorder.Kind);
    }

    [Fact]
    public void A_product_read_keeps_every_product_and_other_reads_the_first_hundred()
    {
        var recorder = new JobReadRecorder();
        for (var i = 0; i < 250; i++) recorder.Add("PRODUCT", new($"M-{i}", $"869{i} +1", "2 varyant", JobReadOutcomes.Unchanged));
        var (counts, kept, omitted) = recorder.MergeWith(JobReadCounts.Zero, [], 0, JobReadRecorder.Cap("PRODUCT"));

        Assert.Equal((250, 250, 0), (counts.Received, kept.Count, omitted));
        Assert.Equal(JobReadRecorder.MaxRecords, JobReadRecorder.Cap("ORDER"));
        Assert.Equal(JobReadRecorder.MaxProductRecords, JobReadRecorder.Cap("PRODUCT"));
    }

    [Fact]
    public void Merged_slices_keep_problems_first_and_cap_the_list()
    {
        var recorder = new JobReadRecorder();
        for (var i = 0; i < JobReadRecorder.MaxRecords + 20; i++) recorder.Add("ORDER", new($"O-{i}", null, "Created", JobReadOutcomes.Unchanged));
        recorder.Add("ORDER", new("BAD", null, null, JobReadOutcomes.Failed, "x"));
        var previous = new JobReadCounts(2, 1, 0, 1, 0, 0);
        var (counts, kept, omitted) = recorder.MergeWith(previous, [new("P-1", null, null, JobReadOutcomes.New), new("P-2", null, null, JobReadOutcomes.Unchanged)], 0);

        Assert.Equal(2 + JobReadRecorder.MaxRecords + 21, counts.Received);
        Assert.Equal(JobReadRecorder.MaxRecords, kept.Count);
        Assert.Equal("BAD", kept[0].Reference);
        Assert.Equal("P-1", kept[1].Reference);
        Assert.Equal(counts.Received - JobReadRecorder.MaxRecords, omitted);
        Assert.Equal(kept, JobReadRecorder.Deserialize(JobReadRecorder.Serialize(kept)));
        Assert.Empty(JobReadRecorder.Deserialize("not json"));
    }

    [Fact]
    public void The_sentence_says_what_was_read_and_what_came_of_it()
    {
        Assert.Equal("Trendyol'dan 4 iade talebi okundu; hepsi panelde zaten günceldi.", JobReadSentence.Describe("RETURN", "Trendyol", new(4, 0, 0, 4, 0, 0)));
        Assert.Equal("N11'den 3 sipariş okundu: 1 yeni eklendi, 1 güncellendi, 1 işlenemedi.", JobReadSentence.Describe("ORDER", "N11", new(3, 1, 1, 0, 0, 1)));
        Assert.Equal("PttAVM'den okunacak sipariş gelmedi; panelde değişiklik yapılmadı.", JobReadSentence.Describe("ORDER", "PttAVM", JobReadCounts.Zero));
        Assert.Equal("Shopify'dan 1 sipariş okundu; panelde zaten günceldi.", JobReadSentence.Describe("ORDER", "Shopify", new(1, 0, 0, 1, 0, 0)));
    }
}

public sealed class JobReadRecorderRetryTests
{
    [Fact]
    public void A_retry_that_reads_the_same_records_again_counts_them_once()
    {
        var first = new JobReadRecorder();
        first.Add("ORDER", new("1001", null, "Created", JobReadOutcomes.New));
        first.Add("ORDER", new("1002", null, "Created", JobReadOutcomes.Unchanged));
        var (firstCounts, firstKept, firstOmitted) = first.MergeWith(JobReadCounts.Zero, [], 0);

        var retry = new JobReadRecorder();
        retry.Add("ORDER", new("1001", null, "Created", JobReadOutcomes.Unchanged));
        retry.Add("ORDER", new("1002", null, "Picking", JobReadOutcomes.Updated));
        retry.Add("ORDER", new("1003", null, "Created", JobReadOutcomes.New));
        var (counts, kept, omitted) = retry.MergeWith(firstCounts, firstKept, firstOmitted);

        Assert.Equal(new JobReadCounts(3, 2, 1, 0, 0, 0), counts);
        Assert.Equal(3, kept.Count);
        Assert.Equal(0, omitted);
    }

    // 79-2: a record the failed attempt could not apply and the next one read is read, not "işlenemedi" for ever. The slices of one
    // attempt keep the failure: the second record of the same order there is another package of it, not a second look at the first.
    [Theory]
    [InlineData(true, JobReadOutcomes.Updated, 0)]
    [InlineData(false, JobReadOutcomes.Failed, 1)]
    public void A_record_the_retry_read_is_no_longer_failed(bool retry, string expected, int failed)
    {
        var first = new JobReadRecorder();
        first.Add("ORDER", new("1001", null, null, JobReadOutcomes.Failed, "Pazaryeri kaydı eksik."));
        first.Add("ORDER", new("1002", null, null, JobReadOutcomes.Failed, "Pazaryeri kaydı eksik."));
        first.Add("ORDER", new("1003", null, "Created", JobReadOutcomes.New));
        var (firstCounts, firstKept, firstOmitted) = first.MergeWith(JobReadCounts.Zero, [], 0);

        var second = new JobReadRecorder();
        second.Add("ORDER", new("1001", "P-1", "Created", JobReadOutcomes.Updated));
        second.Add("ORDER", new("1003", null, "Created", JobReadOutcomes.Unchanged));
        var (counts, kept, _) = second.MergeWith(firstCounts, firstKept, firstOmitted, retry: retry);

        var read = kept.Single(x => x.Reference == "1001");
        Assert.Equal((expected, retry ? null : "Pazaryeri kaydı eksik."), (read.Outcome, read.Reason));
        // The one nobody read again stays failed; what the first attempt added stays new.
        Assert.Equal(JobReadOutcomes.Failed, kept.Single(x => x.Reference == "1002").Outcome);
        Assert.Equal(new JobReadCounts(3, 1, 1 - failed, 0, 0, 1 + failed), counts);
    }

    [Theory]
    [InlineData("PRODUCT", "ürün")]
    [InlineData("FINANCE", "finans hareketi")]
    [InlineData("INVOICE", "paketin fatura durumu")]
    [InlineData("OTHER", "kayıt")]
    public void Every_kind_has_its_noun(string kind, string noun) => Assert.Equal(noun, JobReadSentence.Noun(kind));
}

public sealed class JobReadTitleTests
{
    [Fact]
    public void A_read_without_its_own_text_gets_a_title_cased_heading()
    {
        Assert.Equal("İade Talebi Okuma", JobReadSentence.Title("RETURN"));
        Assert.Equal("Kayıt Okuma", JobReadSentence.Title("OTHER"));
    }
}
