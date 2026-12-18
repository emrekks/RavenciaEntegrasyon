using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-012 (audit of 6 Dec 2026, O8): the write diagnosis. These pure tests pin what each line says for the states the owner
// meets (all switches on as on live, one switch off at a time) and the rules that hold on the whole matrix: never "Açık"
// while a gate holds the write, every closed gate named (no fallback), price and stock alike, a follow-up as the dispatch.
// WritePermissionPostgreSqlTests prove against the real send paths that the decision itself is the paths' own.
public sealed class WritePermissionTests
{
    private const string Open = "OPEN", AtSend = "CHECKED_AT_SEND", Closed = "CLOSED";

    private static readonly string[] AllLines = WritePermissionService.Lines.Select(x => x.Key).ToArray();

    private static Dictionary<string, (string State, string[] Codes, string[] Checks, int Delay)> Lines(GateState state) =>
        WritePermissionService.Diagnose(state.Snapshot(), DateTimeOffset.UnixEpoch).Lines
            .ToDictionary(x => x.Key, x => (x.State, x.Reasons.Select(r => r.Code).ToArray(), x.SendTimeChecks.Select(r => r.Code).ToArray(), x.DelaySeconds));

    private static void Expect(GateState state, string line, string expectedState, params string[] codes)
    {
        var actual = Lines(state)[line];
        Assert.True(expectedState == actual.State, $"{state.Platform} {line}: expected {expectedState}, got {actual.State} [{string.Join(", ", actual.Codes)}]");
        foreach (var code in codes) Assert.Contains(code, actual.Codes);
    }

    // As on live (8 Dec 2026): every connection ACTIVE in production, the switches and policies on, the order read on.
    [Theory]
    [MemberData(nameof(PlatformData))]
    public void TheLiveState_SaysWhatGoesAndChecksTheOrderReadAtSendTime(string platform)
    {
        var state = new GateState(platform, Orders: true);
        var lines = Lines(state);
        string Said(string key) => $"{lines[key].State} [{string.Join(",", lines[key].Codes)}] [{string.Join(",", lines[key].Checks)}]";
        Assert.Equal($"{AtSend} [] [ORDER_READ_FRESHNESS]", Said("price-stock-change"));
        Assert.Equal($"{AtSend} [] [PUSH_IN_FLIGHT,ORDER_READ_FRESHNESS]", Said("price-stock-catch-up"));
        Assert.Equal($"{AtSend} [] [RUN_IN_PROGRESS,ORDER_READ_FRESHNESS]", Said("price-stock-nightly"));
        // A DAILY schedule has no hourly cycle.
        Assert.Equal($"{Closed} [HOURLY_CYCLE_NOT_SCHEDULED] [RUN_IN_PROGRESS,READ_QUOTA_FULL,ORDER_READ_FRESHNESS]", Said("price-stock-hourly"));
        Assert.Equal(platform == "SHOPIFY" ? $"{Closed} [PANEL_SEND_UNSUPPORTED] []" : $"{Open} [] []", Said("price-stock-manual"));
        Assert.Equal($"{Open} [] []", Said("publication"));
        Assert.Equal($"{Open} [] []", Said("invoice-link"));
        Assert.Equal(platform == "PTTAVM" ? $"{Closed} [PTTAVM_SHIPMENT_WRITES_UNSUPPORTED] []" : $"{Open} [] []", Said("shipment"));
        Assert.Equal(platform == "PTTAVM" ? $"{Closed} [PTTAVM_RETURN_WRITES_UNSUPPORTED] []" : $"{Open} [] []", Said("return"));
    }

    [Theory]
    [MemberData(nameof(PlatformData))]
    public void AnHourlySchedule_SendsHourlyOnlyWithTheDiffMethod_AndNeverOnPttAvm(string platform)
    {
        Expect(new GateState(platform, Schedule: "HOURLY", CycleMode: "DIFF"), "price-stock-hourly", platform == "PTTAVM" ? Closed : AtSend, platform == "PTTAVM" ? ["HOURLY_CYCLE_PTTAVM"] : []);
        Expect(new GateState(platform, Schedule: "HOURLY", CycleMode: "SHADOW"), "price-stock-hourly", Closed, platform == "PTTAVM" ? "HOURLY_CYCLE_PTTAVM" : "HOURLY_CYCLE_SHADOW");
        Expect(new GateState(platform, Schedule: "HOURLY", CycleMode: null), "price-stock-hourly", Closed);
        // The deep run of an hourly schedule still sends in full.
        Expect(new GateState(platform, Schedule: "HOURLY", CycleMode: "SHADOW"), "price-stock-nightly", AtSend);
        Expect(new GateState(platform, Schedule: null), "price-stock-nightly", Closed, "FULL_RECONCILE_NOT_SCHEDULED");
        Expect(new GateState(platform, Schedule: "OFF"), "price-stock-nightly", Closed, "FULL_RECONCILE_SCHEDULE_OFF");
        Expect(new GateState(platform, Schedule: "OFF"), "price-stock-hourly", Closed, "FULL_RECONCILE_SCHEDULE_OFF");
    }

    // A paused deep run holds every slot until the owner goes on or cancels it: both full-check lines say so. A running run or
    // a paused hourly cycle (cancelled once stuck, closed by the deep slot) is only checked at send time.
    [Theory]
    [MemberData(nameof(PlatformData))]
    public void APausedDeepRun_ClosesTheFullCheckLines_ARunningOneIsCheckedAtSend(string platform)
    {
        var paused = Lines(new GateState(platform, Schedule: "HOURLY", CycleMode: "DIFF", OpenRun: "PAUSED"));
        foreach (var key in new[] { "price-stock-hourly", "price-stock-nightly" })
            Assert.Equal((Closed, true), (paused[key].State, paused[key].Codes.Contains("FULL_RECONCILE_RUN_PAUSED")));
        Expect(new GateState(platform, OpenRun: "RUNNING"), "price-stock-nightly", AtSend);
        Expect(new GateState(platform, OpenRun: "PAUSED_HOURLY"), "price-stock-nightly", AtSend);
        Expect(new GateState(platform, OpenRun: "PAUSED"), "price-stock-change", Open);
    }

    [Theory]
    [MemberData(nameof(PlatformData))]
    public void TheServerSwitchOff_ClosesEveryLine(string platform)
    {
        var lines = Lines(new GateState(platform, Global: false));
        Assert.All(AllLines, key => Assert.Equal(Closed, lines[key].State));
        Assert.All(AllLines.Where(key => platform != "PTTAVM" || key is not ("shipment" or "return")).Where(key => !(platform == "SHOPIFY" && key == "price-stock-manual")),
            key => Assert.Contains("GLOBAL_WRITES_OFF", lines[key].Codes));
    }

    [Theory]
    [MemberData(nameof(PlatformData))]
    public void TheConnectionSwitchOff_ClosesEveryLine(string platform)
    {
        var lines = Lines(new GateState(platform, Switch: false));
        Assert.All(AllLines, key => Assert.Equal(Closed, lines[key].State));
        Assert.All(AllLines.Where(key => platform != "PTTAVM" || key is not ("shipment" or "return")).Where(key => !(platform == "SHOPIFY" && key == "price-stock-manual")),
            key => Assert.Contains("CONNECTION_WRITES_OFF", lines[key].Codes));
    }

    // Owner decision A: an automatic send needs PRICE_WRITE and STOCK_WRITE switched on, a missing row is off; a send the
    // owner starts (Platformlarda Güncelle) asks neither (PanelPriceStockSendPolicy, 9 Nov).
    [Theory]
    [MemberData(nameof(PolicyData))]
    public void AnAutomaticPolicyOffOrMissing_ClosesTheAutomaticLinesOnly(string platform, bool? price, bool? stock)
    {
        var lines = Lines(new GateState(platform, Price: price, Stock: stock, Schedule: "HOURLY", CycleMode: "DIFF"));
        foreach (var key in new[] { "price-stock-change", "price-stock-catch-up", "price-stock-nightly" })
        {
            Assert.Equal(Closed, lines[key].State);
            if (price != true) Assert.Contains("PRICE_WRITE_POLICY_OFF", lines[key].Codes);
            if (stock != true) Assert.Contains("STOCK_WRITE_POLICY_OFF", lines[key].Codes);
        }
        Assert.Equal(platform == "SHOPIFY" ? Closed : Open, lines["price-stock-manual"].State);
        Assert.Equal(Open, lines["publication"].State);
        Assert.Equal(Open, lines["invoice-link"].State);
    }

    // A tested connection that was not activated reads but writes nothing automatically; Pazarama and PTT AVM still take a
    // panel send up to their adapter, which refuses it too.
    [Theory]
    [MemberData(nameof(PlatformData))]
    public void AVerifiedConnection_WritesNothing(string platform)
    {
        var lines = Lines(new GateState(platform, Status: "VERIFIED"));
        foreach (var key in new[] { "price-stock-change", "price-stock-catch-up", "price-stock-nightly", "publication", "invoice-link" })
            Assert.Equal((Closed, true), (lines[key].State, lines[key].Codes.Contains("CONNECTION_NOT_ACTIVATED")));
        Assert.Equal(Closed, lines["price-stock-manual"].State);
        Assert.Equal(Closed, lines["shipment"].State);
    }

    [Theory]
    [MemberData(nameof(PlatformData))]
    public void APassiveConnection_ClosesEveryLine(string platform)
    {
        var lines = Lines(new GateState(platform, Status: "DISABLED"));
        Assert.All(AllLines, key => Assert.Equal(Closed, lines[key].State));
        Assert.All(AllLines.Where(key => platform != "PTTAVM" || key is not ("shipment" or "return")).Where(key => !(platform == "SHOPIFY" && key == "price-stock-manual")),
            key => Assert.Contains("CONNECTION_PASSIVE", lines[key].Codes));
    }

    // A STAGE connection takes no automatic write; a manual one goes where the platform has a test environment.
    [Theory]
    [InlineData("TRENDYOL", true, false, true)]
    [InlineData("HEPSIBURADA", true, true, true)]
    [InlineData("SHOPIFY", true, false, true)]
    [InlineData("N11", false, false, false)]
    [InlineData("PAZARAMA", false, false, false)]
    [InlineData("PTTAVM", false, false, false)]
    public void AStageConnection_TakesOnlyManualWrites(string platform, bool publication, bool panelSend, bool shipment)
    {
        var lines = Lines(new GateState(platform, Environment: "STAGE"));
        foreach (var key in new[] { "price-stock-change", "price-stock-catch-up", "price-stock-nightly", "invoice-link" })
            Assert.Equal(Closed, lines[key].State);
        Assert.Contains("ENVIRONMENT_NOT_PRODUCTION", lines["price-stock-change"].Codes);
        Assert.Equal(publication ? Open : Closed, lines["publication"].State);
        Assert.Equal(panelSend ? Open : Closed, lines["price-stock-manual"].State);
        Assert.Equal(shipment ? Open : Closed, lines["shipment"].State);
        // A failed connection test makes the test connection not ready.
        Assert.Equal(Closed, Lines(new GateState(platform, Environment: "STAGE", LastError: "AUTH_FAILED"))["publication"].State);
    }

    [Theory]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    public void UnverifiedCapabilities_CloseTheWritesThatNeedThem(string platform)
    {
        var lines = Lines(new GateState(platform, Capabilities: false));
        foreach (var key in new[] { "price-stock-change", "publication", "shipment" })
            Assert.Equal((Closed, true), (lines[key].State, lines[key].Codes.Contains("CAPABILITY_NOT_VERIFIED")));
        Assert.Equal(platform == "SHOPIFY" ? Closed : Open, lines["invoice-link"].State);
        Assert.Equal(Closed, lines["return"].State);
    }

    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public void Capabilities_DoNotGateTheOtherMarketplaces(string platform) =>
        Assert.Equal(Lines(new GateState(platform)).Select(x => (x.Key, x.Value.State)), Lines(new GateState(platform, Capabilities: false)).Select(x => (x.Key, x.Value.State)));

    [Fact]
    public void HepsiburadaWithoutBasicAuthentication_WritesNothing()
    {
        var lines = Lines(new GateState("HEPSIBURADA", HepsiburadaBasic: false));
        Assert.All(AllLines, key => Assert.Equal(Closed, lines[key].State));
        Assert.All(AllLines.Where(key => key is not ("price-stock-hourly")), key => Assert.Contains("HEPSIBURADA_AUTHENTICATION_UNVERIFIED", lines[key].Codes));
    }

    [Fact]
    public void PttAvmManualWritesOff_ClosesItsPanelSendAndPublication()
    {
        var lines = Lines(new GateState("PTTAVM", Manual: false));
        Assert.Equal((Closed, Closed), (lines["price-stock-manual"].State, lines["publication"].State));
        Assert.Contains("EXTERNAL_WRITE_POLICY_DISABLED", lines["price-stock-manual"].Codes);
        Assert.Equal(AtSend, lines["price-stock-nightly"].State);
        Assert.Equal(Closed, Lines(new GateState("PTTAVM", Manual: null))["publication"].State);
    }

    [Theory]
    [MemberData(nameof(PlatformData))]
    public void WithoutACredential_NothingGoes(string platform)
    {
        var lines = Lines(new GateState(platform, Credential: false));
        Assert.All(AllLines, key => Assert.Equal(Closed, lines[key].State));
        Assert.Contains("CREDENTIAL_MISSING", lines["price-stock-change"].Codes);
    }

    [Fact]
    public void TrendyolWithoutItsUserAgent_NothingGoes()
    {
        var snapshot = new GateState("TRENDYOL").Snapshot();
        snapshot.Connection.SettingsJson = """{"ExternalWritesEnabled":true}""";
        var view = WritePermissionService.Diagnose(snapshot, DateTimeOffset.UnixEpoch);
        Assert.All(view.Lines, line => Assert.Contains("TRENDYOL_SETTINGS_INVALID", line.Reasons.Select(x => x.Code)));
    }

    [Theory]
    [MemberData(nameof(PlatformData))]
    public void TheInvoiceDeliverySwitchOff_ClosesOnlyTheInvoiceLink(string platform)
    {
        var lines = Lines(new GateState(platform, InvoiceWrites: false));
        Assert.Equal((Closed, true), (lines["invoice-link"].State, lines["invoice-link"].Codes.Contains("INVOICE_DELIVERY_WRITES_OFF")));
        Assert.Equal(Open, lines["publication"].State);
    }

    // SalesContext: a missing SHIPMENT_WRITE / RETURN_WRITE row is off.
    [Theory]
    [InlineData("TRENDYOL", false)]
    [InlineData("TRENDYOL", null)]
    [InlineData("SHOPIFY", false)]
    [InlineData("N11", null)]
    public void AnOrderPolicyOffOrMissing_ClosesItsAction(string platform, bool? value)
    {
        Expect(new GateState(platform, Shipment: value), "shipment", Closed, "SHIPMENT_WRITE_POLICY_OFF");
        Expect(new GateState(platform, Return: value), "return", Closed, "RETURN_WRITE_POLICY_OFF");
        Expect(new GateState(platform, Shipment: value), "return", Open);
    }

    [Theory]
    [MemberData(nameof(PlatformData))]
    public void TheCatchUpFlowOff_ClosesOnlyTheCatchUp(string platform)
    {
        var lines = Lines(new GateState(platform, CatchUp: false));
        Assert.Equal((Closed, true), (lines["price-stock-catch-up"].State, lines["price-stock-catch-up"].Codes.Contains("CATCH_UP_FLOW_OFF")));
        Assert.Equal(Open, lines["price-stock-change"].State);
        Assert.Equal(Closed, Lines(new GateState(platform, CatchUp: null))["price-stock-catch-up"].State);
    }

    // Without the order read (or its cursor) nothing waits for it: the dispatch is open; with it, checked at send time.
    [Fact]
    public void TheOrderRead_IsACheckAtSendTime_NeverAnOpenLine()
    {
        Assert.Equal((Open, 0), (Lines(new GateState("TRENDYOL"))["price-stock-change"].State, Lines(new GateState("TRENDYOL"))["price-stock-change"].Checks.Length));
        Assert.Equal(AtSend, Lines(new GateState("TRENDYOL", Orders: true))["price-stock-change"].State);
        var snapshot = new GateState("TRENDYOL", Orders: true).Snapshot() with { OrderFreshnessMaxWaitSeconds = 0 };
        Assert.Equal(WritePermissionState.Open, WritePermission.Evaluate(snapshot, WriteResource.Stock, WriteTrigger.ChangeDispatch).State);
    }

    [Fact]
    public void TheWriteDelay_IsTheStockWriteInterval()
    {
        Assert.Equal(60, Lines(new GateState("N11", StockDelay: 60))["price-stock-change"].Delay);
        Assert.Equal(60, Lines(new GateState("N11", StockDelay: 60))["price-stock-catch-up"].Delay);
        Assert.Equal(0, Lines(new GateState("N11", StockDelay: 60))["price-stock-manual"].Delay);
    }

    [Fact]
    public void APairNotWrittenByTheTrigger_IsRefused() =>
        Assert.Throws<ArgumentException>(() => WritePermission.Evaluate(new GateState("TRENDYOL").Snapshot(), WriteResource.Publication, WriteTrigger.ChangeDispatch));

    // The publication's marketplace list is the one table of marketplaces (MarketplaceDisplayNames), not a list of its own:
    // each of the six passes that check, any other code (the e-invoice provider, an unknown one) stays closed and is named.
    [Fact]
    public void Publication_TakesItsMarketplacesFromTheOneTable_AndAnyOtherCodeStaysClosed()
    {
        Assert.All(GateState.Platforms, platform => Assert.NotNull(MarketplaceDisplayNames.Of(platform)));
        Assert.All(GateState.Platforms, platform => Assert.DoesNotContain("PLATFORM_UNSUPPORTED", Lines(new GateState(platform))["publication"].Codes));
        foreach (var other in new[] { MarketplaceDisplayNames.EFaturamCode, "AMAZON", "trendyol" })
        {
            // Trendyol's stored state with only the code changed (the test state builds evidence for the six only).
            var snapshot = new GateState("TRENDYOL").Snapshot();
            snapshot.Connection.PlatformCode = other;
            var publication = Assert.Single(WritePermissionService.Diagnose(snapshot, DateTimeOffset.UnixEpoch).Lines, x => x.Key == "publication");
            Assert.Equal(Closed, publication.State);
            Assert.Contains("PLATFORM_UNSUPPORTED", publication.Reasons.Select(x => x.Code));
        }
    }

    // The matrix: every combination of the states that decide a write, on every platform and every pair.
    [Fact]
    public void OnTheWholeMatrix_EveryClosedGateIsNamed_PriceAndStockAgree_AndAFollowUpIsADispatch()
    {
        var evaluated = 0;
        foreach (var state in Matrix())
        {
            var snapshot = state.Snapshot();
            var results = WritePermission.Pairs.ToDictionary(pair => pair, pair => WritePermission.Evaluate(snapshot, pair.Resource, pair.Trigger));
            foreach (var (pair, result) in results)
            {
                evaluated++;
                Assert.False(result.Reasons.Any(x => x.Code.StartsWith("GATE_CLOSED_", StringComparison.Ordinal)), $"{state} {pair}: a closed stage without a named reason");
                Assert.Equal(result.State == WritePermissionState.Closed, result.Reasons.Count > 0);
                Assert.Equal(result.State == WritePermissionState.CheckedAtSend, result.Reasons.Count == 0 && result.SendTimeChecks.Count > 0);
                Assert.Equal(result.Reasons.Count, result.Reasons.Select(x => x.Code).Distinct().Count());
            }
            foreach (var trigger in new[] { WriteTrigger.ChangeDispatch, WriteTrigger.FollowUp, WriteTrigger.CatchUpScan, WriteTrigger.HourlyReconcile, WriteTrigger.NightlyReconcile, WriteTrigger.ManualPanelSend })
                Assert.Equal(Shape(results[(WriteResource.Price, trigger)]), Shape(results[(WriteResource.Stock, trigger)]));
            Assert.Equal(Shape(results[(WriteResource.Stock, WriteTrigger.ChangeDispatch)]), Shape(results[(WriteResource.Stock, WriteTrigger.FollowUp)]));
        }
        Assert.Equal(5_184 * WritePermission.Pairs.Count, evaluated);
    }

    // The reasons come in the order the send meets its gates: a change is held at its enqueue (the price switch) before the
    // dispatch meets the server's flag; a publication at the service (a VERIFIED connection is not activated) before the job
    // meets that flag.
    [Fact]
    public void TheReasonsFollowTheOrderTheSendMeetsTheGates()
    {
        static string[] Codes(GateState state, WriteResource resource, WriteTrigger trigger) =>
            [.. WritePermission.Evaluate(state.Snapshot(), resource, trigger).Reasons.Select(x => x.Code)];

        Assert.Equal(["PRICE_WRITE_POLICY_OFF", "GLOBAL_WRITES_OFF"], Codes(new GateState("TRENDYOL", Global: false, Price: false), WriteResource.Price, WriteTrigger.ChangeDispatch));
        Assert.Equal(["CONNECTION_NOT_ACTIVATED", "GLOBAL_WRITES_OFF"], Codes(new GateState("TRENDYOL", Status: "VERIFIED", Global: false), WriteResource.Publication, WriteTrigger.Publication));
    }

    private static string Shape(WritePermissionResult result) =>
        $"{result.State}|{string.Join(",", result.Reasons.Select(x => x.Code))}|{string.Join(",", result.SendTimeChecks.Select(x => x.Code))}|{result.DelaySeconds}";

    // Every platform × status × environment × server flags × switch × PRICE_WRITE × STOCK_WRITE (on, off, missing), and a
    // fixed-seed sample of the other dimensions (PTT AVM's manual switch, the order policies, the catch-up row, the schedule,
    // capabilities, Hepsiburada's authentication, the credential, the order read, the write delay, a failed test).
    internal static IEnumerable<GateState> Matrix()
    {
        var random = new Random(20261206);
        bool?[] triple = [true, false, null];
        string?[] schedules = [null, "OFF", "DAILY", "WEEKLY", "HOURLY", "EVERY_4_HOURS"];
        string?[] cycles = ["DIFF", "SHADOW", null];
        string?[] openRuns = [null, null, null, "PAUSED", "PAUSED_HOURLY", "RUNNING"];
        foreach (var platform in GateState.Platforms)
            foreach (var status in new[] { "ACTIVE", "VERIFIED", "DISABLED", "DRAFT" })
                foreach (var environment in new[] { "PRODUCTION", "STAGE", "SANDBOX" })
                    foreach (var global in new[] { true, false })
                        foreach (var invoice in new[] { true, false })
                            foreach (var connectionSwitch in new[] { true, false })
                                foreach (var price in triple)
                                    foreach (var stock in triple)
                                        yield return new GateState(platform, status, environment,
                                            LastError: random.Next(4) == 0 ? "AUTH_FAILED" : null,
                                            Global: global, InvoiceWrites: invoice, Switch: connectionSwitch, Price: price, Stock: stock,
                                            Manual: triple[random.Next(3)], Shipment: triple[random.Next(3)], Return: triple[random.Next(3)], CatchUp: triple[random.Next(3)],
                                            Orders: random.Next(2) == 0, StockDelay: random.Next(3) == 0 ? 60 : 0,
                                            Schedule: schedules[random.Next(schedules.Length)], CycleMode: cycles[random.Next(cycles.Length)],
                                            Capabilities: random.Next(3) != 0, HepsiburadaBasic: random.Next(4) != 0, Credential: random.Next(6) != 0,
                                            OpenRun: openRuns[random.Next(openRuns.Length)]);
    }

    public static TheoryData<string> PlatformData() => [.. GateState.Platforms];

    public static TheoryData<string, bool?, bool?> PolicyData()
    {
        var data = new TheoryData<string, bool?, bool?>();
        foreach (var platform in GateState.Platforms)
        {
            data.Add(platform, false, true);
            data.Add(platform, null, true);
            data.Add(platform, true, false);
            data.Add(platform, true, null);
        }
        return data;
    }
}
