using System.Globalization;
using System.Numerics;

namespace CSConfig.Runtime;

public delegate string Rule(RuleContext context);

public sealed class RuleContext
{
    [ThreadStatic] internal static RuleContext? Active;
    internal static RuleContext Current => Active ?? throw new InvalidOperationException("Read configuration values inside a rule or calculation.");
    internal Func<string, string> Resolve = name => name;
    internal Dictionary<string, int>? Writes;
    internal int WriteLimit;
    internal void Assign(string name, string value)
    {
        var writes = Writes ?? throw new InvalidOperationException("Assign configuration values inside an author rule.");
        if (value is not ("n" or "m" or "y"))
            throw new InvalidOperationException($"A configuration rule can only require a bool or tristate value for {name}.");
        int rank = Math.Min(WriteLimit, Rank(value));
        if (rank > writes.GetValueOrDefault(name))
            writes[name] = rank;
    }
    public string Symbol(string name) => Resolve(name);
    public RuleValue this[string name] => new(Symbol(name));
    public RuleValue Literal(string text) => new(text);
    internal static int Rank(string text) => text switch { "y" => 2, "m" => 1, _ => 0 };
    internal static string Tri(int value) => value switch { 2 => "y", 1 => "m", _ => "n" };
    public string And(string a, string b) => Tri(Math.Min(Rank(a), Rank(b)));
    public string Or(string a, string b) => Tri(Math.Max(Rank(a), Rank(b)));
    public string Not(string a) => Tri(2 - Rank(a));
    public string Eq(string a, string b) => Compare(a, b) == 0 ? "y" : "n";
    public string Ne(string a, string b) => Compare(a, b) != 0 ? "y" : "n";
    public string Lt(string a, string b) => Compare(a, b) < 0 ? "y" : "n";
    public string Le(string a, string b) => Compare(a, b) <= 0 ? "y" : "n";
    public string Gt(string a, string b) => Compare(a, b) > 0 ? "y" : "n";
    public string Ge(string a, string b) => Compare(a, b) >= 0 ? "y" : "n";
    internal static bool Numeric(string text, out BigInteger value) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && text.Length > 2
        ? BigInteger.TryParse("0" + text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
        : BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    internal static int Compare(string a, string b) =>
        Numeric(a, out var left) && Numeric(b, out var right) ? left.CompareTo(right) : string.CompareOrdinal(a, b);
}

internal sealed record Statement(int Line, string Keyword, string? Text, Rule? Value = null, Rule? Condition = null, Rule? Upper = null, int CsLine = 0,
    Action<IMenu>? Module = null, ConfigMount? Slot = null, bool Required = false, Action? Effect = null,
    Action<IItem>? BindItem = null, string? ChoiceKey = null, Func<string>? CandidateSymbol = null, Func<string>? OptionOwner = null, DeclarationBinding? AuthorState = null);

internal sealed class SidecarBuilder() : MenuScope(new Declaration())
{
    internal IEnumerable<Statement> Statements => Definition.Rows();
}
