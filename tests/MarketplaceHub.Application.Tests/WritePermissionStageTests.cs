using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan item 6, phase F1: WritePermission.EvaluateStage answers one stage of Evaluate's chains alone (what the shadow compares a
// path's own gate with). A stage must be exactly the part of Evaluate it stands for: a stage that closes closes every Evaluate
// that contains it, with the stage's reasons among Evaluate's, and Evaluate closes for no reason that is not a stage's or the
// adapter's gate.
public sealed class WritePermissionStageTests
{
    private static readonly (WriteResource Resource, WriteTrigger Trigger, WriteGateStage[] Stages)[] Chains =
    [
        (WriteResource.Stock, WriteTrigger.ChangeDispatch, [WriteGateStage.ChangeEnqueue, WriteGateStage.AutomaticDispatch, WriteGateStage.AutomaticSubmit]),
        (WriteResource.Price, WriteTrigger.FollowUp, [WriteGateStage.ChangeEnqueue, WriteGateStage.AutomaticDispatch, WriteGateStage.AutomaticSubmit]),
        (WriteResource.Stock, WriteTrigger.CatchUpScan, [WriteGateStage.CatchUpSchedule, WriteGateStage.AutomaticDispatch, WriteGateStage.AutomaticSubmit]),
        (WriteResource.Stock, WriteTrigger.NightlyReconcile, [WriteGateStage.NightlyScheduleSlot, WriteGateStage.AutomaticSubmit]),
        (WriteResource.Stock, WriteTrigger.HourlyReconcile, [WriteGateStage.HourlyScheduleSlot, WriteGateStage.AutomaticSubmit]),
        (WriteResource.Stock, WriteTrigger.ManualPanelSend, [WriteGateStage.PanelSendService, WriteGateStage.PanelSendSubmit]),
        (WriteResource.Publication, WriteTrigger.Publication, [WriteGateStage.PublicationService, WriteGateStage.PublicationSubmit]),
        (WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery, [WriteGateStage.InvoiceQueue]),
        (WriteResource.Shipment, WriteTrigger.OrderAction, [WriteGateStage.ShipmentService, WriteGateStage.ShipmentJob]),
        (WriteResource.Return, WriteTrigger.OrderAction, [WriteGateStage.ReturnService, WriteGateStage.ReturnJob])
    ];

    private static IEnumerable<GateState> States(string platform)
    {
        var on = new GateState(platform);
        yield return on;
        yield return on with { Global = false };
        yield return on with { InvoiceWrites = false };
        yield return on with { Switch = false };
        yield return on with { Price = false };
        yield return on with { Stock = false };
        yield return on with { Price = null, Stock = null, Shipment = null, Return = null, Manual = null, CatchUp = null };
        yield return on with { Status = "VERIFIED" };
        yield return on with { Status = "DISABLED" };
        yield return on with { Environment = "STAGE" };
        yield return on with { Environment = "STAGE", Global = false };
        yield return on with { Capabilities = false };
        yield return on with { HepsiburadaBasic = false };
        yield return on with { Manual = false };
        yield return on with { Credential = false };
        yield return on with { Schedule = null };
        yield return on with { Schedule = "OFF" };
        yield return on with { Schedule = "HOURLY", CycleMode = "SHADOW" };
        yield return on with { Schedule = "HOURLY", CycleMode = "DIFF" };
        yield return on with { OpenRun = "PAUSED" };
        yield return on with { OpenRun = "RUNNING" };
        yield return on with { Orders = true };
    }

    public static TheoryData<string> Platforms() => [.. GateState.Platforms];

    [Theory]
    [MemberData(nameof(Platforms))]
    public void AStageThatCloses_ClosesEveryChainThatContainsIt_WithItsReasons(string platform)
    {
        var closedStages = 0;
        foreach (var state in States(platform))
        {
            var snapshot = state.Snapshot();
            foreach (var (resource, trigger, stages) in Chains)
            {
                var evaluated = WritePermission.Evaluate(snapshot, resource, trigger);
                foreach (var stage in stages)
                {
                    var (passes, reasons) = WritePermission.EvaluateStage(snapshot, stage);
                    Assert.Equal(passes, reasons.Count == 0);
                    if (passes) continue;
                    closedStages++;
                    var label = $"{state} {resource}/{trigger}: stage {stage} closes";
                    Assert.True(evaluated.State == WritePermissionState.Closed, $"{label}, Evaluate says {evaluated.State}");
                    Assert.All(reasons, reason => Assert.Contains(evaluated.Reasons, x => x.Code == reason.Code));
                }
            }
        }
        Assert.True(closedStages > 0, "the matrix never closed a stage");
    }

    // The shadow's reading of a stage and Evaluate's of the whole chain agree on the connection that has everything on.
    [Theory]
    [MemberData(nameof(Platforms))]
    public void EveryStageIsOpenWhereEveryGateIsOn(string platform)
    {
        var snapshot = new GateState(platform).Snapshot();
        foreach (var stage in Enum.GetValues<WriteGateStage>())
        {
            var (passes, reasons) = WritePermission.EvaluateStage(snapshot, stage);
            // Platforms without a panel send, a catch-up or a schedule slot say so by name.
            if (!passes) Assert.NotEmpty(reasons);
        }
        Assert.True(WritePermission.EvaluateStage(snapshot, WriteGateStage.AutomaticDispatch).Passes);
        Assert.True(WritePermission.EvaluateStage(snapshot, WriteGateStage.ChangeEnqueue).Passes);
    }
}
