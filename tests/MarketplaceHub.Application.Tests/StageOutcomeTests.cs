using MarketplaceHub.Application;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class StageOutcomeTests
{
    [Fact]
    public void Stop_and_continue_say_what_they_are()
    {
        StageOutcome<bool> stopped = StageOutcome.Stop(false);
        StageOutcome<bool> going = StageOutcome.Continue();
        StageOutcome<string, int> withValue = StageOutcome.Continue(7);
        StageOutcome<string, int> refused = StageOutcome.Stop("refused");

        Assert.Equal((true, false), (stopped.Stops, stopped.Answer));
        Assert.False(going.Stops);
        Assert.Equal((false, 7), (withValue.Stops, withValue.Value));
        Assert.Equal((true, "refused"), (refused.Stops, refused.Answer));
    }

    [Fact]
    public void A_null_answer_or_value_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => StageOutcome.Stop<bool?>(null));
        Assert.Throws<ArgumentNullException>(() => StageOutcome.Continue<string>(null!));
    }

    [Fact]
    public void A_carrier_not_made_by_the_factory_throws_when_converted()
    {
        Assert.Throws<InvalidOperationException>(() => { StageOutcome<bool> outcome = default(StageStop<bool>); return outcome; });
        Assert.Throws<InvalidOperationException>(() => { StageOutcome<bool, int> outcome = default(StageContinue<int>); return outcome; });
    }

    // The gap the type cannot close: the outcome is a struct, so a stage's `return default;` goes on, like Continue().
    [Fact]
    public void A_default_outcome_goes_on()
    {
        Assert.False(default(StageOutcome<bool>).Stops);
        Assert.False(default(StageOutcome<string, int>).Stops);
    }
}
