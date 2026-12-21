namespace CSConfig.Runtime;

internal enum ItemFlag { Visible, Active, ReadOnly }
internal sealed record EventTrail(MenuNode Node, NodeState State, bool Visible, bool Active, bool ReadOnly, EventTrail? Parent);
public sealed class ConfigCycleException(string message) : InvalidOperationException(message);

public sealed partial class MenuSession
{
    private const int MaxEventRepeatsPerNode = 32;
    private EventTrail? currentEvent;

    private EventTrail FollowEvent(MenuNode node, EventTrail? parent)
    {
        var step = new EventTrail(node, node.State, node.Visible, Active(node), ReadOnly(node), parent);
        int visits = 0;
        EventTrail? nearestSameNode = null;
        for (var prior = parent; prior != null; prior = prior.Parent)
        {
            if (!ReferenceEquals(prior.Node, node)) continue;
            nearestSameNode ??= prior;
            bool repeatedExactState = prior.State.SameValue(step.State) && Same(prior.State.Field, step.State.Field) &&
                prior.Visible == step.Visible && prior.Active == step.Active && prior.ReadOnly == step.ReadOnly;
            // Repeated states catch boolean/discrete oscillation immediately; visit bound catches numeric divergence.
            if (++visits < MaxEventRepeatsPerNode && !repeatedExactState) continue;

            var minimalCycle = new Stack<string>();
            for (var hop = step; hop != null; hop = hop.Parent)
            {
                minimalCycle.Push(DescribeNode(hop.Node));
                if (ReferenceEquals(hop, nearestSameNode)) break;
            }
            var formatted = CollapseConsecutiveClosedCycle(minimalCycle.ToList());
            throw new ConfigCycleException($"检测到配置联动死循环（事件反复振荡未收敛）：{string.Join(" -> ", formatted)}");
        }
        return step;
    }

    internal bool Active(MenuNode node)
    {
        for (MenuNode? current = node; current != null; current = current.Owner)
            if (!current.Active) return false;
        return true;
    }

    private static bool Locked(MenuNode node)
    {
        for (MenuNode? current = node; current != null; current = current.Owner)
            if (current.ReadOnly) return true;
        return node.Kind == FieldKind.Computed;
    }

    internal bool ReadOnly(MenuNode node) => Locked(node) || node.Field?.RequiredBy.Count > 0;
    private Field WithFlags(MenuNode node, Field field) => field with
    {
        IsVisible = Visible(node), IsActive = Active(node), IsReadOnly = Locked(node) || field.RequiredBy.Count > 0
    };

    internal void SetFlag(MenuNode node, ItemFlag flag, bool value)
    {
        if (!node.Attached) throw new InvalidOperationException($"Inactive declaration '{node.Key}'.");
        bool old = flag switch { ItemFlag.Visible => node.Visible, ItemFlag.Active => node.Active, _ => node.ReadOnly };
        if (old == value) return;
        if (batch == null) { ChangeItem(() => SetFlag(node, flag, value)); return; }

        void Capture(MenuNode item)
        {
            RememberItem(item);
            foreach (var child in item.Children) Capture(child);
        }
        void Write(bool val)
        {
            switch (flag)
            {
                case ItemFlag.Active: node.Active = val; break;
                case ItemFlag.ReadOnly: node.ReadOnly = val; break;
                default: node.Visible = val; break;
            }
        }
        if (flag == ItemFlag.Visible) RememberItem(node); else Capture(node);
        batch.Undo.Push(() => Write(old));
        Write(value);
        ApplyFlags(node);
    }

    private void ApplyFlags(MenuNode node)
    {
        if (node.Item is SessionMenu) batch.MenuStates.Add(node.Key);
        if (node.Field is { } field)
        {
            var updated = WithFlags(node, field);
            if (!Same(field, updated))
            {
                var before = node.State;
                batch.Before.TryAdd(node.Key, field);
                batch.Undo.Push(() => node.State = before);
                node.State = before with { Field = updated };
                if (field.IsActive != updated.IsActive)
                {
                    batch.ChangedValues.Add(node);
                    Invalidate(node);
                }
            }
        }
        if (node.TopMenu is { } top)
        {
            var updated = top with { IsVisible = Visible(node), IsActive = Active(node), IsReadOnly = ReadOnly(node) };
            if (top != updated)
            {
                batch.TopVisibility.TryAdd(node.Key, top.IsVisible);
                batch.Undo.Push(() => menus[node.Key] = node.TopMenu = top);
                menus[node.Key] = node.TopMenu = updated;
            }
        }
        foreach (var child in node.Children) ApplyFlags(child);
    }

    public IReadOnlyDictionary<string, string> EffectiveValues()
    {
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in Fields)
            if (field.IsActive && (field.Kind != FieldKind.Choice || field.SelectedKey != null))
                values.Add(field.Key, field.SelectedKey ?? field.DisplayValue);
        return values;
    }

    public void ExportEffective(string path)
    {
        if (HostedExport == null) throw new InvalidOperationException("No configuration export handler is registered.");
        HostedExport(path);
    }
}
