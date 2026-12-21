namespace CSConfig.Runtime;

public interface IItem
{
    event EventHandler? Changed;
    bool IsVisible { get; set; }
    bool IsActive { get; set; }
    bool IsReadOnly { get; set; }
}

public static class ItemDocumentation
{
    public static T WithHelp<T>(this T item, string help) where T : Item
    {
        item.Help = help;
        return item;
    }
}

public abstract class Item : IItem
{
    public string Help { get; set; } = "";
    internal readonly MenuSession Session;
    internal readonly MenuNode Node;
    internal List<ItemSubscription>? Subscribers;
    internal Item(MenuSession session, MenuNode node)
    {
        Session = session;
        Node = node;
        node.Item = this;
    }

    public bool IsVisible
    {
        get => Node.Visible;
        set => Session.SetFlag(Node, ItemFlag.Visible, value);
    }

    public bool IsActive
    {
        get => Session.Active(Node);
        set => Session.SetFlag(Node, ItemFlag.Active, value);
    }
    public bool IsReadOnly
    {
        get => Session.ReadOnly(Node);
        set => Session.SetFlag(Node, ItemFlag.ReadOnly, value);
    }

    public event EventHandler? Changed
    {
        add { if (value != null) Session.Subscribe(this, value); }
        remove { if (value != null) Session.Unsubscribe(this, value); }
    }
}

public sealed class SessionMenu : Item
{
    internal SessionMenu(MenuSession session, MenuNode node) : base(session, node) { }
}

internal sealed record ItemSnapshot(NodeState State, bool Visible, bool Active, bool ReadOnly, string[]? Members);

internal sealed class ItemSubscription(Item source, EventHandler handler, MenuNode? owner, object sender)
{
    internal readonly EventHandler Handler = handler;
    internal readonly object Sender = sender;
    internal void Attach()
    {
        (source.Subscribers ??= []).Add(this);
        if (owner != null) (owner.OwnedHandlers ??= []).Add(this);
    }

    internal void Detach()
    {
        source.Subscribers!.Remove(this);
        owner?.OwnedHandlers?.Remove(this);
    }
}

public sealed partial class MenuSession
{
    private MenuNode? scope;
    public MenuInfo? FindMenu(string key) => menus.GetValueOrDefault(key);

    internal void InScope(MenuNode owner, Action define)
    {
        var before = scope;
        scope = owner;
        try { define(); } finally { scope = before; }
    }

    internal void Subscribe(Item source, EventHandler handler, object? sender = null)
    {
        var subscription = new ItemSubscription(source, handler, scope, sender ?? source);
        subscription.Attach();
        batch?.Undo.Push(subscription.Detach);
    }

    internal void Unsubscribe(Item source, EventHandler handler)
    {
        if (source.Subscribers?.FindLast(subscription => subscription.Handler == handler) is not { } subscription) return;
        subscription.Detach();
        batch?.Undo.Push(subscription.Attach);
    }

    private static bool Visible(MenuNode node)
    {
        for (MenuNode? current = node; current != null; current = current.Owner)
            if (!current.Visible) return false;
        return true;
    }

    private static IEnumerable<string> DirectMembers(MenuNode parent)
    {
        foreach (var child in parent.Children)
        {
            if (child.Item != null || child.Kind != null) yield return child.Key;
            else foreach (var nested in DirectMembers(child)) yield return nested;
        }
    }

    private void RememberItem(MenuNode node)
    {
        if (declaring || node.Item?.Subscribers is not { Count: > 0 } || batch.ItemEvents.ContainsKey(node)) return;
        batch.ItemEvents.Add(node, new(node.State, node.Visible, Active(node), ReadOnly(node), node.Item is SessionMenu ? DirectMembers(node).ToArray() : null));
        batch.EventPaths[node] = currentEvent;
        batch.EventOrder.Enqueue(node);
    }

    private void RememberParent(MenuNode node)
    {
        for (var parent = node.Owner; parent != null; parent = parent.Owner)
            if (parent.Item is SessionMenu) { RememberItem(parent); return; }
    }

    private const int MaxTotalItemEventsPerTransaction = 512;

    private void NotifyItems()
    {
        while (batch.EventOrder.TryDequeue(out var node))
        {
            var before = batch.ItemEvents[node];
            batch.ItemEvents.Remove(node);
            if (!node.Attached || node.Item?.Subscribers is not { Count: > 0 } handlers) continue;
            var previousField = before.State.Field;
            if (previousField != null && node.Field != null && previousField.IsVisible != node.Field.IsVisible)
                previousField = previousField with { IsVisible = node.Field.IsVisible };
            if (before.Visible == node.Visible && before.Active == Active(node) && before.ReadOnly == ReadOnly(node) && before.State.SameValue(node.State) &&
                Same(previousField, node.Field) &&
                (before.Members == null || before.Members.SequenceEqual(DirectMembers(node)))) continue;
            if (++batch.TotalItemEvents > MaxTotalItemEventsPerTransaction)
                throw new ConfigCycleException($"检测到配置联动死循环（单次事务事件级联超过 {MaxTotalItemEventsPerTransaction} 次未收敛）：{DescribeNode(node)}");
            var previous = currentEvent;
            currentEvent = FollowEvent(node, batch.EventPaths.GetValueOrDefault(node));
            try
            {
                foreach (var subscription in handlers.ToArray()) subscription.Handler(subscription.Sender, EventArgs.Empty);
                while (batch.Work.TryDequeue(out var pending)) Ensure(pending);
            }
            finally { currentEvent = previous; }
        }
    }
}
