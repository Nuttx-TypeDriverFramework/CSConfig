using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace CSConfig.Runtime;

public enum ConfigMount
{
    Applications, ExternalKernel, ExternalApplications, Architecture, Board, BoardApplications,
    PlatformDrivers, PlatformAudio, PlatformSensors
}

public sealed record ConfigModule(string Source, Action<IMenu> Define);

internal interface IObjectMember
{
    Declaration? Attach(string property);
}

public abstract class Menu : MenuScope, IObjectMember
{
    internal static volatile bool HasStandaloneMembers;
    bool attached;
    readonly DeclarationBinding? binding;
    protected Menu(string? title = null, [CallerLineNumber] int line = 0) : base(new Declaration())
    {
        if (title == null) return;
        Definition.Start = new(line, "menu", title);
        Definition.End = "endmenu";
        binding = new(Definition, this);
    }
    public bool IsVisible
    {
        get => binding?.IsVisible ?? true;
        set => (binding ?? throw new InvalidOperationException("A transparent module has no menu node.")).IsVisible = value;
    }
    public bool IsActive
    {
        get => binding?.IsActive ?? true;
        set => (binding ?? throw new InvalidOperationException("A transparent module has no menu node.")).IsActive = value;
    }
    public bool IsReadOnly
    {
        get => binding?.IsReadOnly ?? false;
        set => (binding ?? throw new InvalidOperationException("A transparent module has no menu node.")).IsReadOnly = value;
    }
    public event EventHandler? Changed
    {
        add { if (binding != null) binding.Changed += value; }
        remove { if (binding != null) binding.Changed -= value; }
    }
    internal static string SymbolName(string name) => JsonNamingPolicy.SnakeCaseUpper.ConvertName(name);

    public T Add<T>(T child, [CallerLineNumber] int line = 0) where T : Menu
    {
        var nested = child.Attach();
        if (nested == null) throw new InvalidOperationException("A menu object can only be attached once.");
        if (nested.Start != null) nested.Start = nested.Start with { Line = line };
        Definition.Children.Add(nested);
        return child;
    }

    Declaration? IObjectMember.Attach(string property) => Attach();
    internal Declaration? Attach()
    {
        if (attached) return null;
        attached = true;
        bool checkSettings = HasStandaloneMembers;
        var children = new List<Declaration>();
        foreach (var property in GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var pt = property.PropertyType;
            if (!checkSettings && !typeof(Menu).IsAssignableFrom(pt)) continue;
            if (!typeof(IObjectMember).IsAssignableFrom(pt) || property.GetIndexParameters().Length != 0) continue;
            if (property.GetValue(this) is IObjectMember member && member.Attach(property.Name) is { } declaration)
                children.Add(declaration);
        }
        if (children.Count > 0)
            Definition.Children.InsertRange(0, children);
        return Definition;
    }
}

public static class MenuFactory<T>
{
    private static readonly bool IsObject = typeof(Menu).IsAssignableFrom(typeof(T));
    private static readonly ConstructorInvoker? Constructor =
        typeof(T).GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, types: IsObject ? [] : [typeof(IMenu)], modifiers: null) is { } ctor ? ConstructorInvoker.Create(ctor) : null;

    public static void Define(IMenu menu)
    {
        if (Constructor == null) throw new InvalidDataException($"{typeof(T).FullName} needs " +
            (IsObject ? "a parameterless menu constructor." : "an (IMenu) constructor."));
        if (IsObject)
            ((MenuScope)menu).Definition.Children.Add(((Menu)Constructor.Invoke()).Attach()!);
        else Constructor.Invoke(menu);
    }
}
