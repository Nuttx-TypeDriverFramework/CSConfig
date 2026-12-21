namespace CSConfig.Runtime;

public sealed partial class ConvertedConfig
{
    readonly Dictionary<string, MenuNode> values = new(StringComparer.Ordinal);
    readonly Dictionary<MenuNode, string> symbolNamesByCell = [];
    readonly Dictionary<ConfigNode, MenuNode> choiceCells = [], displays = [];
    readonly Dictionary<string, List<(MenuNode Cell, string Source, Statement Rule)>> floors = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<MenuNode>> suggestions = new(StringComparer.Ordinal);
    readonly Dictionary<MenuNode, string> violations = [];
    readonly Dictionary<MenuNode, string> waitingForChoice = [];
    long ruleId;
    MenuNode NewCell(string label, object? initial = null, string? diagnosticToken = null, bool isFloorRule = false) =>
        Session.NewRule($"@rules/{++ruleId}/{label}", initial, diagnosticToken, isFloorRule);

    string ScopeDiagnosticToken(ConfigNode n)
    {
        if (n.Kind is "config" or "menuconfig" or "candidate" && !string.IsNullOrEmpty(n.Name))
            return SymbolFormat.FormatSymbol(n.Name);
        if (n.Kind == "choice")
            return !string.IsNullOrEmpty(n.Prompt) ? $"Choice({n.Prompt})" : $"Choice({n.ChoiceKey ?? n.Name ?? "choice"})";
        if (n.Kind == "menu")
            return $"Menu({n.Prompt})";
        if (n.Kind == "if")
            return $"If({n.Source}:{n.CsLine})";
        return !string.IsNullOrEmpty(n.Prompt) ? n.Prompt : n.Kind;
    }

    void Define(MenuNode cell, Func<object?> calculate, Action<object?, object?>? changed = null,
        Func<object?, object?, bool>? equal = null) => Session.DefineRule(cell, () =>
        {
            var previous = RuleContext.Active;
            RuleContext.Active = context;
            try
            {
                var result = calculate();
                if (waitingForChoice.Remove(cell, out var old)) Session.OnRollback(() => waitingForChoice[cell] = old);
                return result;
            }
            catch (UnselectedChoiceException ex)
            {
                // A consumer can run before the group has picked its first available option.
                if (waitingForChoice.TryAdd(cell, ex.Message)) Session.OnRollback(() => waitingForChoice.Remove(cell));
                return cell.State.Value;
            }
            finally { RuleContext.Active = previous; }
        }, changed, equal);

    string ReadSymbol(string name)
    {
        if (!values.TryGetValue(name, out var cell))
        {
            string fallback = external.GetValueOrDefault(name, name);
            if (!Session.Editing) return fallback;
            // A choice branch may introduce this symbol after a rule first reads it.
            cell = NewCell(name, new SymbolState(fallback, false), diagnosticToken: SymbolFormat.FormatSymbol(name));
            values.Add(name, cell);
            symbolNamesByCell[cell] = name;
            Session.OnRollback(() => { values.Remove(name); symbolNamesByCell.Remove(cell); });
        }
        return ((SymbolState)Session.ReadRule(cell)!).Value;
    }
    SymbolState EffectiveSymbol(string name) => (SymbolState)Session.ReadRule(values[name])!;
    DeclarationState ReadScope(ConfigNode n) => (DeclarationState)Session.ReadRule(n.ScopeCell!)!;
    string? ReadChoice(ConfigNode n) => (string?)Session.ReadRule(choiceCells[n]);
    int ReadFloor(string name, bool implied)
    {
        int result = 0;
        if (implied)
        {
            if (suggestions.TryGetValue(name, out var rules))
                foreach (var rule in rules) result = Math.Max(result, (int)Session.ReadRule(rule)!);
        }
        else if (floors.TryGetValue(name, out var rules))
            foreach (var rule in rules) result = Math.Max(result,
                ((Dictionary<string, int>)Session.ReadRule(rule.Cell)!).GetValueOrDefault(name));
        return result;
    }

    void DirtySelections(IEnumerable<string> names, IEnumerable<ConfigNode> groups)
    {
        foreach (string name in names.Distinct())
            if (values.TryGetValue(name, out var cell))
            {
                Session.DirtyRule(cell);
                foreach (var n in symbols[name])
                    if (displays.TryGetValue(n, out var display)) Session.DirtyRule(display);
            }
        foreach (var group in groups.Distinct()) Session.DirtyRule(choiceCells[group]);
    }

    void ValidateHardwareRequirements()
    {
        if (HardwareFacts == null || HardwareFacts.Requirements.Count == 0)
            return;

        foreach (var (name, req) in HardwareFacts.Requirements)
        {
            if (!req.Required || !symbols.TryGetValue(name, out var defs) || defs.Count == 0)
                continue;

            int active = 0;
            string? unsatisfiedReason = null;
            foreach (var node in defs)
            {
                var scope = ReadScope(node);
                if (scope.Active > active)
                    active = scope.Active;
                if (scope.Active == 0 && unsatisfiedReason == null && scope.Reason.Length > 0)
                    unsatisfiedReason = scope.Reason;
            }

            if (active == 0)
            {
                string sources = req.Sources.Count > 0 ? $" (required by {string.Join(", ", req.Sources)})" : "";
                string detail = !string.IsNullOrEmpty(unsatisfiedReason)
                    ? $"unsatisfied prerequisite {unsatisfiedReason}"
                    : "unsatisfied dependency";
                throw new ArgumentException(
                    $"Hardware requirement {SymbolFormat.FormatSymbol(name)} cannot be enabled{sources}: {detail}.");
            }

            string effectiveValue = EffectiveSymbol(name).Value;
            if (effectiveValue != "y")
            {
                string sources = req.Sources.Count > 0 ? $" (required by {string.Join(", ", req.Sources)})" : "";
                throw new ArgumentException(
                    $"Hardware requirement {SymbolFormat.FormatSymbol(name)} must evaluate to 'y'{sources}, got '{effectiveValue}'.");
            }
        }
    }

    void RunGraphEdit(Action action, bool loading = false, Action? validate = null)
    {
        Session.Transaction(action, loading, validate: () =>
        {
            if (waitingForChoice.Count > 0) throw new InvalidOperationException(waitingForChoice.Values.First());
            if (violations.Count > 0) throw new ArgumentException(violations.Values.First());
            ValidateHardwareRequirements();
            validateInvariants?.Invoke(ReadSymbol);
            validate?.Invoke();
        });
        if (!restoring) Session.Committed();
    }

    void InitializeRules()
    {
        context.Resolve = ReadSymbol;
        RunGraphEdit(() =>
        {
            foreach (var n in all)
                n.ScopeCell = NewCell(n.Kind, new DeclarationState(0, 0, ""), ScopeDiagnosticToken(n));
            foreach (var group in choices)
                choiceCells.Add(group, NewCell("choice", diagnosticToken: ScopeDiagnosticToken(group)));
            foreach (var (name, defs) in symbols) DefineSymbol(name, defs);
            foreach (var n in all)
            {
                if (n.AuthorState is { } author)
                    author.Change = (apply, undo) =>
                    {
                        void Update()
                        {
                            Session.OnRollback(undo);
                            apply();
                            Session.DirtyRule(n.ScopeCell!);
                        }
                        if (Session.Editing) Update(); else RunGraphEdit(Update);
                    };
                Define(n.ScopeCell!, () => ScopeRule(n));
            }

            var grouped = symbols.Values.SelectMany(defs => defs).Where(n => n.Choice != null).ToLookup(n => n.Choice!);
            foreach (var group in choices)
            {
                var members = grouped[group].ToList();
                Define(choiceCells[group], () => ChoiceRule(group, members));
            }
            foreach (var (scope, source, rule) in effects) DefineEffect(scope, source, rule);
            foreach (var n in all)
                foreach (var rule in n.Implies)
                {
                    if (!suggestions.TryGetValue(rule.Text!, out var list)) suggestions.Add(rule.Text!, list = []);
                    string implyToken = !string.IsNullOrEmpty(n.Name) ? SymbolFormat.FormatSymbol(n.Name) : $"Imply({Location(n.Source, rule)})";
                    var cell = NewCell("imply", 0, implyToken, isFloorRule: true);
                    list.Add(cell);
                    Define(cell, () => ImplyRule(n, rule));
                }
            foreach (var (scope, source, rule) in constraints)
            {
                var cell = NewCell("require", diagnosticToken: $"Require({Location(source, rule)})");
                Define(cell, () =>
                {
                    try { ValidateRule(scope, source, rule); return null; }
                    catch (ArgumentException ex) { return ex.Message; }
                }, (old, next) =>
                {
                    void Store(object? value) { if (value is string message) violations[cell] = message; else violations.Remove(cell); }
                    Session.OnRollback(() => Store(old)); Store(next);
                });
            }
            foreach (var (n, item) in bindings) DefineDisplay(n, item);
            foreach (var (n, item) in importedMenus) DefineMenu(n, item, grouped[n].ToList());
        });
    }

    void DefineSymbol(string name, List<ConfigNode> defs)
    {
        if (!values.TryGetValue(name, out var cell))
        {
            cell = NewCell(name, new SymbolState(defs.Any(n => n.Type is "bool" or "tristate") ? "n" : "", false),
                diagnosticToken: SymbolFormat.FormatSymbol(name));
            values.Add(name, cell);
            symbolNamesByCell[cell] = name;
            Session.OnRollback(() => { values.Remove(name); symbolNamesByCell.Remove(cell); });
        }
        foreach (var alias in defs.Where(n => n.Kind == "candidate")) alias.AliasCell = cell;
        Define(cell, () => !symbols.TryGetValue(name, out var current)
            ? new SymbolState(external.GetValueOrDefault(name, name), false)
            : SymbolRule(name, current));
    }

    void DefineEffect(ConfigNode? scope, string source, Statement rule)
    {
        var cell = NewCell("effect", new Dictionary<string, int>(), $"Rule({Location(source, rule)})", isFloorRule: true);
        Define(cell, () => EffectRule(scope, source, rule), (old, next) =>
        {
            var previous = (Dictionary<string, int>)old!;
            var current = (Dictionary<string, int>)next!;
            foreach (var target in previous.Keys.Concat(current.Keys).Distinct())
            {
                if (!floors.TryGetValue(target, out var list)) floors.Add(target, list = []);
                var provider = (cell, source, rule);
                if (!previous.ContainsKey(target)) { list.Add(provider); Session.OnRollback(() => list.Remove(provider)); }
                if (!current.ContainsKey(target)) { list.Remove(provider); Session.OnRollback(() => list.Add(provider)); }
                if (values.TryGetValue(target, out var symbol) && symbols.TryGetValue(target, out var definitions))
                {
                    Session.DirtyRule(symbol, cell);
                    foreach (var n in definitions)
                        if (displays.TryGetValue(n, out var display)) Session.DirtyRule(display, cell);
                }
            }
        }, (a, b) =>
        {
            var old = (Dictionary<string, int>)a!;
            var next = (Dictionary<string, int>)b!;
            return old.Count == next.Count && old.All(x => next.GetValueOrDefault(x.Key) == x.Value);
        });
    }

    sealed record Display(string Raw, bool Visible, bool Active, bool Locked, string? User, string Reason,
        string ReadOnlyReason, IReadOnlyList<SelectorInfo> Selectors, IReadOnlyList<string> Required);

    List<string> CollectTriggerSymbols(MenuNode effectCell, string targetName)
    {
        var direct = new List<string>();
        foreach (var inp in effectCell.Inputs)
            if (symbolNamesByCell.TryGetValue(inp, out string? sym) && sym != targetName)
                direct.Add(sym);

        if (direct.Count == 0)
        {
            var queue = new Queue<MenuNode>(effectCell.Inputs.Where(i => i.State.Value is DeclarationState));
            var visited = new HashSet<MenuNode>();
            while (direct.Count == 0 && queue.Count > 0)
            {
                int count = queue.Count;
                for (int i = 0; i < count; i++)
                {
                    var scopeNode = queue.Dequeue();
                    if (!visited.Add(scopeNode)) continue;
                    foreach (var inp in scopeNode.Inputs)
                    {
                        if (symbolNamesByCell.TryGetValue(inp, out string? sym) && sym != targetName)
                            direct.Add(sym);
                        else if (inp.State.Value is DeclarationState)
                            queue.Enqueue(inp);
                    }
                }
            }
        }

        bool IsActiveTrigger(string sym)
        {
            string val = ReadSymbol(sym);
            if (symbols.TryGetValue(sym, out var defs) &&
                defs.Any(d => d.Type is "bool" or "tristate" || d.Kind == "candidate"))
                return val is "y" or "m";
            return val.Length > 0 && val != "n";
        }

        var active = direct.Where(IsActiveTrigger).Distinct(StringComparer.Ordinal).ToList();
        return active.Count > 0 ? active : direct.Distinct(StringComparer.Ordinal).ToList();
    }

    SelectorInfo BuildSelectorInfo(string sym, string loc)
    {
        if (symbols.TryGetValue(sym, out var defs))
        {
            var candidate = defs.FirstOrDefault(d => d.Kind == "candidate" && d.Choice != null && ReadScope(d).PromptLimit > 0)
                         ?? defs.FirstOrDefault(d => d.Kind == "candidate" && d.Choice != null);
            if (candidate?.Choice is { } group)
            {
                bool groupVisible = ReadScope(group).PromptLimit > 0 && group.SessionKey.Length > 0;
                string groupPrompt = group.Prompt;
                string candPrompt = candidate.Prompt;
                string prompt = !string.IsNullOrEmpty(groupPrompt) && !string.IsNullOrEmpty(candPrompt)
                    ? $"{groupPrompt}: {candPrompt}"
                    : (candPrompt.Length > 0 ? candPrompt : groupPrompt);
                return new SelectorInfo(sym, prompt, groupVisible ? group.SessionKey : null, loc, SymbolFormat.FormatSymbol(sym))
                {
                    NavigationLabel = groupPrompt.Length > 0 ? groupPrompt : SymbolFormat.FormatSymbol(sym)
                };
            }
            var visibleDecl = defs.FirstOrDefault(d => d.Kind is "config" or "menuconfig" && ReadScope(d).PromptLimit > 0);
            var anyDecl = visibleDecl ?? defs.FirstOrDefault(d => !string.IsNullOrEmpty(d.Prompt)) ?? defs[0];
            string? targetKey = visibleDecl is { SessionKey.Length: > 0 } ? visibleDecl.SessionKey : null;
            return new SelectorInfo(sym, anyDecl.Prompt, targetKey, loc, SymbolFormat.FormatSymbol(sym))
            {
                NavigationLabel = anyDecl.Prompt.Length > 0 ? anyDecl.Prompt : SymbolFormat.FormatSymbol(sym)
            };
        }
        return new SelectorInfo(sym, "", null, loc, SymbolFormat.FormatSymbol(sym)) { NavigationLabel = SymbolFormat.FormatSymbol(sym) };
    }

    SelectorInfo[] ResolveActiveSelectors(string targetName)
    {
        if (!floors.TryGetValue(targetName, out var rules)) return [];
        var found = new List<SelectorInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (cell, source, rule) in rules)
        {
            if (((Dictionary<string, int>)Session.ReadRule(cell)!).GetValueOrDefault(targetName) <= 0)
                continue;
            string loc = Location(source, rule);
            foreach (string sym in CollectTriggerSymbols(cell, targetName))
                if (seen.Add(sym))
                    found.Add(BuildSelectorInfo(sym, loc));
        }
        return found.ToArray();
    }

    void DefineDisplay(ConfigNode n, BoundItem item)
    {
        string name = n.Name!;
        var cell = displays[n] = NewCell(name + "/field", diagnosticToken: SymbolFormat.FormatSymbol(name));
        Define(cell, () =>
        {
            var scope = ReadScope(n);
            string value = ReadSymbol(name);
            string reason = scope.Reason;
            string roReason = "";
            IReadOnlyList<SelectorInfo> selectors = [];
            IReadOnlyList<string> required = [];
            int floor = ReadFloor(name, false);
            bool hwLocked = HardwareFacts?.Symbols.ContainsKey(name) == true;
            Config.HardwareRequirementFact? hwReq = null;
            HardwareFacts?.Requirements.TryGetValue(name, out hwReq);
            bool hwRequired = hwReq is { Required: true };
            if (hwLocked)
            {
                string label = string.IsNullOrEmpty(HardwareFacts?.SourceLabel) ? "" : $" ({HardwareFacts.SourceLabel})";
                roReason = $"由板级设备树{label} 硬件参数决定";
                if (scope.PromptLimit > 0)
                    reason = "Derived from hardware device tree";
            }
            else if (hwRequired)
            {
                required = hwReq!.Sources;
                roReason = hwReq.Sources.Count > 0
                    ? $"当前板级设备树外设运行依赖（{string.Join("；", hwReq.Sources)}）"
                    : "当前板级设备树外设运行依赖";
                if (scope.PromptLimit > 0)
                    reason = hwReq.Sources.Count > 0
                        ? "Required by board device tree: " + string.Join(", ", hwReq.Sources)
                        : "Required by board device tree";
            }
            else if ((floor == 2 || floor == 1 && (n.Type == "bool" || !Modules)) && n.Type is "bool" or "tristate")
            {
                required = floors[name].Where(r => ((Dictionary<string, int>)Session.ReadRule(r.Cell)!).GetValueOrDefault(name) > 0)
                    .Select(r => Location(r.Source, r.Rule)).Distinct().Order(StringComparer.Ordinal).ToArray();
                reason = "Required by a configuration rule at " + string.Join(", ", required);
                var resolved = ResolveActiveSelectors(name);
                selectors = resolved;
                roReason = resolved.Length > 0
                    ? $"因已启用 {string.Join("、", resolved.Select(s => s.DisplayText))} 而自动选中"
                    : $"由配置规则自动启用（{string.Join("、", required)}）";
            }
            else if (n.Computed)
            {
                roReason = "由其他配置项自动计算得出";
                if (scope.PromptLimit > 0)
                    reason = "Calculated from other settings";
            }
            else if (scope.Locked && scope.PromptLimit > 0)
            {
                roReason = "由当前配置规则锁定";
            }
            return new Display(value, scope.PromptLimit > 0, scope.Active > 0,
                scope.Locked || scope.PromptLimit == 0 || n.Computed || hwLocked || hwRequired || required.Count > 0,
                explicitUserSelections.GetValueOrDefault(name), reason, roReason, selectors, required);
        }, (_, next) =>
        {
            var state = (Display)next!;
            var beforeReason = n.Reason;
            var beforeRo = n.ReadOnlyReason;
            var beforeSel = n.ActiveSelectors;
            Session.OnRollback(() =>
            {
                n.Reason = beforeReason;
                n.ReadOnlyReason = beforeRo;
                n.ActiveSelectors = beforeSel;
            });
            n.Reason = state.Reason;
            n.ReadOnlyReason = state.ReadOnlyReason;
            n.ActiveSelectors = state.Selectors;
            Session.Refresh(item, state.Raw, state.Visible, state.Active, state.Locked, state.User, state.Required);
        });
    }

    void DefineMenu(ConfigNode n, SessionMenu menu, List<ConfigNode> members)
    {
        Define(NewCell("menu", diagnosticToken: ScopeDiagnosticToken(n)), () =>
        {
            var scope = ReadScope(n);
            var selected = n.Kind == "choice" ? ReadChoice(n) : null;
            bool hwChoice = n.Kind == "choice" && HardwareLockedChoiceCandidate(n) != null;
            bool containerLocked = scope.Locked &&
                (n.Kind != "choice" || !hwChoice ||
                 n.AuthorState?.Locked == true || (n.Parent != null && ReadScope(n.Parent).Locked));
            menu.IsReadOnly = containerLocked;
            string hwLabel = string.IsNullOrEmpty(HardwareFacts?.SourceLabel) ? "" : $" ({HardwareFacts.SourceLabel})";
            string roReason = hwChoice ? $"由板级设备树{hwLabel} 硬件参数决定"
                : scope.Locked ? "由当前配置规则锁定" : "";
            if (n.ReadOnlyReason != roReason)
            {
                var beforeRo = n.ReadOnlyReason;
                Session.OnRollback(() => n.ReadOnlyReason = beforeRo);
                n.ReadOnlyReason = roReason;
            }
            Session.RefreshMenu(menu, scope.PromptLimit > 0, scope.Active > 0, selected);
            if (n.Kind == "choice")
            {
                var options = members.Where(m => ReadScope(m).PromptLimit > 0).DistinctBy(m => m.Name).Select(m => new Option(m.Name!, m.Prompt)).ToArray();
                Session.RefreshChoice(menu, n.Prompt, options, selected, scope.PromptLimit > 0, scope.Active > 0,
                    choiceLocked: scope.Locked);
            }
            return null;
        });
    }
}
