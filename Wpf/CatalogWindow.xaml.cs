using System.CommandLine;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CSConfig.Config;
using CSConfig.Hosting;
using CSConfig.Runtime;
using Microsoft.Win32;

namespace CSConfig.Wpf;

public sealed record CatalogEntry(string Title, ConfigNode? Node, string? Source, IReadOnlyList<CatalogEntry> Children)
{
    public CatalogEntry? Parent { get; internal set; }
    public IReadOnlyList<ConfigNode> OptionAncestors { get; init; } = [];
    public bool IsComment => Node?.Kind == "comment";
    public bool InSelectedBranch => OptionAncestors.All(option => option.ChoiceGroup?.Value == option.OptionOwner);
    internal bool CachedVisible;
    internal bool CachedHasChildren;
    private string? visibleOption;
    private IReadOnlyList<CatalogEntry>? optionChildren;

    public IReadOnlyList<CatalogEntry> VisibleChildren()
    {
        if (Node?.IsValueChoice != true || Children.Count == 0) return Children;
        if (optionChildren == null || visibleOption != Node.Value)
        {
            visibleOption = Node.Value;
            optionChildren = Children.Where(child => child.InSelectedBranch).ToArray();
        }
        return optionChildren;
    }

    public bool IsExpanded { get; set; }

    public bool Matches(string query) => Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (Source?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || Node?.Options.Any(option => (option.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || option.Prompt.Contains(query, StringComparison.OrdinalIgnoreCase)) == true;
}

public sealed class CatalogRow
{
    public required CatalogEntry Entry { get; init; }
    public CatalogRow? ParentRow { get; init; }
    public ConfigNode? Node => Entry.Node;
    public string Title => Entry.Title;
    public string? Source => Entry.Source;
    public int Depth { get; init; }
    public Thickness IndentMargin => new(Depth * 18, 0, 0, 0);
    public bool HasChildren { get; init; }
    public bool IsExpanded => Entry.IsExpanded;
    public Visibility ExpanderVisibility => HasChildren ? Visibility.Visible : Visibility.Hidden;
    public string Glyph => Entry.IsExpanded ? "▾" : "▸";
    public bool IsComment => Entry.IsComment;
}

public partial class CatalogWindow : Window
{
    private sealed record HardwareAliasRow(string Alias, string Family, string TargetDisplay, string KindDisplay);
    private sealed record HardwareDerivedBoardRow(string Header, IReadOnlyList<HardwareDeviceSummary> Devices, IReadOnlyList<HardwareAliasRow> Aliases);
    private sealed record HardwareLockedRow(string RawSymbol, string FormattedSymbol, string Value, string Category, string Provenance);

    private ConvertedConfig? config;
    private string? customerRoot;
    private string? baseline;
    private string? lastExport;
    private string? selectionPath;
    private const string ChoicesFilter = "CSConfig 配置文件 (*.csconfig)|*.csconfig";
    private static readonly SolidColorBrush StatusNormalBrush = CreateFrozenBrush(0x59, 0x63, 0x6E);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
    private bool modified;
    private bool loading;
    private bool replacingTree;
    private bool example;
    private CatalogEntry[] menus = [];
    private CatalogEntry[] unreachableRoots = [];
    private CatalogEntry[] items = [];
    private CatalogEntry[] files = [];
    private CatalogRow[] currentRows = [];
    private HardwareLockedRow[] allLockedRows = [];
    private CatalogEntry? detail;
    private ConfigNode? sourceNode;

    private IHostAdapter? host;
    private readonly bool hostInjected;
    private IWorkspaceSession? workspace;
    private readonly bool demo;
    private readonly string[] arguments;
    private DispatcherTimer? copyFeedbackTimer;
    public string LastCopiedText { get; private set; } = "";
    public IReadOnlyList<CatalogEntry> RootMenus => menus;
    public IReadOnlyList<CatalogRow> VisibleRows => currentRows;
    public bool IsEntryVisible(CatalogEntry entry) => entry.CachedVisible;

    private ISymbolFormat SymbolFormat => config?.SymbolFormat ?? host?.ConfigExporter.SymbolFormat ?? DefaultSymbolFormat.Instance;

    public CatalogWindow() : this(Environment.GetCommandLineArgs().Skip(1).ToArray()) { }

    public CatalogWindow(string[] arguments, bool demo = false, IHostAdapter? host = null)
    {
        this.arguments = arguments;
        this.demo = demo;
        this.host = host;
        this.hostInjected = host != null;
        InitializeComponent();
        ApplyHostMetadata();
    }

    private void ApplyHostMetadata()
    {
        if (host != null)
        {
            Title = $"CSConfig · {host.Metadata.DisplayName} 配置";
            BannerTitle.Text = host.Metadata.BannerTitle;
            ExportButton.Content = $"导出 {host.Metadata.DefaultHeaderFileName}…";
        }
        else
        {
            Title = "CSConfig 配置编辑器";
            BannerTitle.Text = "CSConfig 配置";
            ExportButton.Content = "导出头文件…";
        }
    }

    private async void OnReady(object? sender, EventArgs e)
    {
        ContentRendered -= OnReady;

        var hostOpt = new Option<string?>("--host") { Description = "指定宿主插件 ID、目录或程序集路径。" };
        var workspaceOpt = new Option<string?>("--workspace", "-w") { Description = "打开已初始化的 CSConfig 工作区目录。" };
        var openFileOpt = new Option<string?>("--open-file", "-f") { Description = "打开已保存的 .csconfig 配置文件。" };
        var fileArg = new Argument<string?>("file")
        {
            Description = "要打开的 .csconfig 配置文件路径。",
            Arity = ArgumentArity.ZeroOrOne
        };
        var rootCmd = new RootCommand("CSConfig 图形化配置编辑器") { hostOpt, workspaceOpt, openFileOpt, fileArg };
        var parseResult = rootCmd.Parse(arguments);

        if (!hostInjected)
        {
            string? hostSel = parseResult.Errors.Count == 0 ? parseResult.GetValue(hostOpt) : null;
            try
            {
                host = string.IsNullOrWhiteSpace(hostSel)
                    ? HostPluginLoader.TryDiscover()
                    : HostPluginLoader.DiscoverRequired(hostSel);
            }
            catch (Exception ex)
            {
                ReportLoadError(ex.Message);
                return;
            }
            ApplyHostMetadata();
        }

        if (demo)
        {
            WorkspaceButton.Visibility = Visibility.Collapsed;
            ExampleFiles.Visibility = Visibility.Visible;
            BaselineButton.Visibility = host != null ? Visibility.Visible : Visibility.Collapsed;
            if (host != null)
            {
                customerRoot = host.SourceOrigins.FindDefaultSourceRoot(AppContext.BaseDirectory)
                    ?? host.SourceOrigins.FindDefaultSourceRoot(Directory.GetCurrentDirectory());
                await LoadConfig(null);
            }
            else
            {
                await LoadConfig(null, loadExample: true);
            }
            return;
        }

        if (arguments.Length == 0)
            return;

        if (parseResult.Errors.Count > 0)
        {
            Status.Text = "用法：CSConfig.Wpf.exe [<文件.csconfig>] | --open-file <文件.csconfig> | --workspace <目录> [--host <宿主>]。";
            return;
        }

        string? wsDir = parseResult.GetValue(workspaceOpt);
        string? explicitFile = parseResult.GetValue(openFileOpt);
        string? positionalFile = parseResult.GetValue(fileArg);
        string? targetFile = explicitFile ?? positionalFile;
        if ((wsDir != null && targetFile != null) || (explicitFile != null && positionalFile != null))
        {
            Status.Text = "用法：请仅指定 --workspace <目录> 或 --open-file <文件.csconfig> 之一。";
            return;
        }

        if (wsDir != null)
        {
            if (host == null)
            {
                ReportLoadError("未找到可用的宿主插件。请通过 --host 或环境变量 CSCONFIG_HOST_PLUGIN 指定宿主插件。");
                return;
            }
            await LoadConfig(null, buildDirectory: wsDir);
        }
        else if (targetFile != null)
        {
            await OpenFile(targetFile);
        }
    }

    private IHostAdapter EnsureHost()
    {
        if (!hostInjected && host == null)
            host = HostPluginLoader.TryDiscover();
        return host ?? throw new InvalidOperationException("未找到可用的宿主插件。请通过 --host 或环境变量 CSCONFIG_HOST_PLUGIN 指定宿主插件。");
    }

    private void CanOpenDocument(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = !loading && !demo;

    private async void OpenDocument(object sender, ExecutedRoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "打开配置文件", Filter = ChoicesFilter, DefaultExt = ".csconfig",
            InitialDirectory = Path.GetDirectoryName(selectionPath) ?? "" };
        if (dialog.ShowDialog(this) == true) await OpenFile(dialog.FileName);
    }

    private string? ChooseWorkspace()
    {
        var dialog = new OpenFolderDialog { Title = "选择已初始化的 build 目录" };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private async Task OpenFile(string file)
    {
        try
        {
            ConvertedConfig.ValidateUserFilePath(file);
            file = Path.GetFullPath(file);
            if (!File.Exists(file)) throw new FileNotFoundException("找不到配置文件", file);
            if (MayDiscard()) await LoadConfig(null, userFile: file);
        }
        catch (Exception ex) { ReportLoadError($"{file} · {ex.Message}"); }
    }

    private async void RetrySnapshot(object sender, RoutedEventArgs e)
    {
        if (selectionPath != null) await OpenFile(selectionPath);
    }

    private async void NewDocument(object sender, RoutedEventArgs e)
    {
        if (ChooseWorkspace() is string directory && MayDiscard())
            await LoadConfig(null, buildDirectory: directory, newDocument: true);
    }

    private void ReportLoadError(string message)
    {
        if (config == null)
        {
            Status.Foreground = Brushes.Firebrick;
            Status.Text = $"配置加载失败：{message}";
        }
        else
        {
            UpdateStatus();
            MessageBox.Show(this, message, "配置加载失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ChooseSourceRoot(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = host?.Metadata.SourceRootDialogTitle ?? "选择 C# 配置源码目录" };
        if (dialog.ShowDialog(this) != true) return;
        customerRoot = dialog.FolderName;
        Show(detail);
    }

    private async Task LoadConfig(string? path, bool loadExample = false, string? buildDirectory = null, string? userFile = null, bool newDocument = false)
    {
        if (loading) return;
        loading = true;
        IsEnabled = false;
        Status.Text = "正在读取配置描述并求值…";
        try
        {
            IWorkspaceSession? nextWorkspace = null;
            IReadOnlyList<string> warnings = [];
            var next = await Task.Run(() =>
            {
                if (buildDirectory == null && userFile == null)
                {
                    if (loadExample)
                        return AuthoringExampleLoader.Load();
                    var activeHost = EnsureHost();
                    return activeHost.Workspace.LoadCatalog(customerRoot, path);
                }
                var wsHost = EnsureHost();
                if (buildDirectory != null)
                {
                    using var _ = wsHost.Workspace.LockPublication(buildDirectory);
                    nextWorkspace = wsHost.Workspace.Open(buildDirectory);
                    string? effectiveUserFile = userFile ?? (!newDocument && File.Exists(nextWorkspace.UserConfigFile) ? nextWorkspace.UserConfigFile : null);
                    return nextWorkspace.LoadModel(out warnings, effectiveUserFile, loadDefaultUserFile: false);
                }

                nextWorkspace = wsHost.Workspace.OpenForUserFile(userFile!);
                using (nextWorkspace.LockPublication())
                    return nextWorkspace.LoadModel(out warnings, userFile, loadDefaultUserFile: false);
            });
            workspace = nextWorkspace;
            if (workspace != null) customerRoot = workspace.SourceRoot;
            if (config != null) config.Session.Changed -= ModelChanged;
            config = next;
            config.Session.Changed += ModelChanged;
            IndexCatalog(next);
            example = loadExample;
            ExampleButton.Content = example
                ? (host != null ? $"返回 {host.Metadata.DisplayName} 配置" : "返回默认配置")
                : "C# 计算示例";
            BaselineButton.IsEnabled = !example;
            replacingTree = true;
            try { Search.Clear(); }
            finally { replacingTree = false; }
            baseline = path;
            selectionPath = newDocument ? null : userFile ?? workspace?.UserConfigFile;
            SnapshotPanel.Visibility = Visibility.Collapsed;
            SnapshotGrid.ItemsSource = null;
            ShowWarnings(warnings);
            Welcome.Visibility = Visibility.Collapsed;
            WorkspaceTabs.Visibility = Editor.Visibility = Visibility.Visible;
            ConfigTab.IsSelected = true;
            UpdateHardwareView(next.HardwareFacts);
            ExportButton.Visibility = workspace == null ? Visibility.Visible : Visibility.Collapsed;
            ExampleButton.Visibility = demo && host != null ? Visibility.Visible : Visibility.Collapsed;
            BaselineButton.Visibility = demo && host != null ? Visibility.Visible : Visibility.Collapsed;
            WorkspaceButton.Visibility = WorkspaceSaveButton.Visibility = WorkspaceSaveAsButton.Visibility = workspace == null ? Visibility.Collapsed : Visibility.Visible;
            WorkspaceSaveBaselineButton.Visibility = workspace is { BaselineFile.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            lastExport = null;
            modified = false;
            ExportButton.IsEnabled = workspace == null;
            ApplyHostMetadata();
            SourcePanel.IsExpanded = false;
            Filter();
            UpdateRuntimeStatus();
            if (example && menus.Length > 0)
            {
                menus[0].IsExpanded = true;
                RebuildRows(selectEntry: menus[0], preserveScroll: false, forceReplace: true);
                Show(menus[0]);
            }
        }
        catch (Exception ex)
        {
            if (userFile == null) ReportLoadError(ex.Message);
            else
            {
                try
                {
                    var format = host?.ConfigExporter.SymbolFormat;
                    var (product, diagSnapshot) = await Task.Run(() =>
                    {
                        var prod = ConvertedConfig.ReadProductFile(userFile, format);
                        ConvertedConfig.DiagnosticSnapshotFile? diag = null;
                        string? dir = Path.GetDirectoryName(userFile);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            string candidate = Path.Combine(dir, ConvertedConfig.DiagnosticSnapshotFileName);
                            if (File.Exists(candidate))
                            {
                                try { diag = ConvertedConfig.ReadDiagnosticSnapshot(candidate, format); }
                                catch { }
                            }
                        }
                        return (prod, diag);
                    });
                    ShowSnapshot(userFile, product, diagSnapshot, ex.Message);
                }
                catch (Exception readError) { ReportLoadError(readError.Message); }
            }
        }
        finally
        {
            loading = false;
            IsEnabled = true;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void UpdateHardwareView(IHardwareFacts? facts)
    {
        if (facts == null)
        {
            HardwareTab.Visibility = Visibility.Collapsed;
            allLockedRows = [];
            HwDevicesGrid.ItemsSource = null;
            HwAliasesGrid.ItemsSource = null;
            HwDerivedBoardsList.ItemsSource = null;
            HwLockedSymbolsGrid.ItemsSource = null;
            HwLockedSearch.Clear();
            return;
        }

        HardwareTab.Visibility = Visibility.Visible;
        var summary = facts.ViewSummary;
        HwMainBoard.Text = summary?.MainBoardName ?? facts.Identity;
        HwChip.Text = summary?.ChipName is { Length: > 0 } chip ? chip : "（未提供）";
        HwArchitecture.Text = summary?.Architecture is { Length: > 0 } arch ? arch : "（未提供）";
        HwConsole.Text = summary?.ConsoleDevice is { Length: > 0 } con ? con : "（未指定）";
        HwIdentityMeta.Text = $"{facts.SourceLabel}  ·  {facts.Fingerprint}";
        HwAlsoSupport.Text = summary?.AlsoSupportedDrivers is { Count: > 0 } drv ? string.Join(", ", drv) : "（无）";

        var devices = summary?.Devices ?? [];
        HwDevicesGrid.ItemsSource = devices;
        HwDevicesEmpty.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var aliases = (summary?.Aliases ?? [])
            .Select(a => new HardwareAliasRow(
                a.Alias,
                a.Family,
                string.IsNullOrEmpty(a.TargetDevice) ? "（未绑定）" : a.TargetDevice,
                a.IsOptional ? "可选" : "必需"))
            .ToArray();
        HwAliasesGrid.ItemsSource = aliases;
        HwAliasesEmpty.Visibility = aliases.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var derived = (summary?.DerivedBoards ?? [])
            .Select(d => new HardwareDerivedBoardRow(
                $"{d.Name}  ·  控制台: {(string.IsNullOrEmpty(d.ConsoleDevice) ? "（未指定）" : d.ConsoleDevice)}  ·  {d.Source}",
                d.Devices,
                d.Aliases.Select(a => new HardwareAliasRow(
                    a.Alias,
                    a.Family,
                    string.IsNullOrEmpty(a.TargetDevice) ? "（未绑定）" : a.TargetDevice,
                    a.IsOptional ? "可选" : "必需")).ToArray()))
            .ToArray();
        HwDerivedBoardsList.ItemsSource = derived;
        HwDerivedBoardsEmpty.Visibility = derived.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var rows = new List<HardwareLockedRow>(facts.Symbols.Count + facts.Requirements.Count);
        foreach (var s in facts.Symbols.Values)
        {
            string provenance = string.IsNullOrEmpty(s.Source) ? facts.SourceLabel : s.Source;
            rows.Add(new HardwareLockedRow(s.Name, SymbolFormat.FormatSymbol(s.Name), s.Value, "硬件事实", provenance));
        }
        foreach (var r in facts.Requirements.Values)
        {
            if (!r.Required) continue;
            string provenance = r.Reason is { Length: > 0 } reason ? reason : facts.SourceLabel;
            rows.Add(new HardwareLockedRow(r.Symbol, SymbolFormat.FormatSymbol(r.Symbol), "y", "外设运行依赖", provenance));
        }

        allLockedRows = rows.OrderBy(r => r.FormattedSymbol, StringComparer.Ordinal).ToArray();
        HwLockedSearch.Clear();
        HwLockedSymbolsGrid.ItemsSource = allLockedRows;
    }

    private void HwLockedSearchChanged(object sender, TextChangedEventArgs e)
    {
        string query = HwLockedSearch.Text.Trim();
        if (query.Length == 0)
        {
            HwLockedSymbolsGrid.ItemsSource = allLockedRows;
            return;
        }
        HwLockedSymbolsGrid.ItemsSource = allLockedRows
            .Where(r => r.RawSymbol.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.FormattedSymbol.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.Provenance.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private void HwLockedDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (HwLockedSymbolsGrid.SelectedItem is HardwareLockedRow row)
            JumpToLockedSymbol(row.RawSymbol);
    }

    private void JumpToLockedSymbolClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string rawSymbol)
            JumpToLockedSymbol(rawSymbol);
    }

    public bool JumpToLockedSymbol(string rawSymbol)
    {
        if (config == null || string.IsNullOrEmpty(rawSymbol) || !config.HasSymbol(rawSymbol))
            return false;
        string sessionKey = config.Find(rawSymbol).SessionKey;
        if (string.IsNullOrEmpty(sessionKey))
            return false;
        ConfigTab.IsSelected = true;
        return JumpToSessionKey(sessionKey);
    }

    private sealed record SnapshotRow(string Name, string? UserValue, string? EffectiveValue, string Origin, string Reasons);

    private void ShowSnapshot(
        string path,
        ConvertedConfig.ProductFile product,
        ConvertedConfig.DiagnosticSnapshotFile? diagnosticSnapshot,
        string issue)
    {
        if (config != null) config.Session.Changed -= ModelChanged;
        config = null;
        workspace = null;
        modified = false;
        menus = unreachableRoots = items = files = [];
        currentRows = [];
        Tree.ItemsSource = null;
        Show(null);
        UpdateHardwareView(null);
        selectionPath = path;
        Welcome.Visibility = WorkspaceTabs.Visibility = Editor.Visibility = ExportButton.Visibility = Visibility.Collapsed;
        WorkspaceSaveButton.Visibility = WorkspaceSaveAsButton.Visibility = WorkspaceSaveBaselineButton.Visibility = RestorePanel.Visibility = Visibility.Collapsed;
        WorkspaceButton.Visibility = SnapshotPanel.Visibility = Visibility.Visible;
        SnapshotIssue.Text = product.Project is { } project
            ? (host != null
                ? host.Workspace.FormatMissingProjectMessage(project, issue)
                : $"{issue}\n所需内核 {project.Kernel}，应用 {project.Apps}，板配置 {project.Board}")
            : "此配置文件未记录项目身份。请在原注册项目中重新生成带身份的配置文件。";
        Status.Foreground = StatusNormalBrush;
        string boardLabel = product.Project?.Board.ToString() ?? "未绑定项目";
        Status.Text = $"只读配置    ·    {boardLabel}    ·    {path}";
        SnapshotSearch.Clear();
        SnapshotRow[] rows;
        if (diagnosticSnapshot != null)
        {
            rows = diagnosticSnapshot.Symbols.Select(pair => new SnapshotRow(
                pair.Key,
                pair.Value.UserValue ?? "（未指定）",
                pair.Value.EffectiveValue,
                pair.Value.Origin,
                string.Join(Environment.NewLine,
                    (pair.Value.Reasons ?? []).Select(reason => $"{string.Join(", ", reason.Inputs)}  {reason.Location}")))).ToArray();
            RuntimeUpdate.Text = $"已保存 {diagnosticSnapshot.Symbols.Count:N0} 个诊断快照项";
        }
        else
        {
            var list = new List<SnapshotRow>(product.Values.Count + (product.Choices?.Count ?? 0));
            foreach (var (key, val) in product.Values)
            {
                list.Add(new SnapshotRow(
                    key,
                    ConvertedConfig.FormatJsonValueForDisplay(val),
                    "（需恢复项目后求值）",
                    "user",
                    ""));
            }
            if (product.Choices != null)
            {
                foreach (var (groupKey, selected) in product.Choices)
                {
                    list.Add(new SnapshotRow(
                        groupKey,
                        selected,
                        "（需恢复项目后求值）",
                        "choice",
                        ""));
                }
            }
            rows = list.ToArray();
            RuntimeUpdate.Text = $"已保存 {rows.Length:N0} 个用户配置项";
        }
        SnapshotGrid.ItemsSource = rows;
        RuntimeUpdate.ToolTip = null;
    }

    private void SnapshotSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (SnapshotGrid?.ItemsSource == null) return;
        string query = SnapshotSearch.Text.Trim();
        SnapshotGrid.Items.Filter = query.Length == 0 ? null : item => item is SnapshotRow row &&
            (row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Origin.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.Reasons.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private long structureVersion;

    private void IndexCatalog(ConvertedConfig next)
    {
        structureVersion = next.StructureVersion;
        menus = next.Roots.Select(n => Menu(n, [])).ToArray();
        unreachableRoots = next.UnreachableDeclarations.Select(n => Menu(n, [])).ToArray();
        items = Flatten(menus).Concat(Flatten(unreachableRoots)).ToArray();
        var bySource = items.Where(x => !string.IsNullOrEmpty(x.Source)).ToLookup(x => x.Source!);
        files = next.Sources.Union(bySource.Select(group => group.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(file =>
            new CatalogEntry(FormatSourceDisplay(file), null, file, bySource[file].ToArray())).ToArray();
        var unreachable = next.UnreachableSources.ToHashSet(StringComparer.Ordinal);
        if (unreachable.Count > 0)
        {
            var unreachFiles = files.Where(f => f.Source is not null && unreachable.Contains(f.Source))
                .Select(f => new CatalogEntry(f.Title, null, f.Source, f.Children)).ToArray();
            var group = new CatalogEntry("未接入当前根菜单的配置文件", null, null, unreachFiles);
            foreach (var uf in unreachFiles) uf.Parent = group;
            menus = [.. menus, group];
        }
    }

    private void ModelChanged(object? sender, EventArgs args)
    {
        if (config == null) return;
        if (structureVersion != config.StructureVersion)
        {
            var selected = detail?.Node;
            bool expanded = detail?.IsExpanded == true;
            IndexCatalog(config);
            Filter(selected, expanded);
        }
        RefreshValues();
        UpdateRuntimeStatus();
    }

    private void UpdateRuntimeStatus()
    {
        if (config == null) return;
        var update = config.Session.LastUpdate;
        RuntimeUpdate.Text = $"会话字段 {config.Session.FieldCount:N0} 项    ·    最近一次会话求值 {update.Evaluated.Count:N0} 项    ·    变化 {update.Changed.Count:N0} 项    ·    移除 {update.Removed.Count:N0} 项";
        RuntimeUpdate.ToolTip = string.Join(Environment.NewLine, update.Changed.Concat(update.Removed).Take(30));
    }

    private static CatalogEntry Menu(ConfigNode node, IReadOnlyList<ConfigNode> owners)
    {
        string title = string.IsNullOrWhiteSpace(node.Prompt) ? node.Name ?? node.Kind : node.Prompt;
        if (!string.IsNullOrWhiteSpace(node.Name) && title != node.Name) title += "  ·  " + node.Name;
        if (node.OptionOwner != null) owners = [.. owners, node];
        IEnumerable<ConfigNode> children = node.Children;
        if (node.Kind == "choice" && !node.IsValueChoice)
            children = children.SelectMany(child => node.Options.Contains(child) ? child.Children : [child]);
        var childEntries = children.Select(n => Menu(n, owners)).ToArray();
        var entry = new CatalogEntry(title, node, node.Source, childEntries) { OptionAncestors = owners };
        foreach (var child in childEntries) child.Parent = entry;
        return entry;
    }

    private static IEnumerable<CatalogEntry> Flatten(IEnumerable<CatalogEntry> entries)
    {
        foreach (var entry in entries)
        {
            yield return entry;
            foreach (var child in Flatten(entry.Children)) yield return child;
        }
    }

    private static bool UpdateVisibility(IReadOnlyList<CatalogEntry> siblings, bool showHidden)
    {
        int count = siblings.Count;
        if (count == 0) return false;

        for (int i = 0; i < count; i++)
        {
            var entry = siblings[i];
            if (!entry.InSelectedBranch)
            {
                entry.CachedHasChildren = false;
                entry.CachedVisible = false;
                continue;
            }
            var children = entry.VisibleChildren();
            bool hasVisChild = children.Count > 0 && UpdateVisibility(children, showHidden);
            entry.CachedHasChildren = !entry.IsComment && hasVisChild;

            if (entry.Node is { Kind: "comment" } comment)
            {
                if (!comment.Visible && !showHidden)
                    entry.CachedVisible = false;
                else if (showHidden || comment.HasOwnCondition || comment.IsHardwareSummary)
                    entry.CachedVisible = true;
                else
                    entry.CachedVisible = false;
            }
            else
            {
                entry.CachedVisible = showHidden || (entry.Node?.Visible ?? hasVisChild);
            }
        }

        if (!showHidden)
        {
            for (int i = 0; i < count; i++)
            {
                var entry = siblings[i];
                if (!entry.InSelectedBranch) continue;
                if (entry.Node is not { Kind: "comment", Visible: true, HasOwnCondition: false, IsHardwareSummary: false } banner)
                    continue;
                bool sectionHasVisible = false;
                for (int j = i + 1; j < count; j++)
                {
                    var sib = siblings[j];
                    if (sib.Node != null && !sib.Node.SharesCommentScopeWith(banner))
                        break;
                    if (sib.Node is { Kind: "comment", HasOwnCondition: false, IsHardwareSummary: false })
                        break;
                    if (sib.CachedVisible)
                    {
                        sectionHasVisible = true;
                        break;
                    }
                }
                entry.CachedVisible = sectionHasVisible;
            }
        }

        for (int i = 0; i < count; i++)
            if (siblings[i].CachedVisible) return true;
        return false;
    }

    private CatalogRow[] BuildRows(bool showHidden, string rawQuery, bool byFile, out int matchedFileCount)
    {
        matchedFileCount = 0;
        UpdateVisibility(unreachableRoots, showHidden);
        UpdateVisibility(menus, showHidden);

        string query = rawQuery;
        string prefix = SymbolFormat.Prefix;
        if (!string.IsNullOrEmpty(prefix) && query.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && query.Length > prefix.Length)
            query = query[prefix.Length..];

        var list = new List<CatalogRow>(256);
        if (byFile)
        {
            foreach (var file in files)
            {
                var matchedChildren = query.Length == 0
                    ? file.Children.Where(c => c.CachedVisible).ToArray()
                    : file.Children.Where(c => c.CachedVisible && c.Matches(query)).ToArray();
                bool fileMatches = query.Length > 0 && file.Matches(query);
                if (!showHidden && matchedChildren.Length == 0 && !fileMatches) continue;
                if (query.Length > 0 && matchedChildren.Length == 0 && !fileMatches) continue;

                matchedFileCount++;
                bool hasChildren = matchedChildren.Length > 0;
                var fileRow = new CatalogRow
                {
                    Entry = file,
                    ParentRow = null,
                    Depth = 0,
                    HasChildren = hasChildren && query.Length == 0
                };
                list.Add(fileRow);
                if (hasChildren && (file.IsExpanded || query.Length > 0))
                {
                    foreach (var child in matchedChildren)
                        list.Add(new CatalogRow { Entry = child, ParentRow = fileRow, Depth = 1, HasChildren = false });
                }
            }
            return list.ToArray();
        }

        if (query.Length > 0)
        {
            foreach (var entry in items)
            {
                if (!entry.CachedVisible || !entry.Matches(query)) continue;
                list.Add(new CatalogRow { Entry = entry, ParentRow = null, Depth = 0, HasChildren = false });
            }
            return list.ToArray();
        }

        void Emit(IReadOnlyList<CatalogEntry> level, int depth, CatalogRow? parentRow)
        {
            for (int i = 0; i < level.Count; i++)
            {
                var entry = level[i];
                if (!entry.CachedVisible) continue;
                var row = new CatalogRow
                {
                    Entry = entry,
                    ParentRow = parentRow,
                    Depth = depth,
                    HasChildren = entry.CachedHasChildren
                };
                list.Add(row);
                if (entry.CachedHasChildren && entry.IsExpanded)
                    Emit(entry.VisibleChildren(), depth + 1, row);
            }
        }
        Emit(menus, 0, null);
        return list.ToArray();
    }

    private static bool SameRows(CatalogRow[] a, CatalogRow[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!ReferenceEquals(a[i].Entry, b[i].Entry) ||
                a[i].Depth != b[i].Depth ||
                a[i].HasChildren != b[i].HasChildren ||
                a[i].IsExpanded != b[i].IsExpanded)
                return false;
        }
        return true;
    }

    private void UpdateCountText(bool hasQuery, bool byFile, int rowCount, int matchedFileCount)
    {
        if (!hasQuery)
            Count.Text = $"{(byFile ? files.Length : items.Length):N0} {(byFile ? "个源文件" : "个节点")}";
        else
            Count.Text = $"{(byFile ? matchedFileCount : rowCount):N0} {(byFile ? "个源文件" : "个匹配节点")}";
    }

    private ScrollViewer? GetTreeScrollViewer() => FindDescendant<ScrollViewer>(Tree);

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root == null) return null;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? current, DependencyObject? stopAt = null) where T : DependencyObject
    {
        for (; current != null && !ReferenceEquals(current, stopAt); current = VisualTreeHelper.GetParent(current))
            if (current is T match) return match;
        return null;
    }

    private void RebuildRows(CatalogEntry? selectEntry, bool preserveScroll, bool scrollIntoView = false, bool forceReplace = false)
    {
        if (config == null) return;
        bool showHidden = ShowHidden.IsChecked == true;
        bool byFile = Grouping.SelectedIndex == 1;
        string rawQuery = Search.Text.Trim();
        var nextRows = BuildRows(showHidden, rawQuery, byFile, out int matchedFileCount);
        static CatalogRow? FindRow(CatalogRow[] rows, CatalogEntry? target) => target == null ? null
            : rows.FirstOrDefault(r => ReferenceEquals(r.Entry, target))
              ?? (target.Node?.SessionKey is { Length: > 0 } key
                  ? rows.FirstOrDefault(r => r.Node?.SessionKey == key)
                  : null);

        if (!forceReplace && SameRows(currentRows, nextRows))
        {
            var existingRow = FindRow(currentRows, selectEntry);
            if (!ReferenceEquals(Tree.SelectedItem, existingRow))
            {
                replacingTree = true;
                try { Tree.SelectedItem = existingRow; }
                finally { replacingTree = false; }
            }
            if (scrollIntoView && existingRow != null)
                Tree.ScrollIntoView(existingRow);
            UpdateCountText(rawQuery.Length > 0, byFile, currentRows.Length, matchedFileCount);
            return;
        }

        var selectedRow = FindRow(nextRows, selectEntry);
        var scrollViewer = preserveScroll ? GetTreeScrollViewer() : null;
        double savedVerticalOffset = scrollViewer?.VerticalOffset ?? 0;

        currentRows = nextRows;
        replacingTree = true;
        try
        {
            Tree.ItemsSource = currentRows;
            Tree.SelectedItem = selectedRow;
        }
        finally { replacingTree = false; }

        UpdateCountText(rawQuery.Length > 0, byFile, currentRows.Length, matchedFileCount);

        if (preserveScroll && scrollViewer != null)
        {
            Tree.UpdateLayout();
            scrollViewer.ScrollToVerticalOffset(savedVerticalOffset);
        }
        else if (scrollIntoView && selectedRow != null)
        {
            Tree.UpdateLayout();
            Tree.ScrollIntoView(selectedRow);
        }
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (config != null && !loading && !replacingTree) Filter();
    }

    private void Filter(ConfigNode? restore = null, bool expanded = false)
    {
        CatalogEntry? restored = null;
        bool Restore(CatalogEntry entry)
        {
            if (restore == null || !entry.InSelectedBranch) return false;
            if (ReferenceEquals(entry.Node, restore) || (restore.SessionKey.Length != 0 && entry.Node?.SessionKey == restore.SessionKey))
            {
                restored = entry;
                entry.IsExpanded = expanded;
                return true;
            }
            if (!entry.Children.Any(Restore)) return false;
            return entry.IsExpanded = true;
        }
        if (restore != null) _ = menus.Any(Restore);
        RebuildRows(selectEntry: restored, preserveScroll: false, scrollIntoView: restored != null, forceReplace: true);
        Show(restored);
        UpdateStatus();
    }

    public void SetExpanded(CatalogEntry entry, bool expanded)
    {
        entry.IsExpanded = expanded;
        RebuildRows(selectEntry: detail, preserveScroll: true);
    }

    private void FocusSelectedListBoxItem()
    {
        if (Tree.SelectedItem == null) return;
        Tree.UpdateLayout();
        if (Tree.ItemContainerGenerator.ContainerFromItem(Tree.SelectedItem) is ListBoxItem item)
            item.Focus();
        else
            Tree.Focus();
    }

    private void ExpanderClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not CatalogRow row || !row.HasChildren) return;
        row.Entry.IsExpanded = !row.Entry.IsExpanded;
        RebuildRows(selectEntry: row.Entry, preserveScroll: true);
        if (!ReferenceEquals(detail, row.Entry)) Show(row.Entry);
        FocusSelectedListBoxItem();
    }

    private void TreeItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not ListBoxItem item) return;
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject, item) != null) return;
        if (item.DataContext is not CatalogRow { HasChildren: true } row) return;
        e.Handled = true;
        row.Entry.IsExpanded = !row.Entry.IsExpanded;
        RebuildRows(selectEntry: row.Entry, preserveScroll: true);
        if (!ReferenceEquals(detail, row.Entry)) Show(row.Entry);
        FocusSelectedListBoxItem();
    }

    private void TreePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || Tree.SelectedItem is not CatalogRow row) return;
        switch (e.Key)
        {
            case Key.Right:
                if (row.HasChildren && !row.IsExpanded)
                {
                    e.Handled = true;
                    row.Entry.IsExpanded = true;
                    RebuildRows(selectEntry: row.Entry, preserveScroll: true);
                    FocusSelectedListBoxItem();
                }
                else if (row.HasChildren && row.IsExpanded)
                {
                    e.Handled = true;
                    int idx = Tree.SelectedIndex;
                    if (idx >= 0 && idx + 1 < currentRows.Length && ReferenceEquals(currentRows[idx + 1].ParentRow, row))
                    {
                        Tree.SelectedIndex = idx + 1;
                        Tree.ScrollIntoView(currentRows[idx + 1]);
                        FocusSelectedListBoxItem();
                    }
                }
                break;

            case Key.Left:
                if (row.HasChildren && row.IsExpanded)
                {
                    e.Handled = true;
                    row.Entry.IsExpanded = false;
                    RebuildRows(selectEntry: row.Entry, preserveScroll: true);
                    FocusSelectedListBoxItem();
                }
                else if (row.ParentRow is { } parent)
                {
                    e.Handled = true;
                    Tree.SelectedItem = parent;
                    Tree.ScrollIntoView(parent);
                    FocusSelectedListBoxItem();
                }
                break;

            case Key.Return:
                if (row.HasChildren)
                {
                    e.Handled = true;
                    row.Entry.IsExpanded = !row.Entry.IsExpanded;
                    RebuildRows(selectEntry: row.Entry, preserveScroll: true);
                    FocusSelectedListBoxItem();
                }
                break;
        }
    }

    private void Selected(object sender, SelectionChangedEventArgs e)
    {
        if (!replacingTree) Show((Tree.SelectedItem as CatalogRow)?.Entry);
    }

    private void Show(CatalogEntry? entry)
    {
        ResetCopyButtons();
        ConfigNode? node = entry?.Node;
        if (node?.Kind == "menu" && !ReferenceEquals(node, detail?.Node)) SourcePanel.IsExpanded = false;
        detail = entry;
        string query = Search.Text.Trim();
        string prefix = SymbolFormat.Prefix;
        if (!string.IsNullOrEmpty(prefix) && query.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            query = query[prefix.Length..];
        sourceNode = query.Length == 0 ? node : node?.Options.FirstOrDefault(option => string.Equals(option.Name, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(option.Prompt, query, StringComparison.OrdinalIgnoreCase)) ?? node;
        string? effectiveSource = sourceNode?.Source ?? entry?.Source;
        bool isVirtualSource = IsVirtualSource(effectiveSource);
        bool plainMenu = node?.Kind == "menu";
        bool isComment = node?.Kind == "comment";
        Kind.Visibility = State.Visibility = plainMenu ? Visibility.Collapsed : Visibility.Visible;
        SourcePanel.Visibility = effectiveSource is null || isVirtualSource ? Visibility.Collapsed : Visibility.Visible;
        if (isVirtualSource) SourcePanel.IsExpanded = false;
        bool hasOrigin = host != null && !example;
        OriginalTab.Visibility = hasOrigin ? Visibility.Visible : Visibility.Collapsed;
        OriginalTab.IsEnabled = hasOrigin && customerRoot != null;
        if (!OriginalTab.IsEnabled) ConvertedTab.IsSelected = true;
        if (SourcePanel.IsExpanded && SourcePanel.Visibility == Visibility.Visible) ShowSource();
        Kind.Text = isComment ? "分段注释"
            : node?.Kind.ToUpperInvariant() ?? (entry is null
                ? (host?.Metadata.DisplayName ?? "配置")
                : IsVirtualSource(entry.Source) ? "虚拟来源" : "源文件");
        Heading.Text = node is null ? entry?.Title ?? "配置目录" : string.IsNullOrEmpty(node.Prompt) ? node.Name ?? node.Kind : node.Prompt;
        CopyTitleButton.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
        string fullMacro = !string.IsNullOrEmpty(node?.Name) ? SymbolFormat.FormatSymbol(node.Name) : "";
        Symbol.Text = fullMacro;
        SymbolPanel.Visibility = fullMacro.Length == 0 || plainMenu || isComment ? Visibility.Collapsed : Visibility.Visible;
        var field = node?.SessionKey is string key ? config?.Session.Find(key) : null;
        Breadcrumb.Text = field == null ? "" : string.Join("  ›  ", field.Path);
        Breadcrumb.Visibility = string.IsNullOrEmpty(Breadcrumb.Text) ? Visibility.Collapsed : Visibility.Visible;

        string? symSource = string.Equals(effectiveSource, "@hardware/symbols", StringComparison.Ordinal)
            ? ResolveHardwareProvenance(node?.Name, config?.HardwareFacts)
            : null;
        string? displaySource = symSource ?? (effectiveSource != null ? FormatSourceDisplay(effectiveSource) : null);
        Location.Text = displaySource ?? workspace?.SourceSummary ?? customerRoot ?? "已加载编译的 C# 配置";
        if (symSource == null && !isVirtualSource && sourceNode?.CsLine > 0) Location.Text += $"   ·   第 {sourceNode.CsLine} 行";

        Fields.Bind(node, EditValue, UpdateStatus, config?.Session);
        Fields.Refresh(ShowHidden.IsChecked == true, config?.ModulesEnabled ?? false);
        State.Text = "";
        UpdateNodeState();
        HelpTitle.Text = string.IsNullOrWhiteSpace(node?.Help) ? "" : "配置帮助";
        Help.Text = plainMenu && string.IsNullOrWhiteSpace(node?.Help) ? "在左侧展开菜单，选择要查看或编辑的配置项。" : node?.Help ?? "";
        HelpTitle.Visibility = string.IsNullOrEmpty(HelpTitle.Text) ? Visibility.Collapsed : Visibility.Visible;
        if (entry is null && config is not null)
        {
            State.Text = $"共载入 {items.Length:N0} 个配置和菜单节点。展开左侧菜单，或搜索配置名称。";
            if (config.Diagnostics.Count != 0)
            {
                HelpTitle.Visibility = Visibility.Visible;
                HelpTitle.Text = $"求值诊断（{config.Diagnostics.Count:N0}）";
                Help.Text = string.Join(Environment.NewLine, config.Diagnostics);
            }
        }
        if (node is null && entry?.Source is string file)
        {
            State.Text = IsVirtualSource(file)
                ? $"此列表显示自动合成的 {entry.Children.Count:N0} 个节点。"
                : config!.UnreachableSources.Contains(file)
                    ? "该文件未接入当前配置树，可展开上方源码对照。"
                    : $"此列表显示该文件中的 {entry.Children.Count:N0} 个节点。";
        }
        if (!loading && config != null)
            UpdateStatus();
    }

    private static bool IsVirtualSource(string? source) =>
        !string.IsNullOrEmpty(source) && source[0] == '@';

    private static string FormatSourceDisplay(string source) => source switch
    {
        "@hardware/symbols" => "硬件约束（自动合成）",
        "@directory/menu" => "目录菜单（自动合成）",
        "@hardware/summary" => "硬件摘要（自动合成）",
        _ when IsVirtualSource(source) => $"自动合成（{source}）",
        _ => source
    };

    private static string? ResolveHardwareProvenance(string? symbolName, IHardwareFacts? facts)
    {
        if (string.IsNullOrEmpty(symbolName) || facts == null)
            return null;
        if (facts.Symbols.TryGetValue(symbolName, out var symFact) && !string.IsNullOrEmpty(symFact.Source))
            return symFact.Source;
        if (facts.Requirements.TryGetValue(symbolName, out var reqFact) && reqFact.Sources.Count > 0)
        {
            string joined = string.Join(", ", reqFact.Sources.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (joined.Length > 0)
                return joined;
        }
        return null;
    }

    private void ExpandSource(object sender, RoutedEventArgs e) => ShowSource();

    private string? ResolveSource(string key) => Path.IsPathFullyQualified(key) ? key : workspace != null ? workspace.ResolveSource(key) :
        customerRoot == null ? null : Path.Combine(customerRoot, key);

    private void ShowSource()
    {
        if ((sourceNode?.Source ?? detail?.Source) is not string source || IsVirtualSource(source))
        {
            SourcePanel.Visibility = Visibility.Collapsed;
            SourcePanel.IsExpanded = false;
            return;
        }
        ConvertedTab.Header = Path.GetFileName(source);
        string? path = ResolveSource(source);
        bool available = File.Exists(path);
        LocateSource.Visibility = available || workspace != null ? Visibility.Collapsed : Visibility.Visible;
        if (available) ShowLines(Converted, path!, sourceNode?.CsLine ?? 0);
        else Converted.Text = workspace == null ? "选择包含该 C# 文件的源码目录即可查看声明。" : $"工作区中找不到源码文件 {path ?? source}。";
        if (OriginalTab.IsSelected) ShowOriginal();
    }

    private void OriginalSelected(object sender, RoutedEventArgs e) => ShowOriginal();

    private void ShowOriginal()
    {
        if (host == null || (sourceNode?.Source ?? detail?.Source) is not string source || IsVirtualSource(source) || customerRoot is null || !OriginalTab.IsSelected) return;
        string? original = host.SourceOrigins.OriginalSource(source);
        string? path = original == null ? null : ResolveSource(original);
        if (!File.Exists(path))
        {
            OriginalPath.Text = "没有可用的迁移原文。";
            Original.Clear();
            return;
        }
        int line = sourceNode is { CsLine: > 0 } node && host.SourceOrigins.MatchesSource(source, ResolveSource)
            ? host.SourceOrigins.OriginalLine(source, node.CsLine) : 0;
        OriginalPath.Text = original + (sourceNode is null ? "" : line > 0 ? $"   ·   第 {line} 行" : "   ·   无对应行");
        ShowLines(Original, path!, line);
    }

    private static void ShowLines(TextBox field, string path, int line)
    {
        try
        {
            string[] lines = File.ReadAllLines(path);
            int start = Math.Max(0, line - 4);
            field.Text = string.Join(Environment.NewLine, lines.Skip(start).Take(line > 0 ? 50 : int.MaxValue)
                .Select((text, i) => $"{(start + i + 1 == line ? "›" : " ")}{start + i + 1,4}  {text}"));
            field.ScrollToHome();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { field.Text = ex.Message; }
    }

    private void UpdateNodeState()
    {
        SelectorLinks.Children.Clear();
        SelectorLinks.Visibility = Visibility.Collapsed;
        if (detail?.Node is not { } node) return;
        if (node.Kind == "comment")
        {
            State.Text = node.Visible
                ? "分段注释标题（仅用于归类下方选项，本身不是配置项）"
                : $"分段注释标题（当前未显示：{node.Reason}）";
            return;
        }
        State.Text = string.Join("   ·   ", new[] { node.Type,
            node.Kind is "choice" or "menu" ? "" : node.Editable ? "可编辑" : node.Visible ? "只读" : "当前不可用", node.Reason
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (config?.Session.Find(node.SessionKey) is not { } field)
        {
            if (node.Kind == "menu" && config?.Session.FindItem(node.SessionKey) is { } menu)
            {
                string menuAccess = menu.IsReadOnly
                    ? (node.ReadOnlyReason.Length > 0 ? $"只读 · {node.ReadOnlyReason}" : "只读")
                    : "可编辑";
                State.Text = $"{(node.Visible ? "可见" : "已隐藏")}    ·    {(node.IsActive ? "生效" : "未生效")}    ·    {menuAccess}";
            }
            return;
        }
        string user = field.UserValue ?? "使用默认值";
        if (node.Type == "bool" && bool.TryParse(user, out bool bit)) user = bit ? "y" : "n";
        string effective = node.Value;
        if (field.Kind == FieldKind.Choice)
        {
            effective = field.DisplayValue;
            user = field.Options.FirstOrDefault(option => option.Key == field.UserValue)?.Label ?? user;
        }
        string accessText = !field.IsReadOnly ? "可编辑"
            : (node.ReadOnlyReason.Length > 0 ? $"只读 · {node.ReadOnlyReason}" : "只读");
        State.Text = $"{(field.IsVisible ? "可见" : "已隐藏")}    ·    {(node.IsActive ? "生效" : "未生效")}    ·    {accessText}" +
            $"\n用户选择  {user}    ·    有效值  {(node.IsActive ? effective : "未参与配置")}";
        if (node.Name != null &&
            config.HardwareFacts?.Symbols.TryGetValue(node.Name, out var symFact) == true &&
            !string.IsNullOrEmpty(symFact.Source) &&
            !string.Equals(symFact.Source, config.HardwareFacts.SourceLabel, StringComparison.Ordinal))
        {
            State.Text += $"\n硬件来源  {symFact.Source}";
        }
        if (!field.IsVisible)
        {
            if (field.RequiredBy.Count != 0) State.Text += $"\n要求来源  {string.Join("、", field.RequiredBy)}";
            if (node.Reason.Length > 0) State.Text += $"\n{node.Reason}";
        }
        if (field.IsReadOnly)
        {
            foreach (var sel in node.ActiveSelectors.Where(s => !string.IsNullOrEmpty(s.TargetSessionKey)))
            {
                string formattedSym = sel.FormattedSymbol ?? SymbolFormat.FormatSymbol(sel.Symbol);
                var jumpBtn = new Button
                {
                    Content = $"跳转至控制项：{sel.NavigationLabel} ({formattedSym}) ↗",
                    Tag = sel.TargetSessionKey,
                    Padding = new Thickness(10, 4, 10, 4),
                    Margin = new Thickness(0, 2, 8, 2),
                    FontSize = 12.5,
                    ToolTip = $"在左侧配置树中定位并选中 {sel.DisplayText}"
                };
                AutomationProperties.SetAutomationId(jumpBtn, "jump-" + sel.Symbol);
                string targetKey = sel.TargetSessionKey!;
                jumpBtn.Click += (_, _) => JumpToSessionKey(targetKey);
                SelectorLinks.Children.Add(jumpBtn);
            }
            if (SelectorLinks.Children.Count > 0)
                SelectorLinks.Visibility = Visibility.Visible;
        }
    }

    private void ResetCopyButtons()
    {
        copyFeedbackTimer?.Stop();
        CopyTitleButton.Content = "复制名称";
        CopyMacroButton.Content = "复制宏名";
    }

    private void CopyWithFeedback(string text, Button? feedbackButton)
    {
        if (string.IsNullOrEmpty(text)) return;
        LastCopiedText = text;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: false);
                break;
            }
            catch (COMException)
            {
                Thread.Sleep(5);
            }
        }
        ResetCopyButtons();
        if (feedbackButton != null)
        {
            feedbackButton.Content = "✓ 已复制";
            copyFeedbackTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
            copyFeedbackTimer.Tick -= OnCopyTimerTick;
            copyFeedbackTimer.Tick += OnCopyTimerTick;
            copyFeedbackTimer.Start();
        }
    }

    private void OnCopyTimerTick(object? sender, EventArgs e) => ResetCopyButtons();

    private void CopyHeadingClick(object sender, RoutedEventArgs e)
    {
        if (detail == null) return;
        CopyWithFeedback(Heading.Text, CopyTitleButton);
    }

    private void CopyMacroClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(detail?.Node?.Name)) return;
        CopyWithFeedback(SymbolFormat.FormatSymbol(detail.Node.Name), CopyMacroButton);
    }

    private void CanCopyFromTree(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = detail != null;

    private void CopyFromTree(object sender, ExecutedRoutedEventArgs e)
    {
        if (detail == null) return;
        if (!string.IsNullOrEmpty(detail.Node?.Name))
            CopyWithFeedback(SymbolFormat.FormatSymbol(detail.Node.Name), CopyMacroButton);
        else
            CopyWithFeedback(Heading.Text, CopyTitleButton);
    }

    private void TreeRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject, Tree) is { } item)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    private void TreeContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (detail == null)
        {
            e.Handled = true;
            return;
        }
        if (detail.Node?.Name is { Length: > 0 } macroName)
        {
            TreeCopyMacroMenuItem.Visibility = Visibility.Visible;
            TreeCopyMacroMenuItem.Header = $"复制宏名 ({SymbolFormat.FormatSymbol(macroName)})";
        }
        else
        {
            TreeCopyMacroMenuItem.Visibility = Visibility.Collapsed;
            TreeCopyMacroMenuItem.Header = "复制宏名";
        }
    }

    public bool JumpToSessionKey(string sessionKey)
    {
        if (string.IsNullOrEmpty(sessionKey) || config == null) return false;
        var path = new List<CatalogEntry>();
        bool FindPath(IReadOnlyList<CatalogEntry> level)
        {
            for (int i = 0; i < level.Count; i++)
            {
                var entry = level[i];
                if (!entry.InSelectedBranch) continue;
                path.Add(entry);
                if (entry.Node?.SessionKey == sessionKey) return true;
                if (FindPath(entry.VisibleChildren())) return true;
                path.RemoveAt(path.Count - 1);
            }
            return false;
        }
        if (!FindPath(menus)) return false;

        for (int i = 0; i < path.Count - 1; i++)
            path[i].IsExpanded = true;
        var target = path[^1];

        replacingTree = true;
        try
        {
            if (Grouping.SelectedIndex != 0) Grouping.SelectedIndex = 0;
            if (Search.Text.Length != 0) Search.Clear();
            if (ShowHidden.IsChecked != true && path.Any(e => e.Node is { Visible: false }))
                ShowHidden.IsChecked = true;
        }
        finally { replacingTree = false; }

        RebuildRows(selectEntry: target, preserveScroll: false, scrollIntoView: true);
        Show(target);
        FocusSelectedListBoxItem();
        return true;
    }

    private void VisibilityChanged(object sender, RoutedEventArgs e)
    {
        RefreshValues();
    }

    private void RefreshValues()
    {
        UpdateNodeState();
        RebuildRows(selectEntry: detail, preserveScroll: true);
        Fields.Refresh(ShowHidden.IsChecked == true, config?.ModulesEnabled ?? false);
    }

    private string? EditValue(ConfigNode node, string value)
    {
        if (config?.Session.Find(node.SessionKey) is not { IsReadOnly: false }) return "当前不可编辑。";
        try
        {
            config.Session.Edit(node.SessionKey, value);
            modified = true;
            lastExport = null;
            CommandManager.InvalidateRequerySuggested();
            return null;
        }
        catch (Exception ex)
        {
            RefreshValues();
            string target = !string.IsNullOrEmpty(node.Name) ? node.Name : (!string.IsNullOrEmpty(node.Prompt) ? node.Prompt : node.Kind);
            return $"无法应用 {target} = {value}。{ex.Message}";
        }
    }

    private async void ToggleExample(object sender, RoutedEventArgs e)
    {
        if (demo && MayDiscard()) await LoadConfig(null, !example);
    }

    private async void OpenBaseline(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = host?.Metadata.BaselineDialogTitle ?? "选择基线配置文件",
            Filter = host?.Metadata.BaselineDialogFilter ?? "所有文件|*.*"
        };
        if (dialog.ShowDialog(this) == true && MayDiscard()) await LoadConfig(dialog.FileName);
    }

    private void OpenChoices(object sender, RoutedEventArgs e)
    {
        if (config is null) return;
        var dialog = new OpenFileDialog { Filter = ChoicesFilter, Title = "打开配置选择" };
        if (dialog.ShowDialog(this) != true || !MayDiscard()) return;
        try
        {
            config.Session.Load(dialog.FileName);
            var warnings = config.Session.RestoreWarnings;
            selectionPath = dialog.FileName;
            modified = false;
            lastExport = null;
            ShowWarnings(warnings);
            RefreshValues();
            Show(detail);
            UpdateStatus();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "打开选择失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void ShowWarnings(IReadOnlyList<string> warnings)
    {
        RestoreMessages.Text = string.Join(Environment.NewLine, warnings);
        RestorePanel.Header = $"恢复选择时有 {warnings.Count} 条兼容提示";
        RestorePanel.Visibility = warnings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RestorePanel.IsExpanded = warnings.Count != 0;
    }

    private void CanSaveWorkspace(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = config != null && (workspace != null || demo) && !loading && Fields.Valid &&
            (modified || RestorePanel.IsVisible || selectionPath == null || !File.Exists(selectionPath));

    private void CanSaveWorkspaceAs(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = config != null && (workspace != null || demo) && !loading && Fields.Valid;

    private void SaveWorkspace(object sender, ExecutedRoutedEventArgs e)
    {
        if (selectionPath == null) SaveChoices(sender, e);
        else SaveDocument(selectionPath);
    }

    private void SaveChoices(object sender, RoutedEventArgs e)
    {
        if (config is null || !Fields.Valid) return;
        string name = selectionPath == null ? "choices" : Path.GetFileNameWithoutExtension(selectionPath);
        if (RestorePanel.IsVisible) name += "-current";
        var dialog = new SaveFileDialog { Filter = ChoicesFilter, DefaultExt = ".csconfig", FileName = name + ".csconfig",
            Title = "另存配置选择", InitialDirectory = Path.GetDirectoryName(selectionPath) ?? workspace?.WorkspaceDirectory ?? "" };
        if (dialog.ShowDialog(this) == true) SaveDocument(dialog.FileName);
    }

    private void SaveBaselineClick(object sender, RoutedEventArgs e)
    {
        if (config is null || workspace is null || !Fields.Valid) return;
        string? defaultPath = workspace.BaselineFile;
        string defaultName = !string.IsNullOrEmpty(defaultPath)
            ? Path.GetFileNameWithoutExtension(defaultPath) + ".csconfig"
            : "baseline.csconfig";
        var dialog = new SaveFileDialog
        {
            Filter = ChoicesFilter,
            DefaultExt = ".csconfig",
            FileName = defaultName,
            Title = "保存为板级默认基线",
            InitialDirectory = !string.IsNullOrEmpty(defaultPath)
                ? Path.GetDirectoryName(defaultPath) ?? workspace.WorkspaceDirectory
                : workspace.WorkspaceDirectory
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var publication = workspace.LockPublication();
            workspace.SaveBaseline(config, dialog.FileName);
            Status.Foreground = StatusNormalBrush;
            Status.Text = $"已保存板级默认基线  {dialog.FileName}";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "保存基线失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void SaveDocument(string path)
    {
        if (config is null || !Fields.Valid) return;
        try
        {
            if (workspace != null) workspace.SaveUserConfig(config, path);
            else if (demo) config.Session.Save(path);
            else throw new InvalidOperationException("保存前需要恢复已注册的项目定义。");
            selectionPath = path;
            modified = false;
            RestorePanel.Visibility = Visibility.Collapsed;
            CommandManager.InvalidateRequerySuggested();
            UpdateStatus();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "保存选择失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void Export(object sender, RoutedEventArgs e)
    {
        if (config is null || !Fields.Valid || workspace != null) return;
        try
        {
            string defaultHeader = host?.Metadata.DefaultHeaderFileName ?? "csconfig.h";
            var dialog = new SaveFileDialog
            {
                Title = "导出当前求值结果",
                FileName = defaultHeader,
                Filter = host?.Metadata.HeaderDialogFilter ?? "C 头文件|*.h"
            };
            if (dialog.ShowDialog(this) != true) return;
            if (host != null)
            {
                host.ConfigExporter.Export(config, new ConfigExportOptions(dialog.FileName));
            }
            else
            {
                config.Session.ExportEffective(dialog.FileName);
            }
            lastExport = dialog.FileName;
            UpdateStatus();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void UpdateStatus()
    {
        Status.Foreground = StatusNormalBrush;
        Status.Text = workspace != null ? $"板配置  {workspace.Profile}" : example ? "C# 计算示例" : $"基线  {baseline ?? "C# 配置默认值"}";
        if (selectionPath != null) Status.Text += $"    ·    选择文件  {selectionPath}";
        else if (workspace != null) Status.Text += "    ·    新建配置（尚未命名）";
        if (modified) Status.Text += "    ·    选择已修改，尚未保存";
        if (lastExport != null) Status.Text += $"    ·    已导出  {lastExport}";
        if (Fields.ValidationMessage is string error)
        {
            Status.Text += $"    ·    {error}";
            Status.Foreground = Brushes.Firebrick;
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private bool MayDiscard() => (!modified && Fields.Valid) || MessageBox.Show(this, "放弃尚未保存的配置选择？", "配置已修改",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void OnClosing(object? sender, CancelEventArgs e) => e.Cancel = !MayDiscard();
}
