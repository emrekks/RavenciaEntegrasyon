using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What each write gate decides on its own and which gate it names, one thing off at a time. Since plan item 6 phase F2 the
// measured send paths take their decision from one stage (WritePermission.EvaluateStage), so a stage that passes where it
// must hold lets a write out: every stage is pinned here to the exact gates it names, and a line of the diagnosis to the
// exact reasons the owner reads. WritePermissionTests pins the lines of the whole diagnosis, WritePermissionStageTests
// that a stage and its chains agree.
public sealed class WritePermissionStageDecisionTests
{
    private const string Open = "OPEN";
    private static readonly string[] All = GateState.Platforms;

    private static string Said(bool passes, IReadOnlyList<WritePermissionReason> reasons)
    {
        Assert.Equal(passes, reasons.Count == 0);
        return passes ? Open : string.Join(",", reasons.Select(x => x.Code));
    }

    private static string Stage(WriteGateSnapshot snapshot, WriteGateStage stage)
    {
        var (passes, reasons) = WritePermission.EvaluateStage(snapshot, stage);
        return Said(passes, reasons);
    }

    // The reasons of a whole line, in the order the send meets its gates ("OPEN" also for a line checked at send time).
    private static string Line(WriteGateSnapshot snapshot, WriteResource resource, WriteTrigger trigger)
    {
        var result = WritePermission.Evaluate(snapshot, resource, trigger);
        return Said(result.Allowed, result.Reasons);
    }

    private static string Line(GateState state, WriteResource resource, WriteTrigger trigger) => Line(state.Snapshot(), resource, trigger);

    private static void Expect(string expected, WriteGateStage stage, GateState state)
    {
        var actual = Stage(state.Snapshot(), stage);
        Assert.True(expected == actual, $"{state.Platform} {stage}: expected {expected}, got {actual} ({state})");
    }

    private static WriteGateSnapshot WithPlatformCode(string code)
    {
        // Trendyol's stored state with only the code changed (the test state builds evidence for the six marketplaces only).
        var snapshot = new GateState("TRENDYOL").Snapshot();
        snapshot.Connection.PlatformCode = code;
        return snapshot;
    }

    private static WriteGateSnapshot WithoutCapability(GateState state, string code)
    {
        var snapshot = state.Snapshot();
        return snapshot with { Capabilities = snapshot.Capabilities.Where(x => x.Code != code).ToList() };
    }

    // --- The server's and the connection's switch, the connection's status ---------------------------------------------

    private static readonly WriteGateStage[] StagesBehindBothSwitches =
    [
        WriteGateStage.AutomaticDispatch, WriteGateStage.AutomaticSubmit, WriteGateStage.CatchUpSchedule, WriteGateStage.NightlyScheduleSlot,
        WriteGateStage.FullReconcileStart, WriteGateStage.PanelSendSubmit, WriteGateStage.PublicationService, WriteGateStage.PublicationSubmit,
        WriteGateStage.ShipmentService, WriteGateStage.ShipmentJob, WriteGateStage.ReturnService, WriteGateStage.ReturnJob
    ];

    [Fact]
    public void WithTheServerSwitchOff_EveryStageHolds_AndNamesOnlyThatSwitch()
    {
        foreach (var platform in All)
        {
            foreach (var stage in StagesBehindBothSwitches)
                Expect("GLOBAL_WRITES_OFF", stage, new GateState(platform, Global: false));
            Expect("GLOBAL_WRITES_OFF", WriteGateStage.InvoiceQueue, new GateState(platform, Global: false));
        }
        foreach (var platform in All.Where(x => x != "SHOPIFY"))
            Expect("GLOBAL_WRITES_OFF", WriteGateStage.PanelSendService, new GateState(platform, Global: false));
    }

    [Fact]
    public void WithTheConnectionSwitchOff_EveryStageHolds_AndNamesOnlyThatSwitch()
    {
        foreach (var platform in All)
            foreach (var stage in StagesBehindBothSwitches.Append(WriteGateStage.ChangeEnqueue).Append(WriteGateStage.InvoiceQueue))
                Expect("CONNECTION_WRITES_OFF", stage, new GateState(platform, Switch: false));
        foreach (var platform in All.Where(x => x != "SHOPIFY"))
            Expect("CONNECTION_WRITES_OFF", WriteGateStage.PanelSendService, new GateState(platform, Switch: false));
    }

    [Fact]
    public void OnAPassiveConnection_EveryStageThatRunsAJobHolds_AndNamesOnlyTheStatus()
    {
        WriteGateStage[] stages =
        [
            WriteGateStage.ChangeEnqueue, WriteGateStage.AutomaticSubmit, WriteGateStage.CatchUpSchedule, WriteGateStage.NightlyScheduleSlot,
            WriteGateStage.FullReconcileStart, WriteGateStage.PanelSendSubmit, WriteGateStage.PublicationService, WriteGateStage.PublicationSubmit,
            WriteGateStage.InvoiceQueue, WriteGateStage.ShipmentService, WriteGateStage.ShipmentJob, WriteGateStage.ReturnService, WriteGateStage.ReturnJob
        ];
        foreach (var platform in All)
            foreach (var stage in stages)
                Expect("CONNECTION_PASSIVE", stage, new GateState(platform, Status: "DISABLED"));
        foreach (var platform in All.Where(x => x != "SHOPIFY"))
            Expect("CONNECTION_PASSIVE", WriteGateStage.PanelSendService, new GateState(platform, Status: "DISABLED"));
    }

    // --- Platformlarda Güncelle (the panel send) -------------------------------------------------------------------------

    [Fact]
    public void ThePanelSend_GoesWhereThePlatformHasOne_AndNeedsAnActiveConnectionExceptOnPazaramaAndPttAvm()
    {
        foreach (var platform in All.Where(x => x != "SHOPIFY"))
        {
            Expect(Open, WriteGateStage.PanelSendService, new GateState(platform));
            Expect(Open, WriteGateStage.PanelSendService, new GateState(platform, Environment: "STAGE"));
            Expect("ENVIRONMENT_UNSUPPORTED", WriteGateStage.PanelSendService, new GateState(platform, Environment: "SANDBOX"));
            // The owner's send asks neither automatic policy.
            Expect(Open, WriteGateStage.PanelSendService, new GateState(platform, Price: false, Stock: null));
        }
        // Shopify's update goes as a publication: no panel send, whatever else is on, and nothing else is named.
        Expect("PANEL_SEND_UNSUPPORTED", WriteGateStage.PanelSendService, new GateState("SHOPIFY"));
        Expect("PANEL_SEND_UNSUPPORTED", WriteGateStage.PanelSendService, new GateState("SHOPIFY", Status: "VERIFIED"));

        foreach (var platform in new[] { "PAZARAMA", "PTTAVM" })
            Expect(Open, WriteGateStage.PanelSendService, new GateState(platform, Status: "VERIFIED"));
        foreach (var platform in new[] { "TRENDYOL", "HEPSIBURADA", "N11" })
            Expect("CONNECTION_NOT_ACTIVATED", WriteGateStage.PanelSendService, new GateState(platform, Status: "VERIFIED"));
    }

    [Fact]
    public void PttAvmsManualWriteSwitch_HoldsItsPanelSendAndPublication_OffOrMissing_AndNoOtherPlatforms()
    {
        WriteGateStage[] stages = [WriteGateStage.PanelSendService, WriteGateStage.PanelSendSubmit, WriteGateStage.PublicationService, WriteGateStage.PublicationSubmit];
        foreach (var stage in stages)
        {
            Expect("EXTERNAL_WRITE_POLICY_DISABLED", stage, new GateState("PTTAVM", Manual: false));
            Expect("EXTERNAL_WRITE_POLICY_DISABLED", stage, new GateState("PTTAVM", Manual: null));
            Expect(Open, stage, new GateState("PTTAVM", Manual: true));
            // The other marketplaces have no such row at all.
            foreach (var platform in new[] { "TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA" })
                Expect(Open, stage, new GateState(platform, Manual: null));
        }
        // The job of a panel send runs on every platform that has both switches on (Shopify's own stage says it has none).
        Expect(Open, WriteGateStage.PanelSendSubmit, new GateState("SHOPIFY"));
    }

    // --- Publication ---------------------------------------------------------------------------------------------------

    [Fact]
    public void APublication_NeedsAConnectionThatIsReady_AndSaysWhyItIsNot()
    {
        foreach (var platform in All)
        {
            Expect(Open, WriteGateStage.PublicationService, new GateState(platform));
            Expect(Open, WriteGateStage.PublicationSubmit, new GateState(platform));
            // Live: only an activated connection. Test: a verified connection whose last test passed.
            Expect("CONNECTION_NOT_ACTIVATED", WriteGateStage.PublicationService, new GateState(platform, Status: "VERIFIED"));
            Expect("STAGE_CONNECTION_NOT_READY", WriteGateStage.PublicationService, new GateState(platform, Environment: "STAGE", Status: "VERIFIED", LastError: "AUTH_FAILED"));
            Expect("CONNECTION_PASSIVE", WriteGateStage.PublicationService, new GateState(platform, Environment: "STAGE", Status: "DISABLED"));
            // The job itself runs on a verified connection; the service and the adapter are what hold it.
            Expect(Open, WriteGateStage.PublicationSubmit, new GateState(platform, Status: "VERIFIED"));
        }
    }

    [Fact]
    public void APublication_OnATestConnection_StillNeedsBothSwitches()
    {
        foreach (var platform in new[] { "TRENDYOL", "HEPSIBURADA", "SHOPIFY" })
        {
            Expect(Open, WriteGateStage.PublicationService, new GateState(platform, Environment: "STAGE", Status: "VERIFIED"));
            Expect("GLOBAL_WRITES_OFF", WriteGateStage.PublicationService, new GateState(platform, Environment: "STAGE", Global: false));
            Expect("CONNECTION_WRITES_OFF", WriteGateStage.PublicationService, new GateState(platform, Environment: "STAGE", Switch: false));
        }
    }

    // An environment that is neither live nor test takes no publication. Shopify, n11, Pazarama and PTT AVM ask for the
    // switches in every environment, so with the server's switch off they name it too; Trendyol and Hepsiburada name the
    // environment alone.
    [Fact]
    public void APublication_InAnUnknownEnvironment_IsHeld()
    {
        foreach (var platform in new[] { "TRENDYOL", "N11", "PAZARAMA", "PTTAVM" })
            Expect("ENVIRONMENT_UNSUPPORTED", WriteGateStage.PublicationService, new GateState(platform, Environment: "SANDBOX"));
        Expect("ENVIRONMENT_UNSUPPORTED", WriteGateStage.PublicationService, new GateState("TRENDYOL", Environment: "SANDBOX", Global: false));
        foreach (var platform in new[] { "N11", "PAZARAMA", "PTTAVM" })
            Expect("ENVIRONMENT_UNSUPPORTED,GLOBAL_WRITES_OFF", WriteGateStage.PublicationService, new GateState(platform, Environment: "SANDBOX", Global: false));
    }

    [Fact]
    public void APublication_NeedsShopifysScopes_AndHepsiburadasEvidenceAndSignIn()
    {
        foreach (var stage in new[] { WriteGateStage.PublicationService, WriteGateStage.PublicationSubmit })
        {
            Expect("CAPABILITY_NOT_VERIFIED", stage, new GateState("HEPSIBURADA", Capabilities: false));
            Expect("HEPSIBURADA_AUTHENTICATION_UNVERIFIED", stage, new GateState("HEPSIBURADA", HepsiburadaBasic: false));
            Expect("HEPSIBURADA_AUTHENTICATION_UNVERIFIED,CAPABILITY_NOT_VERIFIED", stage, new GateState("HEPSIBURADA", HepsiburadaBasic: false, Capabilities: false));
            // The server's Hepsiburada sign-in mode is no one else's gate, and only Shopify and Hepsiburada ask for evidence.
            foreach (var platform in All.Where(x => x != "HEPSIBURADA"))
                Expect(Open, stage, new GateState(platform, HepsiburadaBasic: false));
            foreach (var platform in new[] { "TRENDYOL", "N11", "PAZARAMA", "PTTAVM" })
                Expect(Open, stage, new GateState(platform, Capabilities: false));
        }
        Expect("CAPABILITY_NOT_VERIFIED", WriteGateStage.PublicationService, new GateState("SHOPIFY", Capabilities: false));
        // Each of Shopify's four scopes is needed on its own.
        foreach (var scope in new[] { MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite })
        {
            var (passes, reasons) = WritePermission.EvaluateStage(WithoutCapability(new GateState("SHOPIFY"), scope), WriteGateStage.PublicationService);
            Assert.False(passes);
            Assert.EndsWith($": {scope}.", Assert.Single(reasons).Message, StringComparison.Ordinal);
        }
        // Hepsiburada's evidence is its price and stock write.
        var hepsiburada = Assert.Single(WritePermission.EvaluateStage(new GateState("HEPSIBURADA", Capabilities: false).Snapshot(), WriteGateStage.PublicationSubmit).Reasons);
        Assert.EndsWith(": PRICE_WRITE, INVENTORY_WRITE.", hepsiburada.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACodeThatIsNoMarketplace_IsNamedAsUnsupported_AndNothingElse()
    {
        var eFaturam = WithPlatformCode(MarketplaceDisplayNames.EFaturamCode);
        Assert.Equal("PLATFORM_UNSUPPORTED", Stage(eFaturam, WriteGateStage.PublicationService));
        Assert.Equal("PLATFORM_UNSUPPORTED", Stage(eFaturam, WriteGateStage.CatchUpSchedule));
        Assert.Equal("PLATFORM_UNSUPPORTED", Stage(eFaturam, WriteGateStage.FullReconcileStart));
        Assert.Equal("PLATFORM_UNSUPPORTED", Stage(eFaturam, WriteGateStage.NightlyScheduleSlot));
        Assert.Equal("PLATFORM_UNSUPPORTED", Stage(eFaturam, WriteGateStage.InvoiceQueue));
        // The adapters know the six marketplaces: an action for any other code is held there.
        var unknown = WithPlatformCode("AMAZON");
        Assert.Equal("PLATFORM_UNSUPPORTED", Line(unknown, WriteResource.Shipment, WriteTrigger.OrderAction));
        Assert.Equal("PLATFORM_UNSUPPORTED", Line(unknown, WriteResource.Return, WriteTrigger.OrderAction));
    }

    // --- Invoice link --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheInvoiceLinkQueue_NeedsALiveActivatedConnection_BothServerSwitches_AndShopifysScope()
    {
        foreach (var platform in All)
        {
            Expect(Open, WriteGateStage.InvoiceQueue, new GateState(platform));
            Expect("INVOICE_DELIVERY_WRITES_OFF", WriteGateStage.InvoiceQueue, new GateState(platform, InvoiceWrites: false));
            Expect("GLOBAL_WRITES_OFF,INVOICE_DELIVERY_WRITES_OFF", WriteGateStage.InvoiceQueue, new GateState(platform, Global: false, InvoiceWrites: false));
            Expect("CONNECTION_NOT_ACTIVATED", WriteGateStage.InvoiceQueue, new GateState(platform, Status: "VERIFIED"));
            // The automatic price, stock and order policies are not the invoice link's gates.
            Expect(Open, WriteGateStage.InvoiceQueue, new GateState(platform, Price: false, Stock: false, Shipment: false, Return: false));
        }
        foreach (var platform in All.Where(x => x != "SHOPIFY"))
        {
            Expect("ENVIRONMENT_NOT_PRODUCTION", WriteGateStage.InvoiceQueue, new GateState(platform, Environment: "STAGE"));
            Expect(Open, WriteGateStage.InvoiceQueue, new GateState(platform, Capabilities: false));
        }
        Expect("CAPABILITY_NOT_VERIFIED", WriteGateStage.InvoiceQueue, new GateState("SHOPIFY", Capabilities: false));
    }

    // --- Shipment actions and return decisions ---------------------------------------------------------------------------

    [Fact]
    public void AShipmentActionAndAReturnDecision_EachAnswerToTheirOwnPolicy()
    {
        foreach (var platform in All)
        {
            foreach (var stage in new[] { WriteGateStage.ShipmentService, WriteGateStage.ShipmentJob, WriteGateStage.ReturnService, WriteGateStage.ReturnJob })
                Expect(Open, stage, new GateState(platform));

            Expect("SHIPMENT_WRITE_POLICY_OFF", WriteGateStage.ShipmentService, new GateState(platform, Shipment: false));
            Expect("SHIPMENT_WRITE_POLICY_OFF", WriteGateStage.ShipmentJob, new GateState(platform, Shipment: false));
            Expect(Open, WriteGateStage.ReturnService, new GateState(platform, Shipment: false));
            Expect(Open, WriteGateStage.ReturnJob, new GateState(platform, Shipment: false));

            Expect("RETURN_WRITE_POLICY_OFF", WriteGateStage.ReturnService, new GateState(platform, Return: false));
            Expect("RETURN_WRITE_POLICY_OFF", WriteGateStage.ReturnJob, new GateState(platform, Return: false));
            Expect(Open, WriteGateStage.ShipmentService, new GateState(platform, Return: false));
            Expect(Open, WriteGateStage.ShipmentJob, new GateState(platform, Return: false));

            // A missing row: the service takes it as off, the job (which runs what the service queued) does not ask again.
            Expect("SHIPMENT_WRITE_POLICY_OFF", WriteGateStage.ShipmentService, new GateState(platform, Shipment: null));
            Expect("RETURN_WRITE_POLICY_OFF", WriteGateStage.ReturnService, new GateState(platform, Return: null));
            Expect(Open, WriteGateStage.ShipmentJob, new GateState(platform, Shipment: null));
            Expect(Open, WriteGateStage.ReturnJob, new GateState(platform, Return: null));
        }
    }

    [Fact]
    public void AnOrderAction_GoesOnALiveOrTestConnection_VerifiedOrActive_AndNowhereElse()
    {
        foreach (var platform in All)
            foreach (var stage in new[] { WriteGateStage.ShipmentService, WriteGateStage.ReturnService })
            {
                Expect(Open, stage, new GateState(platform, Status: "VERIFIED"));
                Expect(Open, stage, new GateState(platform, Environment: "STAGE", Capabilities: false));
                Expect("ENVIRONMENT_UNSUPPORTED", stage, new GateState(platform, Environment: "SANDBOX"));
                Expect("CONNECTION_PASSIVE", stage, new GateState(platform, Environment: "STAGE", Status: "DISABLED"));
            }
    }

    // A live Hepsiburada return decision needs the store's RETURN_WRITE record to say "Supported"; its test store, a package
    // action and the other marketplaces do not ask for it at the service.
    [Fact]
    public void ALiveHepsiburadaReturnDecision_NeedsItsSupportedReturnWriteRecord()
    {
        var hepsiburada = new GateState("HEPSIBURADA");
        Assert.Equal("CAPABILITY_NOT_VERIFIED", Stage(WithoutCapability(hepsiburada, MarketplaceCapabilities.ReturnWrite), WriteGateStage.ReturnService));
        Assert.Equal(Open, Stage(WithoutCapability(hepsiburada, MarketplaceCapabilities.ReturnWrite), WriteGateStage.ShipmentService));
        Assert.Equal(Open, Stage(WithoutCapability(hepsiburada, MarketplaceCapabilities.ShipmentWrite), WriteGateStage.ReturnService));

        var notSupported = hepsiburada.Snapshot();
        notSupported.Capabilities.Single(x => x.Code == MarketplaceCapabilities.ReturnWrite).SupportLevel = CapabilitySupportLevel.NotSupported;
        Assert.Equal("CAPABILITY_NOT_VERIFIED", Stage(notSupported, WriteGateStage.ReturnService));
        var named = Assert.Single(WritePermission.EvaluateStage(notSupported, WriteGateStage.ReturnService).Reasons);
        Assert.EndsWith(": RETURN_WRITE.", named.Message, StringComparison.Ordinal);

        Expect(Open, WriteGateStage.ReturnService, new GateState("HEPSIBURADA", Environment: "STAGE", Capabilities: false));
        foreach (var platform in All.Where(x => x != "HEPSIBURADA"))
            Expect(Open, WriteGateStage.ReturnService, new GateState(platform, Capabilities: false));
    }

    // The adapters: Hepsiburada asks its verified SHIPMENT_WRITE for a package action only, Shopify the scope of the action.
    [Fact]
    public void TheAdapterOfAnOrderAction_AsksOnlyTheCapabilityOfThatAction()
    {
        static string Missing(WriteGateSnapshot snapshot, WriteResource resource) =>
            Assert.Single(WritePermission.Evaluate(snapshot, resource, WriteTrigger.OrderAction).Reasons).Message;

        var hepsiburada = WithoutCapability(new GateState("HEPSIBURADA"), MarketplaceCapabilities.ShipmentWrite);
        Assert.Equal("CAPABILITY_NOT_VERIFIED", Line(hepsiburada, WriteResource.Shipment, WriteTrigger.OrderAction));
        Assert.EndsWith(": SHIPMENT_WRITE.", Missing(hepsiburada, WriteResource.Shipment), StringComparison.Ordinal);
        Assert.Equal(Open, Line(hepsiburada, WriteResource.Return, WriteTrigger.OrderAction));

        var shopifyNoShipment = WithoutCapability(new GateState("SHOPIFY"), MarketplaceCapabilities.ShipmentWrite);
        Assert.Equal("CAPABILITY_NOT_VERIFIED", Line(shopifyNoShipment, WriteResource.Shipment, WriteTrigger.OrderAction));
        Assert.EndsWith(": SHIPMENT_WRITE.", Missing(shopifyNoShipment, WriteResource.Shipment), StringComparison.Ordinal);
        Assert.Equal(Open, Line(shopifyNoShipment, WriteResource.Return, WriteTrigger.OrderAction));

        var shopifyNoReturn = WithoutCapability(new GateState("SHOPIFY"), MarketplaceCapabilities.ReturnWrite);
        Assert.Equal("CAPABILITY_NOT_VERIFIED", Line(shopifyNoReturn, WriteResource.Return, WriteTrigger.OrderAction));
        Assert.EndsWith(": RETURN_WRITE.", Missing(shopifyNoReturn, WriteResource.Return), StringComparison.Ordinal);
        Assert.Equal(Open, Line(shopifyNoReturn, WriteResource.Shipment, WriteTrigger.OrderAction));
    }

    // PTT AVM takes no order action from the panel: that alone is said, whatever else is missing.
    [Fact]
    public void PttAvm_TakesNoOrderAction_AndSaysOnlyThat()
    {
        var withoutCredential = new GateState("PTTAVM", Credential: false);
        Assert.Equal("PTTAVM_SHIPMENT_WRITES_UNSUPPORTED", Line(withoutCredential, WriteResource.Shipment, WriteTrigger.OrderAction));
        Assert.Equal("PTTAVM_RETURN_WRITES_UNSUPPORTED", Line(withoutCredential, WriteResource.Return, WriteTrigger.OrderAction));
    }

    // --- Stock and price check (the schedule's slots and a run's start) ------------------------------------------------

    [Fact]
    public void ADeepSlot_NeedsASchedule_OfAnyKnownFrequency_AndNoPausedDeepRun()
    {
        foreach (var platform in All)
        {
            foreach (var frequency in new[] { "DAILY", "WEEKLY", "HOURLY", "EVERY_4_HOURS" })
                Expect(Open, WriteGateStage.NightlyScheduleSlot, new GateState(platform, Schedule: frequency));
            Expect("FULL_RECONCILE_NOT_SCHEDULED", WriteGateStage.NightlyScheduleSlot, new GateState(platform, Schedule: null));
            Expect("FULL_RECONCILE_SCHEDULE_OFF", WriteGateStage.NightlyScheduleSlot, new GateState(platform, Schedule: "OFF"));
            Expect("FULL_RECONCILE_SCHEDULE_OFF", WriteGateStage.NightlyScheduleSlot, new GateState(platform, Schedule: "MONTHLY"));
            Expect("FULL_RECONCILE_RUN_PAUSED", WriteGateStage.NightlyScheduleSlot, new GateState(platform, OpenRun: "PAUSED"));
            Expect(Open, WriteGateStage.NightlyScheduleSlot, new GateState(platform, OpenRun: "RUNNING"));
            Expect(Open, WriteGateStage.NightlyScheduleSlot, new GateState(platform, OpenRun: "PAUSED_HOURLY"));
            // The schedule and the open run are the slot's own conditions, not the start's.
            Expect(Open, WriteGateStage.FullReconcileStart, new GateState(platform, Schedule: null, OpenRun: "PAUSED"));
        }
    }

    [Fact]
    public void AnHourlySlot_NeedsAnHourlySchedule_TheDiffMethod_AndAPlatformThatReadsStock()
    {
        foreach (var platform in All)
        {
            Expect("HOURLY_CYCLE_NOT_SCHEDULED", WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "DAILY"));
            Expect("HOURLY_CYCLE_NOT_SCHEDULED", WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "WEEKLY"));
            Expect("FULL_RECONCILE_NOT_SCHEDULED", WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: null));
            Expect("FULL_RECONCILE_SCHEDULE_OFF", WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "OFF"));
        }
        foreach (var platform in All.Where(x => x != "PTTAVM"))
        {
            Expect(Open, WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "HOURLY", CycleMode: "DIFF"));
            Expect(Open, WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "EVERY_4_HOURS", CycleMode: "DIFF"));
            Expect("HOURLY_CYCLE_SHADOW", WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "HOURLY", CycleMode: "SHADOW"));
            // No method saved: the cycle only measures.
            Expect("HOURLY_CYCLE_SHADOW", WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "HOURLY", CycleMode: null));
            Expect("GLOBAL_WRITES_OFF", WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "HOURLY", CycleMode: "DIFF", Global: false));
            Expect("FULL_RECONCILE_RUN_PAUSED", WriteGateStage.HourlyScheduleSlot, new GateState(platform, Schedule: "HOURLY", CycleMode: "DIFF", OpenRun: "PAUSED"));
        }
        Expect("HOURLY_CYCLE_PTTAVM", WriteGateStage.HourlyScheduleSlot, new GateState("PTTAVM", Schedule: "HOURLY", CycleMode: "DIFF"));
        Expect("HOURLY_CYCLE_PTTAVM", WriteGateStage.HourlyScheduleSlot, new GateState("PTTAVM", Schedule: "HOURLY", CycleMode: "SHADOW"));
    }

    [Fact]
    public void AStockAndPriceCheck_StartsOnlyWithTheAutomaticWritesOpen_OnAConnectionThatTakesIt()
    {
        foreach (var platform in All)
        {
            Expect(Open, WriteGateStage.FullReconcileStart, new GateState(platform));
            Expect("PRICE_WRITE_POLICY_OFF", WriteGateStage.FullReconcileStart, new GateState(platform, Price: false));
            Expect("STOCK_WRITE_POLICY_OFF", WriteGateStage.FullReconcileStart, new GateState(platform, Stock: null));
            Expect("PRICE_WRITE_POLICY_OFF,STOCK_WRITE_POLICY_OFF", WriteGateStage.NightlyScheduleSlot, new GateState(platform, Price: null, Stock: false));
            Expect("ENVIRONMENT_UNSUPPORTED", WriteGateStage.FullReconcileStart, new GateState(platform, Environment: "SANDBOX"));
        }
        // n11, Pazarama and PTT AVM run the check on a verified connection too; the others only once activated.
        foreach (var platform in new[] { "N11", "PAZARAMA", "PTTAVM" })
        {
            Expect(Open, WriteGateStage.FullReconcileStart, new GateState(platform, Status: "VERIFIED"));
            Expect("GLOBAL_WRITES_OFF", WriteGateStage.FullReconcileStart, new GateState(platform, Status: "VERIFIED", Global: false));
        }
        foreach (var platform in new[] { "TRENDYOL", "HEPSIBURADA", "SHOPIFY" })
            Expect("CONNECTION_NOT_ACTIVATED", WriteGateStage.FullReconcileStart, new GateState(platform, Status: "VERIFIED"));
        // Hepsiburada's test store never takes the check.
        Expect("HEPSIBURADA_TEST_STORE", WriteGateStage.FullReconcileStart, new GateState("HEPSIBURADA", Environment: "STAGE"));
        Expect("HEPSIBURADA_TEST_STORE", WriteGateStage.NightlyScheduleSlot, new GateState("HEPSIBURADA", Environment: "STAGE"));
    }

    // --- Bekleyen Stok ve Fiyat Gönderimi (the catch-up) -----------------------------------------------------------------

    private static WriteGateSnapshot WithPolicies(GateState state, Action<List<ConnectionSyncPolicy>> change)
    {
        var snapshot = state.Snapshot();
        var policies = snapshot.Policies.ToList();
        change(policies);
        return snapshot with { Policies = policies };
    }

    private static ConnectionSyncPolicy RetiredStockRow(bool enabled) => new()
    {
        Id = Guid.CreateVersion7(),
        ResourceType = "STOCK_RECONCILE_MEDIUM",
        Enabled = enabled,
        UserDefined = true,
        Version = 1
    };

    // The retry row decides. Only a row nobody ever saved falls back to a retired stock row that is still switched on, so a
    // connection that kept only that row does not lose its retry; any other row that is on does not count.
    [Fact]
    public void TheCatchUpFlow_FollowsItsOwnRow_AndARetiredRowOnlyWhileNobodySavedIt()
    {
        static void Unsave(List<ConnectionSyncPolicy> policies) => policies.Single(x => x.ResourceType == "STOCK_RECONCILE_SHORT").UserDefined = false;

        foreach (var platform in All)
        {
            Expect(Open, WriteGateStage.CatchUpSchedule, new GateState(platform));
            Expect("CATCH_UP_FLOW_OFF", WriteGateStage.CatchUpSchedule, new GateState(platform, CatchUp: false));
            Expect("CATCH_UP_FLOW_OFF", WriteGateStage.CatchUpSchedule, new GateState(platform, CatchUp: null));
            Expect("PRICE_WRITE_POLICY_OFF", WriteGateStage.CatchUpSchedule, new GateState(platform, Price: false));

            var off = new GateState(platform, CatchUp: false);
            Assert.Equal("CATCH_UP_FLOW_OFF", Stage(WithPolicies(off, Unsave), WriteGateStage.CatchUpSchedule));
            Assert.Equal(Open, Stage(WithPolicies(off, policies => { Unsave(policies); policies.Add(RetiredStockRow(enabled: true)); }), WriteGateStage.CatchUpSchedule));
            Assert.Equal("CATCH_UP_FLOW_OFF", Stage(WithPolicies(off, policies => { Unsave(policies); policies.Add(RetiredStockRow(enabled: false)); }), WriteGateStage.CatchUpSchedule));
            Assert.Equal("CATCH_UP_FLOW_OFF", Stage(WithPolicies(off, policies => policies.Add(RetiredStockRow(enabled: true))), WriteGateStage.CatchUpSchedule));
        }
    }

    // --- What a whole line says ----------------------------------------------------------------------------------------

    // One thing off is one reason on the line, even though several gates of the send hold on it.
    [Fact]
    public void OneThingOff_IsNamedOnce_AndNothingElseIsBlamed()
    {
        Assert.Equal("CREDENTIAL_MISSING", Line(new GateState("N11", Credential: false), WriteResource.Shipment, WriteTrigger.OrderAction));
        Assert.Equal("CREDENTIAL_MISSING", Line(new GateState("TRENDYOL", Credential: false), WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery));
        Assert.Equal("CONNECTION_PASSIVE", Line(new GateState("N11", Status: "DISABLED"), WriteResource.Shipment, WriteTrigger.OrderAction));
        Assert.Equal("CONNECTION_PASSIVE", Line(new GateState("TRENDYOL", Environment: "STAGE", Status: "DISABLED"), WriteResource.Publication, WriteTrigger.Publication));
        Assert.Equal("STAGE_CONNECTION_NOT_READY", Line(new GateState("TRENDYOL", Environment: "STAGE", LastError: "AUTH_FAILED"), WriteResource.Publication, WriteTrigger.Publication));
        Assert.Equal("ENVIRONMENT_UNSUPPORTED", Line(new GateState("TRENDYOL", Environment: "SANDBOX"), WriteResource.Shipment, WriteTrigger.OrderAction));
        Assert.Equal("CAPABILITY_NOT_VERIFIED", Line(new GateState("SHOPIFY", Capabilities: false), WriteResource.Shipment, WriteTrigger.OrderAction));
        Assert.Equal("INVOICE_DELIVERY_WRITES_OFF", Line(new GateState("TRENDYOL", InvoiceWrites: false), WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery));
        Assert.Equal("HEPSIBURADA_AUTHENTICATION_UNVERIFIED", Line(new GateState("HEPSIBURADA", HepsiburadaBasic: false), WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery));

        foreach (var platform in All)
        {
            Assert.Equal("GLOBAL_WRITES_OFF", Line(new GateState(platform, Global: false), WriteResource.Publication, WriteTrigger.Publication));
            Assert.Equal("GLOBAL_WRITES_OFF", Line(new GateState(platform, Global: false), WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery));
            if (platform != "PTTAVM") Assert.Equal("GLOBAL_WRITES_OFF", Line(new GateState(platform, Global: false), WriteResource.Shipment, WriteTrigger.OrderAction));
            if (platform != "SHOPIFY") Assert.Equal("GLOBAL_WRITES_OFF", Line(new GateState(platform, Global: false), WriteResource.Stock, WriteTrigger.ManualPanelSend));
        }
        foreach (var platform in new[] { "TRENDYOL", "HEPSIBURADA", "SHOPIFY" })
            Assert.Equal("GLOBAL_WRITES_OFF", Line(new GateState(platform, Environment: "STAGE", Global: false), WriteResource.Publication, WriteTrigger.Publication));
    }

    // Trendyol's adapter sends nothing without API V2 and a User-Agent identity it can put in a header.
    [Fact]
    public void TrendyolsSettings_MustBeV2WithAReadableIdentity()
    {
        var oldApi = new GateState("TRENDYOL").Snapshot();
        oldApi.Connection.ApiVersion = "V1";
        Assert.Equal("TRENDYOL_SETTINGS_INVALID", Line(oldApi, WriteResource.Shipment, WriteTrigger.OrderAction));

        foreach (var settings in new[] { "{not json", "", "[]", """{"ExternalWritesEnabled":true,"UserAgentIdentity":7}""" })
        {
            var snapshot = new GateState("TRENDYOL").Snapshot();
            snapshot.Connection.SettingsJson = settings;
            Assert.Contains("TRENDYOL_SETTINGS_INVALID", WritePermission.Evaluate(snapshot, WriteResource.Shipment, WriteTrigger.OrderAction).Reasons.Select(x => x.Code));
        }
        // No other marketplace has such settings: their API version is not V2 and nothing is said about it.
        foreach (var platform in All.Where(x => x != "TRENDYOL" && x != "PTTAVM"))
            Assert.Equal(Open, Line(new GateState(platform), WriteResource.Shipment, WriteTrigger.OrderAction));
    }

    // The order read is waited for only when the connection reads orders AND keeps its hot cursor.
    [Fact]
    public void TheOrderRead_IsWaitedFor_OnlyWithTheOrderPolicyOnAndTheCursorKept()
    {
        var both = new GateState("TRENDYOL", Orders: true).Snapshot();
        Assert.Equal(WritePermissionState.CheckedAtSend, WritePermission.Evaluate(both, WriteResource.Stock, WriteTrigger.ChangeDispatch).State);
        Assert.Equal(WritePermissionState.Open, WritePermission.Evaluate(both with { OrderCursorExists = false }, WriteResource.Stock, WriteTrigger.ChangeDispatch).State);
        var cursorOnly = new GateState("TRENDYOL", Orders: false).Snapshot() with { OrderCursorExists = true };
        Assert.Equal(WritePermissionState.Open, WritePermission.Evaluate(cursorOnly, WriteResource.Stock, WriteTrigger.ChangeDispatch).State);
    }

    [Fact]
    public void AResult_IsAllowedUnlessAGateHoldsIt()
    {
        Assert.True(WritePermission.Evaluate(new GateState("TRENDYOL").Snapshot(), WriteResource.Stock, WriteTrigger.ChangeDispatch).Allowed);
        Assert.True(WritePermission.Evaluate(new GateState("TRENDYOL", Orders: true).Snapshot(), WriteResource.Stock, WriteTrigger.ChangeDispatch).Allowed);
        Assert.False(WritePermission.Evaluate(new GateState("TRENDYOL", Global: false).Snapshot(), WriteResource.Stock, WriteTrigger.ChangeDispatch).Allowed);

        var refused = Assert.Throws<ArgumentException>(() => WritePermission.Evaluate(new GateState("TRENDYOL").Snapshot(), WriteResource.Publication, WriteTrigger.ChangeDispatch));
        Assert.Contains("Publication is not written by ChangeDispatch.", refused.Message, StringComparison.Ordinal);
    }

    // --- The owner's sentences ---------------------------------------------------------------------------------------------

    // Every gate the panel can name has a code of its own and a sentence to show.
    [Fact]
    public void EveryNamedGate_HasItsOwnCodeAndASentence()
    {
        var named = typeof(WritePermission.Reasons).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.FieldType == typeof(WritePermissionReason))
            .Select(field => (WritePermissionReason)field.GetValue(null)!)
            .Concat(
            [
                WritePermission.Reasons.Passive("DISABLED"), WritePermission.Reasons.NotProduction("STAGE"), WritePermission.Reasons.UnsupportedEnvironment("SANDBOX"),
                WritePermission.Reasons.CapabilityMissing(["PRICE_WRITE"]), WritePermission.Reasons.OrderFreshness(600), WritePermission.Reasons.Fallback("SUBMIT")
            ])
            .ToList();
        Assert.True(named.Count >= 34, $"only {named.Count} reasons found");
        Assert.All(named, reason =>
        {
            Assert.Matches("^[A-Z][A-Z0-9_]+$", reason.Code);
            Assert.True(reason.Message.Trim().Length >= 20 && reason.Message.EndsWith('.'), $"{reason.Code}: '{reason.Message}'");
        });
        Assert.Equal(named.Count, named.Select(x => x.Code).Distinct().Count());
    }

    [Fact]
    public void ASentence_CarriesWhatTheOwnerNeedsToSee()
    {
        Assert.Contains("(durum: DISABLED)", WritePermission.Reasons.Passive("DISABLED").Message, StringComparison.Ordinal);
        Assert.Contains("(ortam: STAGE)", WritePermission.Reasons.NotProduction("STAGE").Message, StringComparison.Ordinal);
        Assert.Contains("(ortam: SANDBOX)", WritePermission.Reasons.UnsupportedEnvironment("SANDBOX").Message, StringComparison.Ordinal);
        Assert.EndsWith(": PRICE_WRITE, INVENTORY_WRITE.", WritePermission.Reasons.CapabilityMissing(["PRICE_WRITE", "INVENTORY_WRITE"]).Message, StringComparison.Ordinal);
        Assert.Equal("GATE_CLOSED_SUBMIT", WritePermission.Reasons.Fallback("SUBMIT").Code);
    }

    // The longest wait for the order read is said in whole minutes, rounded up, never less than one.
    [Theory]
    [InlineData(600, "en çok 10 dk")]
    [InlineData(601, "en çok 11 dk")]
    [InlineData(61, "en çok 2 dk")]
    [InlineData(60, "en çok 1 dk")]
    [InlineData(1, "en çok 1 dk")]
    [InlineData(-120, "en çok 1 dk")]
    public void TheOrderReadWait_IsSaidInWholeMinutesRoundedUp(int seconds, string expected) =>
        Assert.Contains(expected, WritePermission.Reasons.OrderFreshness(seconds).Message, StringComparison.Ordinal);

    // A stage that holds names every gate that holds it once; only a stage nothing explains is named by its fallback.
    [Fact]
    public void AClosedStage_NamesEachHoldingGateOnce_AndFallsBackOnlyWhenNothingExplainsIt()
    {
        var chain = new WritePermission.Chain();
        chain.Stage(true, WritePermission.Reasons.Fallback("FIRST"), (true, WritePermission.Reasons.GlobalOff));
        Assert.Equal(WritePermissionState.Open, chain.Result(0).State);

        chain.Stage(false, WritePermission.Reasons.Fallback("SECOND"), (false, WritePermission.Reasons.SwitchOff), (true, WritePermission.Reasons.GlobalOff));
        chain.Stage(false, WritePermission.Reasons.Fallback("THIRD"), (true, WritePermission.Reasons.GlobalOff), (true, WritePermission.Reasons.PriceOff));
        chain.Stage(false, WritePermission.Reasons.Fallback("FOURTH"), (false, WritePermission.Reasons.StockOff));
        chain.CheckAtSend(WritePermission.Reasons.PushInFlight);
        chain.CheckAtSend(WritePermission.Reasons.PushInFlight);

        var result = chain.Result(30);
        Assert.Equal(WritePermissionState.Closed, result.State);
        Assert.Equal(["GLOBAL_WRITES_OFF", "PRICE_WRITE_POLICY_OFF", "GATE_CLOSED_FOURTH"], result.Reasons.Select(x => x.Code));
        Assert.Equal(["PUSH_IN_FLIGHT"], result.SendTimeChecks.Select(x => x.Code));
        Assert.Equal(30, result.DelaySeconds);
    }
}
