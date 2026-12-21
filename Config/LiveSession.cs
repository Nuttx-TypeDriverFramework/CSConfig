namespace CSConfig.Runtime;

public sealed partial class ConvertedConfig
{
    readonly Dictionary<ConfigNode, SessionMenu> importedMenus = [];
    readonly Dictionary<ConfigNode, BoundItem> bindings = [];
    readonly Dictionary<string, ConfigNode> sessionNodes = new(StringComparer.Ordinal);
    public MenuSession Session { get; private set; } = null!;
    public event EventHandler? Changed { add => Session.Changed += value; remove => Session.Changed -= value; }
    public long StructureVersion => 0;

    void CreateSession()
    {
        Session = new MenuSession(root => BindTree(root, roots));
        Session.HostedEdit = (key, raw) =>
        {
            var node = sessionNodes[key];
            if (node.Kind == "choice")
            {
                if (node.Scope?.Locked == true || HardwareLockedChoiceCandidate(node) != null)
                    throw new ArgumentException("Choice is read-only.");
                var member = node.Options.FirstOrDefault(child => child.Name == raw && child.Visible)
                    ?? throw new ArgumentException($"Unknown choice member {raw}.");
                if (node.IsValueChoice) PickOption(node, member);
                else SetValue(member, "y");
                return;
            }
            var value = node.Type == "bool" && bool.TryParse(raw, out bool bit) ? bit ? "y" : "n" : raw;
            if (Session.Editing) AssignFromEvent(node, value);
            else SetValue(node, value);
        };
        Session.HostedChange = change => RunGraphEdit(change);
        Session.HostedSave = SaveUserConfig;
        Session.HostedLoad = path => Session.RestoreWarnings = LoadUserConfig(path);
        Session.HostedExport = ExportHeader;
    }

    void BindTree(SessionScope parent, List<ConfigNode> nodes)
    {
        int ordinal = 0;
        foreach (var node in nodes)
        {
            // Imported declarations may repeat a symbol or have no name. Their JSON identity remains the symbol.
            string key = "d" + ordinal++ + "_" + node.Name;
            Item item;
            if (node.Kind is "config" or "menuconfig")
            {
                var kind = node.Type switch
                {
                    "bool" => FieldKind.Boolean,
                    "tristate" => FieldKind.Tristate,
                    "int" => FieldKind.Integer,
                    "hex" => FieldKind.Hex,
                    _ => FieldKind.Text
                };
                var field = parent.Bind(key, node.Prompt, kind);
                bindings.Add(node, field);
                item = field;
            }
            else
            {
                var menu = parent.Menu(key, node.Prompt, child => BindTree(child, node.Items));
                importedMenus.Add(node, menu);
                item = menu;
            }
            node.GraphItem = item;
            node.SessionKey = item.Node.Key;
            item.Node.DiagnosticToken = ScopeDiagnosticToken(node);
            item.Help = node.Help;
            sessionNodes.Add(node.SessionKey, node);
        }
    }
}
