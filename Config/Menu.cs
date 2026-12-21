using System.Runtime.CompilerServices;

namespace CSConfig.Runtime;

public interface IMenu
{
    void Title(string text, [CallerLineNumber] int line = 0);
    void Include<T>([CallerLineNumber] int line = 0);
    void Include(Action<IMenu> module, [CallerLineNumber] int line = 0);
    void Mount(ConfigMount slot, bool required = false, [CallerLineNumber] int line = 0);
    void Menu(string title, Action<IMenu> body, [CallerLineNumber] int line = 0);
    Choice<T> Choice<T>(Action<Choice<T>> body, [CallerLineNumber] int line = 0) where T : notnull;
    Choice<T> Choice<T>(string? name, Action<Choice<T>> body, bool typeSpecified = true, [CallerLineNumber] int line = 0) where T : notnull;
    Comment Comment(string text, [CallerLineNumber] int line = 0);
    Config<T> Config<T>(string name, bool isMenu = false, bool typeSpecified = true, [CallerLineNumber] int line = 0) where T : notnull;
    Config<T> Config<T>(string name, string prompt, T defaultValue, [CallerLineNumber] int line = 0) where T : notnull;
    Computed<T> Computed<T>(string name, string prompt, Func<T> calculate, Expression? when = null,
        [CallerLineNumber] int line = 0) where T : notnull;
    void VisibleWhen(Expression condition, [CallerArgumentExpression(nameof(condition))] string? description = null, [CallerLineNumber] int line = 0);
    void Require(Func<bool> condition, string message, [CallerLineNumber] int line = 0);
}

public class MenuScope : IMenu
{
    internal Declaration Definition { get; private set; }
    internal MenuScope(Declaration definition) => Definition = definition;
    internal Declaration Child(string kind, string? text, int line, string? end = null, Rule? when = null)
    {
        var declaration = new Declaration
        {
            Start = new(line, kind, text, Condition: when),
            End = end
        };
        Definition.Children.Add(declaration);
        return declaration;
    }

    public void Title(string text, [CallerLineNumber] int line = 0) => Child("mainmenu", text, line);
    public void Include<T>([CallerLineNumber] int line = 0) => Include(MenuFactory<T>.Define, line);
    public void Include(Action<IMenu> module, [CallerLineNumber] int line = 0) =>
        Definition.Children.Add(new Declaration { Start = new(line, "include", null, Module: module) });
    public void Mount(ConfigMount slot, bool required = false, [CallerLineNumber] int line = 0) =>
        Definition.Children.Add(new Declaration { Start = new(line, "mount", null, Slot: slot, Required: required) });
    public void Menu(string title, Action<IMenu> body, [CallerLineNumber] int line = 0) =>
        body(new MenuScope(Child("menu", title, line, "endmenu")));
    internal void Branch(Expression condition, Action body, int line, string? description, Func<string>? optionOwner = null)
    {
        var prior = Definition;
        Definition = Child("if", description, line, "endif", condition.Bind());
        if (optionOwner != null) Definition.Start = Definition.Start! with { OptionOwner = optionOwner };
        try { body(); }
        finally { Definition = prior; }
    }
    public Choice<T> Choice<T>(Action<Choice<T>> body, [CallerLineNumber] int line = 0) where T : notnull => Choice(null, body, line: line);
    public Choice<T> Choice<T>(string? name, Action<Choice<T>> body, bool typeSpecified = true, [CallerLineNumber] int line = 0) where T : notnull
    {
        var choice = new Choice<T>(Child("choice", name, line, "endchoice"));
        if (typeSpecified) choice.Definition.Properties.Add(new(line, typeof(T).IsEnum && typeof(T) != typeof(Tristate) ? "bool" : global::CSConfig.Runtime.Config<T>.Kind, null));
        body(choice);
        return choice;
    }
    public Comment Comment(string text, [CallerLineNumber] int line = 0) =>
        new(Child("comment", text, line));
    public Config<T> Config<T>(string name, bool isMenu = false, bool typeSpecified = true, [CallerLineNumber] int line = 0) where T : notnull
    {
        var node = new Config<T>(name, Child(isMenu ? "menuconfig" : "config", name, line));
        if (typeSpecified) node.Definition.Properties.Add(new(line, global::CSConfig.Runtime.Config<T>.Kind, null));
        return node;
    }
    public Config<T> Config<T>(string name, string prompt, T defaultValue, [CallerLineNumber] int line = 0) where T : notnull =>
        Config<T>(name, line: line).Prompt(prompt, line: line).Default(defaultValue, line: line);

    public Computed<T> Computed<T>(string name, string prompt, Func<T> calculate, Expression? when = null,
        [CallerLineNumber] int line = 0) where T : notnull
    {
        var node = Config<T>(name, line: line).Prompt(prompt, line: line);
        if (when != null) node.Property(line, "depends", when: when.Bind());
        node.Property(line, "computed", value: c => global::CSConfig.Runtime.Config<T>.Format(calculate()));
        return new Computed<T>(node);
    }
    public void VisibleWhen(Expression condition, [CallerArgumentExpression(nameof(condition))] string? description = null, [CallerLineNumber] int line = 0)
        => Definition.Properties.Add(new(line, "visible", description, Condition: condition.Bind()));
    public void Require(Func<bool> condition, string message, [CallerLineNumber] int line = 0)
        => Definition.Properties.Add(new(line, "require", message, Condition: c => condition() ? "y" : "n"));
}

internal sealed class UnselectedChoiceException(string message) : InvalidOperationException(message);

public sealed class Choice<T> : MenuScope, IObjectMember where T : notnull
{
    private readonly DeclarationBinding binding;
    readonly T? initial;
    readonly bool hasInitial;
    bool standalone;
    public Choice(string label, T defaultValue, [CallerLineNumber] int line = 0)
        : this(new Declaration { Start = new(line, "choice", null), End = "endchoice" })
    {
        if (!IsEnumChoice) throw new ArgumentException("Object choices need an enum.");
        global::CSConfig.Runtime.Menu.HasStandaloneMembers = true;
        standalone = true;
        initial = defaultValue;
        hasInitial = true;
        Definition.Properties.Add(new(line, "bool", null));
        Prompt(label, line: line);
        Default(defaultValue, line: line);
    }
    Declaration? IObjectMember.Attach(string property)
    {
        if (!standalone) return null;
        standalone = false;
        var key = global::CSConfig.Runtime.Menu.SymbolName(property);
        Definition.Start = Definition.Start! with { Text = key, ChoiceKey = key };
        foreach (var option in Enum.GetValues(typeof(T)).Cast<T>())
            Option(option, key + "_" + global::CSConfig.Runtime.Menu.SymbolName(option.ToString()!), option.ToString()!, Definition.Start.Line);
        return Definition;
    }
    internal Choice(Declaration declaration) : base(declaration)
    {
        if (!typeof(T).IsEnum && typeof(T) != typeof(bool))
            throw new ArgumentException("A choice needs an enum value or bool/tristate members.");
        binding = new(declaration, this);
        if (IsEnumChoice) declaration.Start = declaration.Start! with { ChoiceKey = declaration.Start.Text ?? "" };
    }
    static bool IsEnumChoice => typeof(T).IsEnum && typeof(T) != typeof(Tristate);
    readonly Dictionary<T, string> symbols = [];
    readonly Dictionary<string, T> members = new(StringComparer.Ordinal);

    public bool HasValue => SelectedKey != null;
    public T Value
    {
        get => !binding.IsBound && hasInitial && RuleContext.Active == null ? initial! : SelectedKey is { } key && members.TryGetValue(key, out var value) ? value :
            throw new UnselectedChoiceException($"The {typeof(T).Name} choice has no selected value.");
        set
        {
            var menu = (SessionMenu)binding.Item;
            menu.Session.Edit(menu.Node.Key, SymbolFor(value));
        }
    }
    public bool Is(T value) => IsSelected(SymbolFor(value));
    public string SymbolFor(T value) => symbols.TryGetValue(value, out var name) ? name :
        throw new InvalidDataException($"Unknown option {value} in {typeof(T).Name}.");

    public ChoiceOption Option(T value, string symbol, [CallerLineNumber] int line = 0)
    {
        if (!IsEnumChoice) throw new InvalidOperationException("Named options require an enum choice.");
        if (symbols.TryGetValue(value, out var previous) && previous != symbol ||
            members.TryGetValue(symbol, out var member) && !EqualityComparer<T>.Default.Equals(member, value))
            throw new InvalidDataException($"Conflicting option {value} or symbol {symbol} in {typeof(T).Name}.");
        symbols[value] = symbol;
        members[symbol] = value;
        var declaration = Child("candidate", symbol, line);
        declaration.Properties.Add(new(line, "bool", null));
        return new ChoiceOption(symbol, declaration);
    }
    public ChoiceOption Option(T value, string symbol, string label, [CallerLineNumber] int line = 0) =>
        Option(value, symbol, line).Prompt(label, line: line);
    public void Default(T value, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Definition.Properties.Add(new(line, "default", null, Condition: when.Bind(), CandidateSymbol: () => SymbolFor(value)));
    public bool IsVisible { get => binding.IsVisible; set => binding.IsVisible = value; }
    public bool IsActive { get => binding.IsActive; set => binding.IsActive = value; }
    public bool IsReadOnly { get => binding.IsReadOnly; set => binding.IsReadOnly = value; }
    public event EventHandler? Changed { add => binding.Changed += value; remove => binding.Changed -= value; }
    public string? SelectedKey
    {
        get
        {
            var menu = (SessionMenu)binding.Item;
            return (string?)menu.Session.Read(menu.Node).Value;
        }
    }
    public void Prompt(string text, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Definition.Properties.Add(new(line, "prompt", text, Condition: when.Bind()));
    public void Help(string text, [CallerLineNumber] int line = 0) => Definition.Properties.Add(new(line, "help", text));
    public void Optional([CallerLineNumber] int line = 0) => Definition.Properties.Add(new(line, "optional", null));
    public void DefaultMember(string name, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Definition.Properties.Add(new(line, "default", name, c => c.Symbol(name), when.Bind()));
    public void DefaultMember(Config<T> member, Expression? when = null, [CallerLineNumber] int line = 0) => DefaultMember(member.Name, when, line);
    public void DefaultMember(ISymbol member, Expression? when = null, [CallerLineNumber] int line = 0) => DefaultMember(member.Name, when, line);
    public bool IsSelected(string member) => RuleContext.Active is { } rule ? rule.Symbol(member) == "y" : SelectedKey == member;
    public Config<T> Member(string name, string prompt, [CallerLineNumber] int line = 0) =>
        Config<T>(name, line: line).Prompt(prompt, line: line);
}

public sealed class ChoiceOption : SettingProperties<ChoiceOption>, ISymbol
{
    internal ChoiceOption(string symbol, Declaration declaration) : base(declaration) => Name = symbol;
    public string Name { get; }
    public ChoiceOption Default(Expression value, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Property(line, "default", value: value.Bind(), when: when.Bind());
    public ChoiceOption Default(bool value, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Default(() => value ? "y" : "n", when, line);
    public ChoiceOption Imply(ISymbol target, Expression? when = null, [CallerLineNumber] int line = 0) =>
        Property(line, "imply", target.Name, when: when.Bind());
    public ChoiceOption Content(Action<IMenu> children, [CallerLineNumber] int line = 0)
    {
        var scope = new MenuScope(Definition);
        scope.Branch(() => RuleContext.Current.Symbol(Name) == "y", () => children(scope), line, Name, () => Name);
        return this;
    }
}
