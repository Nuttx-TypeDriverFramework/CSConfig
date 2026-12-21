namespace CSConfig.Runtime;

internal sealed record RuleCell(Func<object?>? Evaluate = null, Action<object?, object?>? Changed = null,
    Func<object?, object?, bool>? Equal = null);

public sealed partial class MenuSession
{
    private const int MaxRuleRunsPerTransaction = 64;
    private readonly Dictionary<string, MenuNode> rules = new(StringComparer.Ordinal);

    internal static string DescribeNode(MenuNode node)
    {
        if (!string.IsNullOrEmpty(node.DiagnosticToken)) return node.DiagnosticToken;
        if (!string.IsNullOrEmpty(node.Label)) return node.Label;
        return node.Key;
    }

    internal MenuNode NewRule(string key, object? initial, string? diagnosticToken = null, bool isFloorRule = false)
    {
        var node = new MenuNode(key, "", null, null)
        {
            DiagnosticToken = diagnosticToken,
            IsFloorRule = isFloorRule,
            Rule = new(),
            State = new(initial, null),
            Attached = true
        };
        rules.Add(key, node);
        OnRollback(() => { rules.Remove(key); node.Attached = false; });
        return node;
    }

    internal void DefineRule(MenuNode cell, Func<object?> evaluate, Action<object?, object?>? changed = null,
        Func<object?, object?, bool>? equal = null)
    {
        var previous = cell.Rule;
        OnRollback(() => cell.Rule = previous);
        cell.Rule = new(evaluate, changed, equal);
        DirtyRule(cell);
    }

    internal object? ReadRule(MenuNode cell)
    {
        if (!cell.Attached) throw new InvalidOperationException($"Inactive declaration '{DescribeNode(cell)}'.");
        reads?.Add(cell);
        return cell.State.Value;
    }

    internal void DirtyRule(MenuNode cell, MenuNode? cause = null)
    {
        if (cause != null) batch.LastTrigger[cell] = cause;
        if (batch.Pending.Add(cell)) batch.Work.Enqueue(cell);
    }

    internal void OnRollback(Action undo) => batch.Undo.Push(undo);

    private void WakeRuleConsumers(MenuNode source)
    {
        foreach (var consumer in source.Consumers)
            if (consumer.Rule != null) DirtyRule(consumer, source);
    }

    private void RunRule(MenuNode cell)
    {
        var rule = cell.Rule!;
        if (rule.Evaluate == null) return;
        int runs = batch.RuleRuns.GetValueOrDefault(cell) + 1;
        if (runs > MaxRuleRunsPerTransaction)
            throw BuildRuleCycleException(cell);
        batch.RuleRuns[cell] = runs;
        if (batch.TouchedRuleSet.Add(cell))
            batch.TouchedRules.Add(cell);
        batch.Evaluated.Add(cell.Key);

        var parentReads = reads;
        var inputs = new HashSet<MenuNode>();
        object? value;
        reads = inputs;
        try { value = rule.Evaluate(); }
        finally { reads = parentReads; }

        var old = cell.State;
        var oldInputs = cell.Inputs;
        Subscribe(cell, inputs);
        OnRollback(() => { cell.State = old; Subscribe(cell, oldInputs); });
        if (rule.Equal?.Invoke(old.Value, value) ?? Equals(old.Value, value)) return;
        cell.State = new(value, null);
        foreach (var consumer in cell.Consumers) Invalidate(consumer, cell);
        rule.Changed?.Invoke(old.Value, value);
    }

    private void VerifyAcyclicRules()
    {
        if (batch.TouchedRules.Count == 0) return;
        var state = new Dictionary<MenuNode, byte>();
        var stack = new List<MenuNode>();

        void Visit(MenuNode node)
        {
            state[node] = 1;
            stack.Add(node);
            foreach (var dep in node.Inputs)
            {
                if (!dep.Attached || dep.IsFloorRule || dep.Rule?.Evaluate == null) continue;
                byte depState = state.GetValueOrDefault(dep);
                if (depState == 1)
                {
                    int idx = stack.LastIndexOf(dep);
                    var cycle = stack.GetRange(idx, stack.Count - idx);
                    cycle.Add(dep);
                    throw new ConfigCycleException(FormatRuleCycleMessage(cycle));
                }
                if (depState == 0)
                    Visit(dep);
            }
            stack.RemoveAt(stack.Count - 1);
            state[node] = 2;
        }

        foreach (var root in batch.TouchedRules)
        {
            if (!root.Attached || root.IsFloorRule || root.Rule?.Evaluate == null) continue;
            if (state.GetValueOrDefault(root) == 0)
                Visit(root);
        }
    }

    private ConfigCycleException BuildRuleCycleException(MenuNode triggerCell)
    {
        // 1. Try finding a live dependency cycle in Inputs (including floor/effect rules).
        var state = new Dictionary<MenuNode, byte>();
        var stack = new List<MenuNode>();
        List<MenuNode>? found = null;

        bool SearchInputs(MenuNode node)
        {
            state[node] = 1;
            stack.Add(node);
            foreach (var dep in node.Inputs)
            {
                if (!dep.Attached || dep.Rule?.Evaluate == null) continue;
                byte depState = state.GetValueOrDefault(dep);
                if (depState == 1)
                {
                    int idx = stack.LastIndexOf(dep);
                    found = stack.GetRange(idx, stack.Count - idx);
                    found.Add(dep);
                    return true;
                }
                if (depState == 0 && SearchInputs(dep))
                    return true;
            }
            stack.RemoveAt(stack.Count - 1);
            state[node] = 2;
            return false;
        }

        if (SearchInputs(triggerCell) && found != null)
            return new ConfigCycleException(FormatRuleCycleMessage(found));

        // 2. Fallback to causal LastTrigger chain (captures half-beat AuthorBranches.Run oscillations).
        var chain = new List<MenuNode>();
        var seen = new Dictionary<MenuNode, int>();
        MenuNode? cur = triggerCell;
        while (cur != null)
        {
            if (seen.TryGetValue(cur, out int startIdx))
            {
                var cycle = chain.GetRange(startIdx, chain.Count - startIdx);
                cycle.Add(cur);
                cycle.Reverse();
                return new ConfigCycleException(FormatRuleCycleMessage(cycle));
            }
            seen[cur] = chain.Count;
            chain.Add(cur);
            batch.LastTrigger.TryGetValue(cur, out cur);
        }

        return new ConfigCycleException($"检测到配置规则循环依赖（反复重算超过 {MaxRuleRunsPerTransaction} 轮未收敛）：{DescribeNode(triggerCell)}");
    }

    internal static string FormatRuleCycleMessage(IReadOnlyList<MenuNode> cycleNodes)
    {
        var ruleLocations = cycleNodes
            .Select(n => n.DiagnosticToken)
            .Where(t => t != null && t.StartsWith("Rule(", StringComparison.Ordinal) && t.EndsWith(')'))
            .Select(t => t![5..^1])
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        static bool IsAuxiliaryToken(string token) =>
            token.StartsWith("Rule(", StringComparison.Ordinal) ||
            token.StartsWith("If(", StringComparison.Ordinal);

        var allTokens = cycleNodes.Select(DescribeNode).ToList();
        var primaryTokens = allTokens.Where(t => !IsAuxiliaryToken(t)).ToList();
        var chosen = primaryTokens.Count > 0 ? primaryTokens : allTokens;

        var collapsed = CollapseConsecutiveClosedCycle(chosen);
        string chainText = string.Join(" -> ", collapsed);
        string suffix = ruleLocations.Length > 0 ? $"（涉及规则：{string.Join(", ", ruleLocations)}）" : "";
        return $"检测到配置规则循环依赖：{chainText}{suffix}";
    }

    internal static List<string> CollapseConsecutiveClosedCycle(IReadOnlyList<string> raw)
    {
        var collapsed = new List<string>(raw.Count + 1);
        foreach (string item in raw)
        {
            if (collapsed.Count == 0 || !string.Equals(collapsed[^1], item, StringComparison.Ordinal))
                collapsed.Add(item);
        }
        if (collapsed.Count == 0)
            return ["<unknown>", "<unknown>"];
        if (collapsed.Count == 1)
        {
            collapsed.Add(collapsed[0]);
            return collapsed;
        }
        if (!string.Equals(collapsed[0], collapsed[^1], StringComparison.Ordinal))
            collapsed.Add(collapsed[0]);
        return collapsed;
    }
}
