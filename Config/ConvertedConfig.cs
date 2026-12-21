using System.Globalization;
using System.Text.Json;
using CSConfig.Config;

namespace CSConfig.Runtime;

public sealed partial class ConvertedConfig
{
    readonly Dictionary<string, Action<IMenu>> files = new(StringComparer.Ordinal);
    readonly Dictionary<Action<IMenu>, string> moduleSources = [];
    readonly Dictionary<ConfigMount, ConfigModule> mounted = [];
    readonly Dictionary<string, string> directoryMenuTitles = new(StringComparer.Ordinal);
    readonly HashSet<string> reached = new(StringComparer.Ordinal), loading = new(StringComparer.Ordinal);
    readonly List<ConfigNode> all = [], roots = [], choices = [];
    readonly Dictionary<string, List<ConfigNode>> symbols = new(StringComparer.Ordinal);
    readonly List<string> diagnostics = [];
    readonly RuleContext context = new();
    public IEnumerable<string> Sources => files.Keys;
    public IReadOnlyList<ConfigNode> Roots => roots;
    public IReadOnlyList<string> Diagnostics => diagnostics;
    public IReadOnlyList<string> UnreachableSources { get; private set; } = [];
    public IHardwareFacts? HardwareFacts { get; private set; }
    public ISymbolFormat SymbolFormat { get; private set; } = DefaultSymbolFormat.Instance;
    public string? ProfileIdentity => profileIdentity;

    string? moduleSymbol;
    string? profileIdentity;
    ISourceOriginResolver? originResolver;
    string? sourceRootForOriginMapping;
    IReadOnlyDictionary<ConfigMount, string>? mountPrefixes;
    IReadOnlyDictionary<ConfigMount, string>? mountFallbackSources;
    string directoryMenuSource = "@directory/menu";
    Func<string, bool>? shouldIncludeModule;
    Action<Func<string, string>>? validateInvariants;
    string hardwareSummarySource = "@hardware/summary";
    readonly Dictionary<string, bool> matchingSources = new(StringComparer.Ordinal);

    public static ConvertedConfig Load(SidecarLoadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var model = new ConvertedConfig
        {
            profileIdentity = options.ProfileIdentity,
            HardwareFacts = options.HardwareFacts,
            SymbolFormat = options.SymbolFormat,
            originResolver = options.OriginResolver,
            sourceRootForOriginMapping = options.SourceRootForOriginMapping,
            mountPrefixes = options.MountPrefixes,
            mountFallbackSources = options.MountFallbackSources,
            directoryMenuSource = options.DirectoryMenuSource ?? "@directory/menu",
            shouldIncludeModule = options.ShouldIncludeModule,
            validateInvariants = options.ValidateInvariants,
            hardwareSummarySource = options.HardwareSummarySource
        };

        if (options.DirectoryMenuTitles != null)
        {
            foreach (var (dir, title) in options.DirectoryMenuTitles)
                model.directoryMenuTitles[dir] = title;
        }

        if (options.PrecompiledModules != null)
        {
            foreach (var mod in options.PrecompiledModules)
                model.Register(mod.Source, mod.Define);
        }
        else if (options.Roots.Count > 0)
        {
            foreach (var mod in SidecarCompiler.CompileOrLoad(options.Roots, options.ExternalSymbolsPath))
                model.Register(mod.Source, mod.Define);
        }

        if (options.AdditionalModules != null)
        {
            foreach (var mod in options.AdditionalModules)
                if (!model.moduleSources.ContainsKey(mod.Define))
                    model.Register(mod.Source, mod.Define);
        }

        model.Bind(options.Mounts);

        if (options.AdditionalRootSources != null)
        {
            foreach (string src in options.AdditionalRootSources)
                model.ReadFile(src, null);
        }

        model.ReadFile(options.EntrySource, null);

        if (options.AdditionalRootPrefixes != null)
        {
            foreach (string prefix in options.AdditionalRootPrefixes)
                model.ReadRootPrefix(prefix, null);
        }

        if (options.HardwareFacts != null)
        {
            var missingSymbols = options.HardwareFacts.Symbols.Values
                .Where(s => !model.symbols.ContainsKey(s.Name))
                .ToArray();
            var missingRequirements = options.HardwareFacts.Requirements.Values
                .Where(r => r.Required &&
                            !model.symbols.ContainsKey(r.Symbol) &&
                            !options.HardwareFacts.Symbols.ContainsKey(r.Symbol))
                .ToArray();
            if (missingSymbols.Length > 0 || missingRequirements.Length > 0)
            {
                model.Register(options.HardwareSymbolsSource, menu =>
                {
                    foreach (var sym in missingSymbols)
                        DefineHardwareSymbol(menu, sym);
                    foreach (var req in missingRequirements)
                        menu.Config<bool>(req.Symbol);
                });
                model.ReadFile(options.HardwareSymbolsSource, null);
            }
        }

        model.Finish(
            options.BaselineSettings,
            options.BaselineRawSettings,
            options.BaselineJsonValues,
            options.BaselineChoices,
            options.BaselineValuesAreDecoded,
            options.EnforceHardwareLocksOnBaseline);
        if (options.CaptureDefaultsAsBaselineIfEmpty && options.BaselineSettings == null &&
            options.BaselineJsonValues == null && options.BaselineChoices == null)
            model.CaptureDefaultsAsBaseline();
        return model;
    }

    public static ConvertedConfig FromModule(ConfigModule entry, IReadOnlyDictionary<ConfigMount, ConfigModule>? mounts = null)
    {
        var model = new ConvertedConfig();
        model.Register(entry.Source, entry.Define);
        model.Bind(mounts);
        model.ReadFile(entry.Source, null);
        model.Finish();
        return model;
    }

    public static ConvertedConfig FromMenu(string source, Menu root) =>
        FromModule(new(source, scope => ((MenuScope)scope).Definition.Children.Add(root.Attach() ??
            throw new InvalidOperationException("A menu instance already belongs to another session."))));

    void Register(string source, Action<IMenu> define)
    {
        files.Add(source, define);
        moduleSources.Add(define, source);
    }

    void Bind(IReadOnlyDictionary<ConfigMount, ConfigModule>? mounts)
    {
        if (mounts == null) return;
        foreach (var (slot, module) in mounts)
        {
            if (!moduleSources.ContainsKey(module.Define)) Register(module.Source, module.Define);
            mounted.Add(slot, module);
        }
    }

    void Finish(
        IReadOnlyDictionary<string, string>? baselineSettings = null,
        IReadOnlyDictionary<string, string>? baselineRawSettings = null,
        IReadOnlyDictionary<string, JsonElement>? baselineJsonValues = null,
        IReadOnlyDictionary<string, string>? baselineChoices = null,
        bool baselineValuesAreDecoded = false,
        bool enforceHardwareLocksOnBaseline = false)
    {
        foreach (var n in all)
            if (n.Type is "int" or "hex" or "string") n.Choice = null;
        UnreachableSources = files.Keys.Except(reached).Order(StringComparer.Ordinal).ToArray();
        ReadUnreachable();
        AttachChoiceContent();
        CreateSession();
        bool hasBaseline = baselineSettings != null || baselineJsonValues != null || baselineChoices != null;
        if (hasBaseline)
            ApplyBaseline(baselineSettings, baselineRawSettings, baselineJsonValues, baselineChoices, baselineValuesAreDecoded, enforceHardwareLocksOnBaseline);
        foreach (var n in all) if (n.GraphItem != null) n.BindAuthor?.Invoke(n.GraphItem);
        Session.InitializeGraph(InitializeRules);
        if (hasBaseline)
        {
            CheckBaseline();
            if (profileIdentity != null || baselineValuesAreDecoded || baselineJsonValues != null) CaptureDefaultsAsBaseline();
        }
        foreach (var (name, value) in requested) initialRequested.Add(name, value);
        foreach (var (choice, member) in picked) initialPicked.Add(choice, member);
    }

    ConfigNode Add(string kind, string? name, string? prompt, string source, int line, ConfigNode? parent, int csLine = 0)
    {
        var node = new ConfigNode(kind, name, prompt ?? "", source, line, parent)
        {
            CsLine = csLine,
            IsHardwareSummary = string.Equals(source, hardwareSummarySource, StringComparison.Ordinal)
        };
        all.Add(node);
        var display = parent;
        while (display?.Kind == "if") display = display.Parent;
        if (kind is not ("if" or "candidate")) (display?.Items ?? roots).Add(node);
        if (kind is "config" or "menuconfig" or "candidate")
        {
            if (!symbols.TryGetValue(name!, out var definitions)) symbols.Add(name!, definitions = []);
            definitions.Add(node);
            for (var p = parent; p != null; p = p.Parent)
                if (p.Kind == "choice")
                {
                    if (!p.IsValueChoice || kind == "candidate") { node.Choice = p; p.Candidates.Add(node); }
                    break;
                }
        }
        if (kind == "choice") choices.Add(node);
        return node;
    }

    void AttachChoiceContent()
    {
        static ConfigNode? DisplayParent(ConfigNode? parent)
        {
            while (parent?.Kind == "if") parent = parent.Parent;
            return parent;
        }

        static ConfigNode? LocalChoice(ConfigNode[] groups, ConfigNode? scope)
        {
            for (var container = scope; container != null; container = container.Parent)
            {
                if (groups.Contains(container)) return container;
                var local = groups.Where(group => group.Parent == container).Take(2).ToArray();
                if (local.Length == 1) return local[0];
            }
            return null;
        }
        foreach (var group in choices)
        {
            if (string.IsNullOrEmpty(group.ChoiceKey))
            {
                group.ChoiceKey = !string.IsNullOrEmpty(group.Name)
                    ? group.Name
                    : !string.IsNullOrEmpty(group.Prompt)
                        ? $"{group.Source}:{group.Prompt}"
                        : $"{group.Source}:{group.CsLine}";
            }
        }
        foreach (var duplicates in choices.GroupBy(c => c.ChoiceKey).Where(g => g.Count() > 1))
            foreach (var group in duplicates)
                group.ChoiceKey += "/" + (group.Candidates.Select(c => c.Name).Order(StringComparer.Ordinal).FirstOrDefault() ?? group.Source);
        foreach (var duplicates in choices.GroupBy(c => c.ChoiceKey)
            .Where(g => g.Select(c => c.Source).Distinct(StringComparer.Ordinal).Skip(1).Any()))
            foreach (var group in duplicates) group.ChoiceKey += "/" + group.Source;
        foreach (var duplicates in choices.GroupBy(c => c.ChoiceKey)
            .Where(g => g.Select(c => c.CsLine).Distinct().Skip(1).Any()))
            foreach (var group in duplicates) group.ChoiceKey += "/" + group.CsLine;
        foreach (var node in all)
        {
            if (node.Kind is "if" or "candidate") continue;
            for (var scope = node.Parent; scope?.Kind == "if"; scope = scope.Parent)
            {
                if (scope.OptionOwner is not { } symbol || !symbols.TryGetValue(symbol, out var aliases)) continue;
                var owners = aliases.Where(a => a.Kind == "candidate").Select(a => a.Choice!).Distinct().ToArray();
                var group = owners.Length == 1 ? owners[0] : LocalChoice(owners, scope.Parent);
                if (group == null) continue;
                node.OptionOwner = symbol;
                node.OwnerChoice = group;
                var oldParent = DisplayParent(scope.Parent);
                if (oldParent == group || oldParent != DisplayParent(group.Parent) || node == group) break;
                (oldParent?.Items ?? roots).Remove(node);
                group.Items.Add(node);
                break;
            }
        }
    }

    IEnumerable<Statement> ReadDeclarations(string path)
    {
        var builder = new SidecarBuilder();
        files[path](builder);
        if (!matchingSources.TryGetValue(path, out bool matches))
        {
            matches = originResolver != null && sourceRootForOriginMapping != null &&
                originResolver.MatchesSource(path, sourceRootForOriginMapping);
            matchingSources[path] = matches;
        }
        foreach (var row in builder.Statements)
            yield return row with { CsLine = row.Line, Line = matches ? originResolver!.OriginalLine(path, row.Line) : 0 };
    }

    string Location(string source, Statement s) =>
        s.Line > 0 && originResolver?.OriginalSource(source) is { } orig
            ? $"{orig}:{s.Line} ({source}:{s.CsLine})"
            : $"{source}:{s.CsLine}";

    void ReadFile(string path, ConfigNode? container)
    {
        if (!loading.Add(path)) throw new InvalidDataException($"Recursive C# source {path}");
        reached.Add(path);
        var parent = container;
        ConfigNode? current = null;
        foreach (var s in ReadDeclarations(path))
        {
            switch (s.Keyword)
            {
                case "config": case "menuconfig": case "candidate":
                    current = Add(s.Keyword, s.Text, null, path, s.Line, parent, s.CsLine);
                    current.BindAuthor = s.BindItem;
                    current.AuthorState = s.AuthorState;
                    break;
                case "menu": case "choice": case "if":
                    parent = current = Add(s.Keyword, s.Keyword == "choice" ? s.Text : null, s.Keyword == "menu" ? s.Text : null, path, s.Line, parent, s.CsLine);
                    current.BindAuthor = s.BindItem;
                    current.AuthorState = s.AuthorState;
                    current.ChoiceKey = s.ChoiceKey;
                    current.IsValueChoice = s.ChoiceKey != null;
                    if (s.Keyword == "if") { current.Dependencies.Add(s); current.OptionOwner = s.OptionOwner?.Invoke(); }
                    break;
                case "endmenu": case "endif": case "endchoice":
                    if (parent?.Kind != s.Keyword[3..] || parent == container)
                        throw new InvalidDataException($"Unbalanced {s.Keyword} at {Location(path, s)}");
                    parent = parent.Parent;
                    current = null;
                    break;
                case "include":
                    Include(s.Module!, parent);
                    current = null;
                    break;
                case "mount":
                    Mount(path, s, parent);
                    current = null;
                    break;
                case "comment":
                    current = Add(s.Keyword, null, s.Text, path, s.Line, parent, s.CsLine);
                    break;
                case "effect": effects.Add((parent, path, s)); break;
                case "require": constraints.Add((parent, path, s)); break;
                case "mainmenu": break;
                case "prompt": SetPrompt(current!, s); break;
                case "bool": case "boolean": case "int": case "hex": case "tristate": case "string":
                    current!.Type = s.Keyword == "boolean" ? "bool" : s.Keyword;
                    if (s.Text != null) SetPrompt(current, s);
                    break;
                case "def_bool": case "def_tristate":
                    current!.Type = s.Keyword[4..];
                    current.Defaults.Add(s);
                    break;
                case "computed": current!.Computed = true; current.Defaults.Add(s); break;
                case "default": current!.Defaults.Add(s); break;
                case "help": current!.Help = s.Text!; break;
                case "depends": current!.Dependencies.Add(s); break;
                case "visible": current!.Visibility.Add(s); break;
                case "range": current!.Ranges.Add(s); break;
                case "imply": current!.Implies.Add(s); break;
                case "optional": current!.Optional = true; break;
                case "option" when s.Text!.StartsWith("env="): current!.Environment = true; break;
                case "option" when s.Text == "modules": case "modules": moduleSymbol = current!.Name; break;
                default: throw new InvalidDataException($"Unknown {s.Keyword} at {Location(path, s)}");
            }
        }
        if (parent != container) throw new InvalidDataException($"Unclosed block in {path}");
        loading.Remove(path);
    }

    static void SetPrompt(ConfigNode node, Statement s)
    {
        node.Prompt = s.Text!;
        if (s.Condition != null) node.Visibility.Add(s);
    }

    void Include(Action<IMenu> module, ConfigNode? parent)
    {
        if (!moduleSources.TryGetValue(module, out var source))
        {
            // A standalone host can also compose delegates from assemblies outside the built-in catalog.
            source = $"{module.Method.DeclaringType?.FullName}.{module.Method.Name}";
            Register(source, module);
        }
        if (shouldIncludeModule != null && !shouldIncludeModule(source))
            return;
        if (HardwareFacts != null && !HardwareFacts.ShouldIncludeModule(source))
            return;
        ReadFile(source, parent);
    }

    void Mount(string path, Statement s, ConfigNode? parent)
    {
        var slot = s.Slot!.Value;
        if (mounted.TryGetValue(slot, out var supplied)) { Include(supplied.Define, parent); return; }
        if (mountPrefixes != null && mountPrefixes.TryGetValue(slot, out var prefix))
        {
            string dir = prefix.TrimEnd('/');
            if (directoryMenuTitles.Count > 0 && directoryMenuTitles.ContainsKey(dir))
            {
                ReadDirectoryTree(dir, parent);
                return;
            }
            ReadRootPrefix(prefix, parent);
            return;
        }
        if (s.Required)
            throw new InvalidDataException($"Required C# module mount {slot} is missing at {Location(path, s)}");
        if (mountFallbackSources != null && mountFallbackSources.TryGetValue(slot, out var fallback) &&
            files.ContainsKey(fallback))
            ReadFile(fallback, parent);
        diagnostics.Add($"{Location(path, s)} — optional C# module mount {slot} is empty.");
    }

    void ReadDirectoryTree(string directory, ConfigNode? parent)
    {
        // A directory can supply both a grouping menu and its own configuration module.
        var dirs = files.Keys.Where(k => k.StartsWith(directory + "/", StringComparison.Ordinal) && k.EndsWith("/CSConfig.cs", StringComparison.Ordinal))
            .Select(k => k[..^"/CSConfig.cs".Length]).Concat(directoryMenuTitles.Keys)
            .Where(d => d.StartsWith(directory + "/", StringComparison.Ordinal) && d.LastIndexOf('/') == directory.Length)
            .Distinct().Order(StringComparer.Ordinal);
        foreach (var dir in dirs)
        {
            if (directoryMenuTitles.TryGetValue(dir, out var title))
                ReadDirectoryTree(dir, Add("menu", null, title, directoryMenuSource, 0, parent));
            if (files.ContainsKey(dir + "/CSConfig.cs")) ReadFile(dir + "/CSConfig.cs", parent);
        }
    }

    void ReadRootPrefix(string prefix, ConfigNode? parent)
    {
        foreach (string path in files.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)
            && key.EndsWith("/CSConfig.cs", StringComparison.Ordinal))
            .OrderBy(key => key.Count(c => c == '/')).ThenBy(key => key, StringComparer.Ordinal).ToArray())
            if (!reached.Contains(path)) ReadFile(path, parent);
    }

    private static void DefineHardwareSymbol(IMenu menu, HardwareSymbolFact sym)
    {
        switch (sym.Type)
        {
            case ConfigValueType.Bool:
                menu.Computed(sym.Name, "", () => sym.Value == "y");
                break;
            case ConfigValueType.Tristate:
                menu.Computed(sym.Name, "", () => sym.Value switch
                {
                    "y" => Tristate.Yes,
                    "m" => Tristate.Module,
                    _ => Tristate.No
                });
                break;
            case ConfigValueType.Int:
                menu.Computed(sym.Name, "", () => int.Parse(sym.Value, CultureInfo.InvariantCulture));
                break;
            case ConfigValueType.Hex:
                menu.Computed(sym.Name, "", () => new Hex(ulong.Parse(
                    sym.Value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? sym.Value.AsSpan(2) : sym.Value.AsSpan(),
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
                break;
            default:
                menu.Computed(sym.Name, "", () => sym.Value);
                break;
        }
    }
}
