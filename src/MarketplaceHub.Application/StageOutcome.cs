namespace MarketplaceHub.Application;

// Where one stage of a run in stages leaves the run: Stop(answer) ends it with that answer, Continue goes on to the next
// stage (with the stage's value where it has one). Both are named, so a stage never stops or goes on by a null. The run reads
// it as `if (await Stage(...) is { Stops: true } stage) return stage.Answer;`. A stage returns StageOutcome.Stop(answer),
// StageOutcome.Continue() or StageOutcome.Continue(value); the generic forms take them by an implicit conversion.
public static class StageOutcome
{
    public static StageStop<TAnswer> Stop<TAnswer>(TAnswer answer) => new(answer ?? throw new ArgumentNullException(nameof(answer)));
    public static StageContinue Continue() => default;
    public static StageContinue<TValue> Continue<TValue>(TValue value) => new(value);
}

// A stage without a value of its own: it stops with an answer or goes on.
public readonly struct StageOutcome<TAnswer>
{
    private StageOutcome(TAnswer answer) => (Stops, Answer) = (true, answer);
    public bool Stops { get; }
    public TAnswer Answer { get; }
    public static implicit operator StageOutcome<TAnswer>(StageStop<TAnswer> stop) => new(stop.Answer);
    public static implicit operator StageOutcome<TAnswer>(StageContinue _) => default;
}

// A stage that hands its value to the next one when it goes on.
public readonly struct StageOutcome<TAnswer, TValue>
{
    private StageOutcome(bool stops, TAnswer answer, TValue value) => (Stops, Answer, Value) = (stops, answer, value);
    public bool Stops { get; }
    public TAnswer Answer { get; }
    public TValue Value { get; }
    public static implicit operator StageOutcome<TAnswer, TValue>(StageStop<TAnswer> stop) => new(true, stop.Answer, default!);
    public static implicit operator StageOutcome<TAnswer, TValue>(StageContinue<TValue> next) => new(false, default!, next.Value);
}

// Made only by StageOutcome.Stop / StageOutcome.Continue.
public readonly record struct StageStop<TAnswer>(TAnswer Answer);
public readonly record struct StageContinue;
public readonly record struct StageContinue<TValue>(TValue Value);
