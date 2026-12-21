using System.Globalization;
using System.Runtime.CompilerServices;

namespace CSConfig.Runtime;

internal sealed class DeclarationBinding
{
    private IItem? item;
    private List<EventHandler>? pending;
    internal IItem Item => item ??
        throw new InvalidOperationException("The declaration has not been bound to a menu session.");

    internal bool IsBound => item != null;
    readonly object owner;
    internal bool Visible = true, Active = true, Locked;
    internal Action<Action, Action>? Change;
    internal bool IsVisible
    {
        get => item?.IsVisible ?? Visible;
        set { if (Visible != value) Set(() => Visible = value, () => Visible = !value); }
    }
    internal bool IsActive
    {
        get => item?.IsActive ?? Active;
        set { if (Active != value) Set(() => Active = value, () => Active = !value); }
    }
    internal bool IsReadOnly
    {
        get => item?.IsReadOnly ?? Locked;
        set { if (Locked != value) Set(() => Locked = value, () => Locked = !value); }
    }
    void Set(Action apply, Action undo)
    {
        if (Change != null) Change(apply, undo);
        else apply();
    }
    internal DeclarationBinding(Declaration declaration, object owner)
    {
        this.owner = owner;
        declaration.Start = declaration.Start! with { BindItem = Bind, AuthorState = this };
    }
    void Subscribe(IItem source, EventHandler handler)
    {
        var handle = (Item)source;
        handle.Session.Subscribe(handle, handler, owner);
    }

    private void Bind(IItem source)
    {
        item = source;
        if (pending == null) return;
        foreach (var handler in pending) Subscribe(source, handler);
        pending = null;
    }

    internal event EventHandler? Changed
    {
        add
        {
            if (value == null) return;
            if (item != null) Subscribe(item, value);
            else (pending ??= []).Add(value);
        }
        remove
        {
            if (value == null) return;
            if (item != null) item.Changed -= value;
            else if (pending != null)
            {
                int index = pending.LastIndexOf(value);
                if (index >= 0) pending.RemoveAt(index);
            }
        }
    }
}

internal sealed class Declaration
{
    internal Statement? Start;
    internal string? End;
    internal List<Statement> Properties { get; } = [];
    internal List<Declaration> Children { get; } = [];

    internal IEnumerable<Statement> Rows()
    {
        if (Start != null) yield return Start;
        foreach (var property in Properties) yield return property;
        foreach (var child in Children)
            foreach (var row in child.Rows()) yield return row;
        if (End != null) yield return new(Start!.Line, End, null);
    }
}

public abstract class SettingProperties<TSelf> where TSelf : SettingProperties<TSelf>
{
    internal readonly Declaration Definition;
    internal SettingProperties(Declaration definition) => Definition = definition;
    internal TSelf Property(int line, string key, string? text = null, Rule? value = null, Rule? when = null, Rule? upper = null)
    {
        Definition.Properties.Add(new(line, key, text, value, when, upper));
        return (TSelf)this;
    }
    public TSelf Prompt(string text, Expression? when = null, [CallerLineNumber] int line = 0) => Property(line, "prompt", text, when: when.Bind());
    public TSelf Help(string text, [CallerLineNumber] int line = 0) => Property(line, "help", text);
    public TSelf VisibleWhen(Expression condition, [CallerArgumentExpression(nameof(condition))] string? description = null, [CallerLineNumber] int line = 0)
        => Property(line, "visible", description, when: condition.Bind());
}

public class Config<T> : SettingProperties<Config<T>>, ISymbol, IObjectMember where T : notnull
{
    private readonly DeclarationBinding binding;
    bool standalone;
    readonly T? initial;
    public Config(string label, T defaultValue, [CallerLineNumber] int line = 0)
        : this("", new Declaration { Start = new(line, "config", null) })
    {
        Menu.HasStandaloneMembers = true;
        initial = defaultValue;
        standalone = true;
        Definition.Properties.Add(new(line, Kind, null));
        Prompt(label, line: line);
        Default(defaultValue, line: line);
    }
    Declaration? IObjectMember.Attach(string property)
    {
        if (!standalone) return null;
        standalone = false;
        Name = Menu.SymbolName(property);
        Definition.Start = Definition.Start! with { Text = Name };
        return Definition;
    }
    internal Config(string name, Declaration declaration) : base(declaration)
    {
        Name = name;
        binding = new(declaration, this);
    }
    public bool IsVisible { get => binding.IsVisible; set => binding.IsVisible = value; }
    public bool IsActive { get => binding.IsActive; set => binding.IsActive = value; }
    public bool IsReadOnly { get => binding.IsReadOnly; set => binding.IsReadOnly = value; }
    public event EventHandler? Changed { add => binding.Changed += value; remove => binding.Changed -= value; }
    public string Name { get; private set; }
    internal static string Kind => typeof(T) == typeof(bool) ? "bool" : typeof(T) == typeof(int) ? "int" :
        typeof(T) == typeof(string) ? "string" : typeof(T) == typeof(Hex) ? "hex" :
        typeof(T) == typeof(Tristate) ? "tristate" : throw new NotSupportedException($"Unsupported setting type {typeof(T)}");
    internal static string Format(T value) => value switch
    {
        bool b => b ? "y" : "n",
        int number => number.ToString(CultureInfo.InvariantCulture),
        Hex hex => $"0x{hex.Value:X}",
        Tristate tr => RuleContext.Tri((int)tr),
        string text => text,
        _ => throw new NotSupportedException(typeof(T).Name)
    };
    public T Value
    {
        get => !binding.IsBound && Name.Length == 0 && RuleContext.Active == null ? initial! : Parse(RuleContext.Active is { } rule ? rule.Symbol(Name) : ((BoundItem)binding.Item).Value);
        set
        {
            string raw = Format(value);
            if (RuleContext.Active is { } rule) rule.Assign(Name, raw);
            else
            {
                var item = (BoundItem)binding.Item;
                item.Session.Edit(item.Node.Key, raw);
            }
        }
    }
    internal static T Parse(string raw)
    {
        object result = Kind switch
        {
            "bool" => raw == "y",
            "int" => raw == "" ? 0 : int.Parse(raw, CultureInfo.InvariantCulture),
            "hex" => new Hex(raw == "" ? 0 : Convert.ToUInt64(raw, 16)),
            "tristate" => (Tristate)RuleContext.Rank(raw),
            _ => raw
        };
        return (T)result;
    }
    public Config<T> Default(Expression value, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Property(line, "default", value: value.Bind(), when: when.Bind());
    public Config<T> Default(T value, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Default(() => Format(value), when, line);
    public Config<T> DefaultFrom(Func<T> value, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Default(() => Format(value()), when, line);
    public Config<T> Imply(string target, Expression? when = null, [CallerLineNumber] int line = 0) => Property(line, "imply", target, when: when.Bind());
    public Config<T> Imply(ISymbol target, Expression? when = null, [CallerLineNumber] int line = 0) => Imply(target.Name, when, line);
    public Config<T> Range(Expression lower, Expression upper, Expression? when = null, [CallerLineNumber] int line = 0)
        => Property(line, "range", value: lower.Bind(), when: when.Bind(), upper: upper.Bind());
    public Config<T> Range(T lower, T upper, Expression? when = null, [CallerLineNumber] int line = 0)
        => Range(() => Format(lower), () => Format(upper), when, line);
    public Config<T> Environment(string name, [CallerLineNumber] int line = 0) => Property(line, "option", $"env=\"{name}\"");
    public Config<T> ModuleSupport([CallerLineNumber] int line = 0) => Property(line, "modules");
}

public sealed class Computed<T> where T : notnull
{
    private readonly Config<T> reference;
    internal Computed(Config<T> reference) => this.reference = reference;
    public string Name => reference.Name;
    public T Value => reference.Value;
    public bool IsVisible => reference.IsVisible;
    public bool IsActive => reference.IsActive;
    public bool IsReadOnly => reference.IsReadOnly;
    public event EventHandler? Changed { add => reference.Changed += value; remove => reference.Changed -= value; }
}

public sealed class Comment : SettingProperties<Comment>
{
    internal Comment(Declaration declaration) : base(declaration) { }
}
