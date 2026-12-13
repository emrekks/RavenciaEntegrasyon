using Xunit;

namespace MarketplaceHub.Application.Tests;

// Big job 8, phase F1: the one platform table (PlatformProfile) answers exactly what the scattered branches answered before.
// Every expected value below is written out here independently of the table, as the code answered on 10 Dec 2026, so a
// wrong value in the table fails a test instead of silently changing one of the six marketplaces.
public sealed class PlatformProfileTests
{
    [Fact]
    public void The_codes_are_the_stored_values_and_the_table_lists_the_six_marketplaces_in_panel_order()
    {
        Assert.Equal(["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"], PlatformProfile.All.Select(profile => profile.Code).ToArray());
        Assert.Equal(["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY", "TRENDYOL_EFATURAM"],
            [PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify, PlatformCodes.TrendyolEFaturam]);
        Assert.Equal(PlatformCodes.TrendyolEFaturam, MarketplaceDisplayNames.EFaturamCode);
        Assert.Equal(["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"], Infrastructure.Persistence.FullStockReconcileRuns.Platforms);
    }

    // code, batch size, minimum gap seconds, batches per hour, start hour, start minute, reads stock per variant, panel-only invoice link
    [Theory]
    [InlineData("TRENDYOL", 500, 30, 120, 1, 10, true, false)]
    [InlineData("HEPSIBURADA", 500, 60, 60, 1, 25, true, false)]
    [InlineData("N11", 500, 60, 60, 1, 40, true, true)]
    [InlineData("PAZARAMA", 1000, 60, 60, 1, 55, true, true)]
    [InlineData("PTTAVM", 200, 120, 30, 2, 10, false, true)]
    [InlineData("SHOPIFY", 250, 180, 20, 2, 25, true, false)]
    public void The_profile_carries_what_each_scattered_table_answered(string code, int batch, int gap, int perHour, int hour, int minute, bool readsPerVariant, bool panelOnly)
    {
        var profile = PlatformProfile.Of(code);
        Assert.Equal((code, batch, gap, perHour, hour, minute, readsPerVariant, panelOnly),
            (profile.Code, profile.ReconcileBatchSize, profile.ReconcileMinGapSeconds, profile.ReconcileMaxBatchesPerHour, profile.ReconcileStartHour,
                profile.ReconcileStartMinute, profile.ReadsStockPerVariant, profile.InvoiceLinkPanelOnly));
    }

    [Theory]
    [InlineData("TRENDYOL", 500, 30, 120, 1, 10)]
    [InlineData("HEPSIBURADA", 500, 60, 60, 1, 25)]
    [InlineData("N11", 500, 60, 60, 1, 40)]
    [InlineData("PAZARAMA", 1000, 60, 60, 1, 55)]
    [InlineData("PTTAVM", 200, 120, 30, 2, 10)]
    [InlineData("SHOPIFY", 250, 180, 20, 2, 25)]
    public void The_full_stock_reconcile_policy_answers_as_before_for_every_marketplace_in_either_case(string code, int batch, int gap, int perHour, int hour, int minute)
    {
        foreach (var spelling in new[] { code, code.ToLowerInvariant() })
        {
            Assert.Equal(batch, FullStockReconcilePolicy.DefaultBatchSize(spelling));
            Assert.Equal(gap, FullStockReconcilePolicy.DefaultMinGapSecondsFor(spelling));
            Assert.Equal(perHour, FullStockReconcilePolicy.DefaultMaxBatchesPerHour(spelling));
            Assert.Equal((hour, minute), FullStockReconcilePolicy.DefaultTime(spelling));
        }
    }

    [Fact]
    public void An_unknown_code_keeps_the_defaults_the_switches_had()
    {
        Assert.Equal((500, 60, 12, (1, 10)), (FullStockReconcilePolicy.DefaultBatchSize("OTHER"), FullStockReconcilePolicy.DefaultMinGapSecondsFor("OTHER"),
            FullStockReconcilePolicy.DefaultMaxBatchesPerHour("OTHER"), FullStockReconcilePolicy.DefaultTime("OTHER")));
        Assert.True(FullStockReconcilePolicy.DefaultMinGapSeconds == 60);
    }

    [Fact]
    public void The_diff_mode_and_the_hourly_cycle_are_refused_only_for_the_marketplace_that_reads_no_stock_per_variant()
    {
        foreach (var code in new[] { "TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "SHOPIFY", "OTHER", "" })
        {
            Assert.True(FullStockReconcileModes.Allowed(code, FullStockReconcileModes.Diff), code);
            Assert.Null(FullStockReconcilePolicy.SubDailyRefusal(code, "HOURLY", FullStockReconcileModes.Diff));
        }
        foreach (var spelling in new[] { "PTTAVM", "pttavm", "PttAvm" })
        {
            Assert.False(FullStockReconcileModes.Allowed(spelling, FullStockReconcileModes.Diff));
            Assert.True(FullStockReconcileModes.Allowed(spelling, FullStockReconcileModes.Full));
            Assert.Equal(FullStockReconcileModes.Shadow, FullStockReconcileModes.Effective(spelling, FullStockReconcileModes.Diff));
            Assert.Equal(FullStockReconcilePolicy.SubDailyPttAvmRefused, FullStockReconcilePolicy.SubDailyRefusal(spelling, "HOURLY", FullStockReconcileModes.Diff));
        }
        // Ordinal after a trim was never done here: a padded code is an unknown code.
        Assert.True(FullStockReconcileModes.Allowed(" PTTAVM", FullStockReconcileModes.Diff));
    }

    [Theory]
    [InlineData("TRENDYOL", "Trendyol")]
    [InlineData("HEPSIBURADA", "Hepsiburada")]
    [InlineData("N11", "N11")]
    [InlineData("PAZARAMA", "Pazarama")]
    [InlineData("PTTAVM", "PttAVM")]
    [InlineData("SHOPIFY", "Shopify")]
    public void The_display_names_and_the_marketplace_scope_are_unchanged(string code, string name)
    {
        Assert.Equal(name, MarketplaceDisplayNames.Of(code));
        Assert.True(ActiveIntegrationScope.Contains(code));
        Assert.True(ActiveIntegrationScope.IsMarketplace(code));
    }

    // Provider link for Trendyol, Hepsiburada and Shopify; the panel link for n11, Pazarama and PTT AVM, whatever the case;
    // an unknown or padded code is not panel-only (the provider link), a blank one gets none.
    [Theory]
    [InlineData("TRENDYOL", true)]
    [InlineData("HEPSIBURADA", true)]
    [InlineData("SHOPIFY", true)]
    [InlineData("N11", false)]
    [InlineData("n11", false)]
    [InlineData("PAZARAMA", false)]
    [InlineData("PTTAVM", false)]
    [InlineData("pttavm", false)]
    [InlineData(" N11", true)]
    [InlineData("OTHER", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_invoice_link_source_follows_the_profile_as_before(string? code, bool providerLink)
    {
        Assert.Equal(providerLink, MarketplaceInvoiceLinkPolicy.UsesProviderLink(code, MarketplaceInvoiceLinkPolicy.ProviderSource));
        Assert.False(MarketplaceInvoiceLinkPolicy.UsesProviderLink(code, MarketplaceInvoiceLinkPolicy.PanelSource));
    }

    [Fact]
    public void The_scope_adds_the_invoice_provider_and_nothing_else()
    {
        Assert.True(ActiveIntegrationScope.Contains("TRENDYOL_EFATURAM"));
        Assert.False(ActiveIntegrationScope.IsMarketplace("TRENDYOL_EFATURAM"));
        foreach (var code in new[] { "trendyol", " TRENDYOL", "OTHER", "", null })
        {
            Assert.False(ActiveIntegrationScope.Contains(code), code);
            Assert.False(ActiveIntegrationScope.IsMarketplace(code), code);
        }
    }

    [Fact]
    public void An_unknown_code_is_null_for_TryOf_and_an_error_for_Of_and_the_two_lookups_differ_only_in_case()
    {
        Assert.Null(PlatformProfile.TryOf("OTHER"));
        Assert.Null(PlatformProfile.TryOf(null));
        Assert.Null(PlatformProfile.TryOf("pttavm"));
        Assert.Null(PlatformProfile.TryOf(" PTTAVM"));
        Assert.Throws<InvalidOperationException>(() => PlatformProfile.Of("OTHER"));
        Assert.Same(PlatformProfile.Of("PTTAVM"), PlatformProfile.TryOfIgnoreCase("pttavm"));
        Assert.Null(PlatformProfile.TryOfIgnoreCase(" pttavm"));
        Assert.Null(PlatformProfile.TryOfIgnoreCase(null));
    }

    [Fact]
    public void The_codes_are_unique_upper_case_and_every_profile_has_a_display_name()
    {
        Assert.Equal(PlatformProfile.All.Count, PlatformProfile.All.Select(profile => profile.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.All(PlatformProfile.All, profile =>
        {
            Assert.Equal(profile.Code.ToUpperInvariant(), profile.Code);
            Assert.False(string.IsNullOrWhiteSpace(profile.DisplayName));
        });
    }

    // Round 3, first slice (13 Dec 2026): read-side facts. Each row is what the replaced branches answered, written out here.
    // code, keeps known listing values (was `is Trendyol or Hepsiburada`), reads questions (was `== T || HB || N11 || PAZARAMA`)
    [Theory]
    [InlineData("TRENDYOL", true, true)]
    [InlineData("HEPSIBURADA", true, true)]
    [InlineData("N11", false, true)]
    [InlineData("PAZARAMA", false, true)]
    [InlineData("PTTAVM", false, false)]
    [InlineData("SHOPIFY", false, false)]
    public void The_known_listing_values_and_the_question_reads_follow_the_old_branches(string code, bool keepsKnownValues, bool readsQuestions)
    {
        var profile = PlatformProfile.Of(code);
        Assert.Equal((keepsKnownValues, readsQuestions), (profile.KeepsKnownListingValues, profile.Questions is not null));
        Assert.Equal(readsQuestions, PlatformProfile.QuestionPlatformCodes.Contains(code));
        // The first import's reads: a question read where there are questions (the code is normalized there, as before).
        foreach (var spelling in new[] { code, code.ToLowerInvariant(), $" {code} " })
            Assert.Equal(readsQuestions, Infrastructure.Persistence.MarketplaceConnectionService.ActivationReads(spelling, "PRODUCTION", Guid.NewGuid())
                .Any(item => item.JobType == MarketplaceJobTypes.QuestionSync));
    }

    [Fact]
    public void A_code_that_is_not_a_marketplace_keeps_nothing_and_reads_no_questions()
    {
        Assert.Equal(["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA"], PlatformProfile.QuestionPlatformCodes);
        foreach (var code in new[] { "TRENDYOL_EFATURAM", "OTHER", "", "trendyol", " TRENDYOL" })
            Assert.Null(PlatformProfile.TryOf(code));
        foreach (var code in new[] { "TRENDYOL_EFATURAM", "OTHER", "" })
            Assert.DoesNotContain(Infrastructure.Persistence.MarketplaceConnectionService.ActivationReads(code, "PRODUCTION", Guid.NewGuid()),
                item => item.JobType == MarketplaceJobTypes.QuestionSync);
    }

    // code, kinds, statuses, live days, first page, page size, live pages a run, history pages a run, window days (0: none)
    [Theory]
    [InlineData("TRENDYOL", "PRODUCT", "WAITING_FOR_ANSWER,ANSWERED,REPORTED,REJECTED,WAITING_FOR_APPROVE", 14, 0, 50, 6, 3, 14)]
    [InlineData("HEPSIBURADA", "PRODUCT,ORDER", "WAITING_FOR_ANSWER,ANSWERED,REJECTED,EXPIRED", 7, 1, 25, 6, 3, 0)]
    [InlineData("N11", "PRODUCT", "WAITING_FOR_ANSWER,ANSWERED", 14, 0, 50, 1, 1, 0)]
    [InlineData("PAZARAMA", "PRODUCT", "WAITING_FOR_ANSWER,ANSWERED,REJECTED", 14, 1, 50, 3, 2, 0)]
    public void The_question_read_settings_are_what_the_sync_branches_answered(string code, string kinds, string statuses, int liveDays, int firstPage, int pageSize,
        int liveBatches, int historyBatches, int windowDays)
    {
        var questions = PlatformProfile.Of(code).Questions!;
        Assert.Equal((kinds, statuses, liveDays, firstPage, pageSize, liveBatches, historyBatches, windowDays == 0 ? (int?)null : windowDays),
            (string.Join(',', questions.Kinds), string.Join(',', questions.Statuses), questions.LiveDays, questions.FirstPage, questions.PageSize,
                questions.LiveBatches, questions.HistoryBatches, questions.WindowDays));

        // The catch-up splits a long gap into 14-day windows on Trendyol only; every other code (also an unknown one) reads it whole.
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var windows = Infrastructure.Persistence.MarketplaceQuestionService.CatchUpWindows(code, now.AddDays(-41), now);
        Assert.Equal(code == "TRENDYOL" ? 3 : 1, windows.Count);
    }

    [Fact]
    public void The_catch_up_reads_a_gap_whole_for_a_code_without_question_windows()
    {
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        foreach (var code in new[] { "PTTAVM", "SHOPIFY", "TRENDYOL_EFATURAM", "OTHER", "", "trendyol" })
            Assert.Equal([(now.AddDays(-41), now)], Infrastructure.Persistence.MarketplaceQuestionService.CatchUpWindows(code, now.AddDays(-41), now));
    }

    // The nightly link check and the first import's catalog and return reads ran for exactly the six marketplaces: the link
    // check by the exact stored code, the import plans after trimming and upper-casing it.
    [Theory]
    [InlineData("TRENDYOL", true, true)]
    [InlineData("HEPSIBURADA", true, true)]
    [InlineData("N11", true, true)]
    [InlineData("PAZARAMA", true, true)]
    [InlineData("PTTAVM", true, true)]
    [InlineData("SHOPIFY", true, true)]
    [InlineData("pttavm", false, true)]
    [InlineData(" SHOPIFY ", false, true)]
    [InlineData("TRENDYOL_EFATURAM", false, false)]
    [InlineData("OTHER", false, false)]
    [InlineData("", false, false)]
    public void The_marketplace_membership_checks_answer_as_before(string code, bool exactMarketplace, bool normalizedMarketplace)
    {
        Assert.Equal(exactMarketplace, ListingVerificationPolicy.Supports(code));
        Assert.Equal(normalizedMarketplace, Infrastructure.Persistence.MarketplaceConnectionService.CreateReturnActivationBootstrap(code, Guid.NewGuid()) is not null);
        Assert.Equal(normalizedMarketplace, Infrastructure.Persistence.MarketplaceConnectionService.CreateInitialDataSyncPlan(code, Guid.NewGuid(), true).Count > 0);
        Assert.False(ListingVerificationPolicy.Supports(null));
    }
}
