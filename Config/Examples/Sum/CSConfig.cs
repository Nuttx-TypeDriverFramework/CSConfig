using CSConfig.Runtime;

namespace ConfigDescriptions.Examples.Sum;

internal sealed class ArithmeticMenu : Menu
{
    internal enum Operation { Add, Subtract }

    public Config<bool> Enabled { get; }
    public Config<int> First { get; }
    public Config<int> Second { get; }
    public Choice<Operation> Operator { get; }
    public Config<bool> EnabledDetail { get; private set; } = null!;
    public Config<bool> IdleDetail { get; private set; } = null!;
    public Computed<int> Result { get; private set; } = null!;

    internal ArithmeticMenu() : base("Arithmetic example")
    {
        Enabled = this.Config("SUM_ENABLED", "Enable calculation", true);
        First = this.Config("SUM_FIRST", "First value", 2);
        Second = this.Config<int>("SUM_SECOND")
            .Prompt("Second value")
            .DefaultFrom(() => checked(First.Value + 1));
        Operator = this.Choice<Operation>("ARITHMETIC_OPERATION", choice =>
        {
            choice.Prompt("Operation");
            choice.Default(Operation.Add);
            choice.Option(Operation.Add, "SUM_ADD", "Add");
            choice.Option(Operation.Subtract, "SUM_SUBTRACT", "Subtract");
        });
        if (Enabled.Value)
        {
            EnabledDetail = this.Config("SUM_ACTIVE_DETAIL", "Calculation enabled", true);
            Result = this.Computed("SUM_RESULT", "Result", () => Operator.Value == Operation.Subtract
                ? checked(First.Value - Second.Value) : checked(First.Value + Second.Value));
            this.Require(() => First.Value >= 0 && Second.Value >= 0,
                "Enabled arithmetic requires non-negative input values.");
        }
        else
        {
            IdleDetail = this.Config("SUM_IDLE_DETAIL", "Calculation disabled", true);
        }
    }
}
