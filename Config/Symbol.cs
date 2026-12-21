using System.Runtime.CompilerServices;

namespace CSConfig.Runtime;

public delegate RuleValue Expression();

public interface ISymbol
{
    string Name { get; }
}

public sealed class Symbol<T>(string name) : ISymbol where T : notnull
{
    public string Name { get; } = name;
    public T Value
    {
        get => Config<T>.Parse(RuleContext.Current.Symbol(Name));
        set => RuleContext.Current.Assign(Name, Config<T>.Format(value));
    }
    public RuleValue Raw
    {
        get => new(RuleContext.Current.Symbol(Name));
        set => RuleContext.Current.Assign(Name, value.ToString());
    }
}

internal static class RuleAdapter
{
    internal static Rule? Bind(this Expression? expression) => expression == null ? null : _ => expression();
}

// The host compiler places ordinary author if/else declaration blocks into these conditional scopes.
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class AuthorBranches
{
    public static void Run(IMenu menu, Action body, [CallerLineNumber] int line = 0) =>
        ((MenuScope)menu).Definition.Children.Add(new Declaration { Start = new(line, "effect", null, Effect: body) });

    // A module-valued condition limits the strength of every assignment in the branch.
    public static void When(RuleValue condition, Action yes, Action? no = null)
    {
        var context = RuleContext.Current;
        int rank = RuleContext.Rank(condition.ToString());
        int before = context.WriteLimit;
        try
        {
            if (rank > 0) { context.WriteLimit = Math.Min(before, rank); yes(); }
            if (rank < 2 && no != null) { context.WriteLimit = Math.Min(before, 2 - rank); no(); }
        }
        finally { context.WriteLimit = before; }
    }

    public static void If(IMenu menu, Expression condition, Action yes, Action? no = null,
        [CallerLineNumber] int line = 0, [CallerArgumentExpression(nameof(condition))] string? description = null, Func<string>? optionOwner = null)
    {
        var scope = (MenuScope)menu;
        scope.Branch(condition, yes, line, description, optionOwner);
        if (no != null) scope.Branch(() => !condition(), no, line, description);
    }
}
