using System.Globalization;

namespace CSConfig.Runtime;

public enum Tristate { No, Module, Yes }
public readonly record struct Hex(ulong Value);

/// <summary>A configuration expression operand. Logical operations retain the module state.</summary>
public readonly struct RuleValue
{
    private readonly string text;
    public static RuleValue From(string value) => new(value);
    public static implicit operator RuleValue(string value) => new(value);
    public static implicit operator RuleValue(bool value) => Truth(value);
    public static implicit operator RuleValue(int value) => new(value.ToString(CultureInfo.InvariantCulture));
    public static bool operator true(RuleValue value) => RuleContext.Rank(value.text) == 2;
    public static bool operator false(RuleValue value) => RuleContext.Rank(value.text) == 0;
    public RuleValue(string text) => this.text = text;
    public override string ToString() => text;
    public static implicit operator string(RuleValue value) => value.text;
    public static RuleValue operator !(RuleValue a) => new(RuleContext.Tri(2 - RuleContext.Rank(a.text)));
    public static RuleValue operator &(RuleValue a, RuleValue b) => new(RuleContext.Tri(Math.Min(RuleContext.Rank(a.text), RuleContext.Rank(b.text))));
    public static RuleValue operator |(RuleValue a, RuleValue b) => new(RuleContext.Tri(Math.Max(RuleContext.Rank(a.text), RuleContext.Rank(b.text))));
    public static RuleValue Truth(bool value) => new(value ? "y" : "n");
    public static RuleValue operator ==(RuleValue a, RuleValue b) => Truth(RuleContext.Compare(a.text, b.text) == 0);
    public static RuleValue operator !=(RuleValue a, RuleValue b) => Truth(RuleContext.Compare(a.text, b.text) != 0);
    public static RuleValue operator <(RuleValue a, RuleValue b) => Truth(RuleContext.Compare(a.text, b.text) < 0);
    public static RuleValue operator <=(RuleValue a, RuleValue b) => Truth(RuleContext.Compare(a.text, b.text) <= 0);
    public static RuleValue operator >(RuleValue a, RuleValue b) => Truth(RuleContext.Compare(a.text, b.text) > 0);
    public static RuleValue operator >=(RuleValue a, RuleValue b) => Truth(RuleContext.Compare(a.text, b.text) >= 0);
    public override bool Equals(object? obj) => obj is RuleValue other && RuleContext.Compare(text, other.text) == 0;
    public override int GetHashCode() => RuleContext.Numeric(text, out var val) ? val.GetHashCode() : text.GetHashCode();
}
