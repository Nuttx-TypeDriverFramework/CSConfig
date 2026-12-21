namespace CSConfig.Runtime;

// Values governed by imported configuration rules still participate in this session's read tracking and events.
public sealed class BoundItem : Item
{
    internal BoundItem(MenuSession session, MenuNode node) : base(session, node) { }
    public string Value => (string)Session.Read(Node).Value!;
}

internal sealed partial class SessionScope
{
    internal BoundItem Bind(string key, string label, FieldKind kind)
    {
        var node = Register(key, label, kind);
        node.State = new("", new Field(node.Key, label, path, kind, "", null, []));
        return new(session, node);
    }
}

public sealed partial class MenuSession
{
    public event EventHandler? Changed;
    public IReadOnlyList<string> RestoreWarnings { get; internal set; } = [];
    internal void InitializeGraph(Action initialize)
    {
        declaring = true;
        try { initialize(); } finally { declaring = false; }
    }
    internal void Committed() => Changed?.Invoke(this, EventArgs.Empty);
    internal Action<string, string>? HostedEdit;
    internal Action<string>? HostedSave, HostedLoad, HostedExport;
    internal Action<Action>? HostedChange;
    internal bool Editing => batch != null;
    internal void ChangeItem(Action change)
    {
        if (HostedChange != null) HostedChange(change); else Transaction(change);
    }
    internal MenuNode NodeFor(string key) => nodes[key];
    public IItem? FindItem(string key) => nodes.GetValueOrDefault(key)?.Item;

    internal void RefreshMenu(SessionMenu item, bool visible, bool active, string? selected)
    {
        var node = item.Node;
        if (node.Visible == visible && node.Active == active && Equals(node.State.Value, selected)) return;
        RememberItem(node);
        var old = (node.Visible, node.Active, node.State, node.TopMenu);
        batch.Undo.Push(() =>
        {
            (node.Visible, node.Active, node.State, node.TopMenu) = old;
            if (node.TopMenu != null) menus[node.Key] = node.TopMenu;
        });
        node.Visible = visible;
        node.Active = active;
        node.State = new(selected, node.Field);
        batch.MenuStates.Add(node.Key);
        foreach (var consumer in node.Consumers) Invalidate(consumer);
        if (node.TopMenu is { } top)
        {
            batch.TopVisibility.TryAdd(node.Key, top.IsVisible);
            menus[node.Key] = node.TopMenu = top with { IsVisible = visible, IsActive = active };
        }
    }

    internal void RefreshChoice(SessionMenu item, string label, IReadOnlyList<Option> options, string? selected, bool visible, bool active, bool choiceLocked = false)
    {
        var node = item.Node;
        var field = node.Field;
        bool readOnly = item.IsReadOnly || choiceLocked || !visible || options.Count == 0;
        if (field != null && field.SelectedKey == selected && field.IsVisible == visible && field.IsActive == active && field.IsReadOnly == readOnly && field.Options.SequenceEqual(options)) return;
        RememberItem(node);
        var old = node.State;
        batch.Undo.Push(() => node.State = old);
        batch.Before.TryAdd(node.Key, field);
        if (field == null) { FieldCount++; batch.Undo.Push(() => FieldCount--); }
        node.State = new(selected, new Field(node.Key, label, [], FieldKind.Choice,
            options.FirstOrDefault(o => o.Key == selected)?.Label ?? "", selected, options, visible) { IsActive = active, IsReadOnly = readOnly });
        foreach (var consumer in node.Consumers) Invalidate(consumer);
    }

    internal void Refresh(BoundItem item, string raw, bool visible, bool active, bool locked, string? user, IReadOnlyList<string> required)
    {
        var node = item.Node;
        var field = node.Field!;
        if (field.DisplayValue == raw && field.IsVisible == visible && field.IsActive == active &&
            field.IsReadOnly == locked && field.UserValue == user && field.RequiredBy.SequenceEqual(required)) return;
        RememberItem(node);
        var old = node.State;
        var flags = (node.Visible, node.Active, node.ReadOnly);
        batch.Undo.Push(() => { node.State = old; (node.Visible, node.Active, node.ReadOnly) = flags; });
        (node.Visible, node.Active, node.ReadOnly) = (visible, active, locked);
        batch.Before.TryAdd(node.Key, field);
        node.State = new(raw, field with { DisplayValue = raw, IsVisible = visible, IsActive = active,
            IsReadOnly = locked, UserValue = user, RequestedValue = user, RequiredBy = required });
        batch.ChangedValues.Add(node);
        foreach (var consumer in node.Consumers) Invalidate(consumer);
    }
}
