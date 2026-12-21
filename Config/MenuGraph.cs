namespace CSConfig.Runtime;

internal readonly record struct NodeState(object? Value, Field? Field, IReadOnlyList<object>? Candidates = null)
{
    internal bool SameValue(NodeState other) => Equals(Value, other.Value) &&
        (ReferenceEquals(Candidates, other.Candidates) || Candidates != null && other.Candidates != null && Candidates.SequenceEqual(other.Candidates));
}

internal sealed class MenuNode(string key, string top, MenuNode? owner, FieldKind? kind)
{
    internal string Key { get; } = key;
    internal string? Label;
    internal string? DiagnosticToken;
    internal bool IsFloorRule;
    internal string SourceFile = "";
    internal int SourceLine;
    internal string Top { get; } = top;
    internal MenuNode? Owner { get; } = owner;
    internal FieldKind? Kind { get; } = kind;
    internal MenuInfo? TopMenu;
    internal RuleCell? Rule;
    internal NodeState State;
    internal Field? Field => State.Field;
    internal readonly List<MenuNode> Children = [];
    internal HashSet<MenuNode> Inputs = [];
    internal readonly HashSet<MenuNode> Consumers = [];
    internal bool Attached;
    internal Item? Item;
    internal bool Visible = true;
    internal bool Active = true;
    internal bool ReadOnly;
    internal List<ItemSubscription>? OwnedHandlers;
}

// Only touched nodes and edges enter the undo log. UI reads a delta after commit.
internal sealed class EditBatch
{
    internal readonly Stack<Action> Undo = [];
    internal readonly HashSet<MenuNode> Pending = [];
    internal readonly Queue<MenuNode> Work = [];
    internal readonly HashSet<MenuNode> Forced = [];
    internal readonly HashSet<MenuNode> ChangedValues = [];
    internal readonly Dictionary<MenuNode, int> RuleRuns = [];
    internal readonly List<MenuNode> TouchedRules = [];
    internal readonly HashSet<MenuNode> TouchedRuleSet = [];
    internal readonly Dictionary<MenuNode, MenuNode> LastTrigger = [];
    internal int TotalItemEvents;
    internal readonly Dictionary<string, Field?> Before = new(StringComparer.Ordinal);
    internal readonly List<string> Evaluated = [];
    internal readonly List<string> Warnings = [];
    internal readonly HashSet<string> MenuStates = [];
    internal readonly HashSet<string> Menus = new(StringComparer.Ordinal);
    internal readonly Dictionary<MenuNode, ItemSnapshot> ItemEvents = [];
    internal readonly Queue<MenuNode> EventOrder = [];
    internal readonly Dictionary<string, bool> TopVisibility = new(StringComparer.Ordinal);
    internal readonly Dictionary<MenuNode, EventTrail?> EventPaths = [];
}

public sealed partial class MenuSession
{
    private readonly Dictionary<string, MenuNode> nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MenuInfo> menus = new(StringComparer.Ordinal);
    private readonly List<MenuNode> roots = [];
    private HashSet<MenuNode>? reads;
    private EditBatch batch = null!;
    private bool declaring;
    internal bool Loading { get; private set; }

    public IReadOnlyList<MenuInfo> Menus => menus.Values.ToArray();
    public int FieldCount { get; private set; }
    public Field? Find(string key) => nodes.GetValueOrDefault(key)?.Field;
    public IReadOnlyList<Field> FieldsIn(string menuKey)
    {
        if (menuKey.Length == 0) return OrderedFields(roots.Where(n => n.Top.Length == 0), skipMenus: true).ToArray();
        return nodes.TryGetValue(menuKey, out var menu) && menu.TopMenu != null
            ? OrderedFields(menu.Children).ToArray() : [];
    }
    public IReadOnlyList<Field> Fields => OrderedFields(roots).ToArray();
    private static IEnumerable<Field> OrderedFields(IEnumerable<MenuNode> children, bool skipMenus = false)
    {
        foreach (var node in children)
        {
            if (skipMenus && node.TopMenu != null) continue;
            if (node.Field != null) yield return node.Field;
            foreach (var child in OrderedFields(node.Children, skipMenus)) yield return child;
        }
    }
    public UpdateInfo LastUpdate { get; private set; } = new(0, [], [], [], [], TimeSpan.Zero);

    private void Add(MenuNode node, int index = -1)
    {
        nodes.Add(node.Key, node);
        var siblings = node.Owner?.Children ?? roots;
        if (index < 0) siblings.Add(node); else siblings.Insert(index, node);
        if (node.TopMenu != null) menus.Add(node.Key, node.TopMenu);
        if (node.Kind != null) FieldCount++;
        foreach (var input in node.Inputs) input.Consumers.Add(node);
        node.Attached = true;
    }

    private void Remove(MenuNode node)
    {
        nodes.Remove(node.Key);
        (node.Owner?.Children ?? roots).Remove(node);
        if (node.TopMenu != null) menus.Remove(node.Key);
        if (node.Kind != null) FieldCount--;
        foreach (var input in node.Inputs) input.Consumers.Remove(node);
        node.Attached = false;
    }

    internal void Register(MenuNode node)
    {
        if (nodes.ContainsKey(node.Key)) throw new InvalidOperationException($"Duplicate declaration '{node.Key}'.");
        RememberParent(node);
        if (node.Kind != null) batch.Before.TryAdd(node.Key, null);
        if (node.TopMenu != null) batch.Menus.Add(node.Top);
        Add(node);
        batch.Undo.Push(() => Remove(node));
    }

    internal NodeState Read(MenuNode node)
    {
        if (batch != null) Ensure(node);
        if (!node.Attached) throw new InvalidOperationException($"Inactive declaration '{node.Key}'.");
        reads?.Add(node);
        return node.State;
    }

    private static bool Same(Field? left, Field? right) =>
        ReferenceEquals(left, right) || (left != null && right != null && left.Kind == right.Kind &&
        left.Label == right.Label && left.SelectedKey == right.SelectedKey && left.DisplayValue == right.DisplayValue && left.IsVisible == right.IsVisible &&
        left.IsActive == right.IsActive && left.IsReadOnly == right.IsReadOnly && left.RequiredBy.SequenceEqual(right.RequiredBy) &&
        left.Path.SequenceEqual(right.Path) && left.Options.SequenceEqual(right.Options));

    private static void Subscribe(MenuNode node, HashSet<MenuNode> inputs)
    {
        foreach (var old in node.Inputs) old.Consumers.Remove(node);
        node.Inputs = inputs;
        foreach (var input in inputs) input.Consumers.Add(node);
    }

    private void Invalidate(MenuNode node, MenuNode? cause = null)
    {
        if (node.Rule != null) { DirtyRule(node, cause); return; }
        if (batch.ChangedValues.Contains(node)) WakeRuleConsumers(node);
        foreach (var consumer in node.Consumers)
            if (consumer.Rule != null) DirtyRule(consumer, cause ?? node);
    }

    private void Ensure(MenuNode node)
    {
        if (node.Rule != null && batch.Pending.Remove(node) && node.Attached)
            RunRule(node);
    }

    internal void Transaction(Action action, bool loading = false, Action? settle = null, Action? validate = null)
    {
        if (batch != null) throw new InvalidOperationException("A configuration edit is already active.");
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        batch = new();
        Loading = loading;
        try
        {
            action();
            while (batch.Work.TryDequeue(out var pending)) Ensure(pending);
            VerifyAcyclicRules();
            NotifyItems();
            VerifyAcyclicRules();
            if (settle != null)
            {
                for (int pass = 0; ; pass++)
                {
                    settle();
                    if (batch.Work.Count == 0 && batch.EventOrder.Count == 0) break;
                    if (pass == 64)
                    {
                        var recent = batch.TouchedRules.TakeLast(6).Select(DescribeNode).Distinct(StringComparer.Ordinal);
                        throw new ConfigCycleException($"检测到配置联动死循环（规则未收敛）：{string.Join(" -> ", recent)}");
                    }
                    while (batch.Work.TryDequeue(out var next)) Ensure(next);
                    VerifyAcyclicRules();
                    NotifyItems();
                    VerifyAcyclicRules();
                }
            }
            validate?.Invoke();
            var changed = new List<string>();
            var removed = new List<string>();
            foreach (var (key, old) in batch.Before)
            {
                var current = Find(key);
                if (Same(old, current) && (old == null || current == null ||
                    (old.UserValue == current.UserValue && old.RequestedValue == current.RequestedValue && old.RequiredBy.SequenceEqual(current.RequiredBy)))) continue;
                if (current == null) removed.Add(key); else changed.Add(key);
                if (old == null || current == null || old.IsVisible != current.IsVisible || !old.Path.SequenceEqual(current.Path) || old.Kind != current.Kind)
                    batch.Menus.Add(key.Contains('/') ? key[..key.IndexOf('/')] : "");
            }
            Feedback = string.Join(Environment.NewLine, batch.Warnings);
            LastUpdate = new(LastUpdate.Sequence + 1, batch.Evaluated.AsReadOnly(), changed.AsReadOnly(),
                removed.AsReadOnly(), batch.Menus.ToArray(), System.Diagnostics.Stopwatch.GetElapsedTime(start))
                { MenuVisibilityChanged = batch.TopVisibility.Where(e => FindMenu(e.Key)?.IsVisible != e.Value).Select(e => e.Key).ToArray() };
        }
        catch
        {
            while (batch.Undo.TryPop(out var undo)) undo();
            throw;
        }
        finally { batch = null!; Loading = false; }
    }
}
