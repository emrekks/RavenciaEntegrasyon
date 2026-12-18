namespace MarketplaceHub.Application;

// Where one stage of a run in stages leaves the run: Stop(answer) ends it with that answer, Continue goes on to the next
// stage (with the stage's value where it has one). The run reads it as `if (await Stage(...) is { Stops: true } stage) return
// stage.Answer;`. A stage returns StageOutcome.Stop(answer), StageOutcome.Continue() or StageOutcome.Continue(value); the
// generic forms take them by an implicit conversion. Stop and Continue(value) refuse a null, and a carrier not made by them
// (`default(StageStop<T>)`) throws when it is converted. One gap the type cannot close: StageOutcome<...> is a struct, so a
// stage that writes `return default;` goes on (Stops is false) exactly like Continue() (StageOutcomeTests pins it).
public static class StageOutcome
{
    public static StageStop<TAnswer> Stop<TAnswer>(TAnswer answer) => new(answer ?? throw new ArgumentNullException(nameof(answer)));
    public static StageContinue Continue() => default;
    public static StageContinue<TValue> Continue<TValue>(TValue value) => new(value ?? throw new ArgumentNullException(nameof(value)));
}

// A stage without a value of its own: it stops with an answer or goes on.
public readonly struct StageOutcome<TAnswer>
{
    private StageOutcome(TAnswer answer) => (Stops, Answer) = (true, answer);
    public bool Stops { get; }
    public TAnswer Answer { get; }
    public static implicit operator StageOutcome<TAnswer>(StageStop<TAnswer> stop) => new(stop.Checked());
    public static implicit operator StageOutcome<TAnswer>(StageContinue _) => default;
}

// A stage that hands its value to the next one when it goes on.
public readonly struct StageOutcome<TAnswer, TValue>
{
    private StageOutcome(bool stops, TAnswer answer, TValue value) => (Stops, Answer, Value) = (stops, answer, value);
    public bool Stops { get; }
    public TAnswer Answer { get; }
    public TValue Value { get; }
    public static implicit operator StageOutcome<TAnswer, TValue>(StageStop<TAnswer> stop) => new(true, stop.Checked(), default!);
    public static implicit operator StageOutcome<TAnswer, TValue>(StageContinue<TValue> next) => new(false, default!, next.Checked());
}

// Built only by StageOutcome.Stop / StageOutcome.Continue (internal constructors); a default one throws when converted.
public readonly struct StageStop<TAnswer>
{
    private readonly bool made;
    private readonly TAnswer answer;
    internal StageStop(TAnswer answer) => (made, this.answer) = (true, answer);
    internal TAnswer Checked() => made ? answer : throw new InvalidOperationException("A stage stops only through StageOutcome.Stop(answer).");
}

// Carries nothing: its default is the Continue it stands for.
public readonly struct StageContinue
{
}

public readonly struct StageContinue<TValue>
{
    private readonly bool made;
    private readonly TValue value;
    internal StageContinue(TValue value) => (made, this.value) = (true, value);
    internal TValue Checked() => made ? value : throw new InvalidOperationException("A stage goes on with a value only through StageOutcome.Continue(value).");
}
