using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CSConfig.Config;
using CSConfig.Hardware;
using CSConfig.Hosting;
using CSConfig.Runtime;
using CSConfig.Wpf;

internal static class HostChecks
{
    [STAThread]
    public static int Main(string[] args)
    {
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

        string? screenshots = args is ["--standalone"] || args.Length == 0
            ? null
            : args.Length == 1
                ? Path.GetFullPath(args[0])
                : throw new ArgumentException("Usage: HostChecks [--standalone | <screenshot-dir>]");

        if (screenshots != null) Directory.CreateDirectory(screenshots);

        RunGenericWithStubHost(screenshots);
        RunAuthoringExample(screenshots);
        VerifyCycleUi();
        Console.WriteLine("All generic WPF HostChecks passed.");
        return 0;
    }

    static string ResolveCliDll()
    {
        string baseDir = AppContext.BaseDirectory;
        string direct = Path.Combine(baseDir, "CSConfig.Cli.dll");
        if (File.Exists(direct) && File.Exists(Path.Combine(baseDir, "CSConfig.Cli.runtimeconfig.json")))
            return direct;

        string configDir = Path.GetFileName(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string sibling = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "CSConfig.Cli", configDir, "CSConfig.Cli.dll"));
        if (File.Exists(sibling))
            return sibling;

        for (var dir = new DirectoryInfo(baseDir); dir != null; dir = dir.Parent)
        {
            string csproj = Path.Combine(dir.FullName, "Cli", "CSConfig.Cli.csproj");
            if (!File.Exists(csproj)) continue;
            foreach (string cfg in new[] { "Release", "Debug" })
            {
                string candidate = Path.Combine(dir.FullName, "Cli", "bin", cfg, "net10.0", "CSConfig.Cli.dll");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        throw new FileNotFoundException("Cannot locate CSConfig.Cli.dll for standalone CLI subprocess verification.");
    }

    sealed class StubSymbolFormat : ISymbolFormat
    {
        public static StubSymbolFormat Instance { get; } = new();
        public string Prefix => "STUB_";
        public string? IdentitySymbol => "STUB_IDENTITY";
        public string SymbolDisplayLabel => "Stub 宏名";
        public string FormatSymbol(string rawName) =>
            rawName.StartsWith(Prefix, StringComparison.Ordinal) ? rawName : Prefix + rawName;
        public string StripPrefix(string name) =>
            name.StartsWith(Prefix, StringComparison.Ordinal) ? name[Prefix.Length..] : name;
        public bool HasPrefix(string name) => name.StartsWith(Prefix, StringComparison.Ordinal);
    }

    sealed class StubHostAdapter : IHostAdapter
    {
        private readonly string sourceRoot;

        public StubHostAdapter(string sourceRoot)
        {
            this.sourceRoot = sourceRoot;
            Workspace = new StubWorkspaceService(sourceRoot);
            SourceOrigins = new StubSourceOriginMapper(sourceRoot);
        }

        public HostMetadata Metadata { get; } = new(
            Id: "stub",
            DisplayName: "SampleTarget",
            CliDescription: "Stub host adapter for generic WPF verification.",
            BannerTitle: "CSConfig  /  SampleTarget 配置",
            DefaultUserConfigFileName: "sample.csconfig",
            DefaultHeaderFileName: "sample_header.h",
            DefaultResolvedConfigName: ".sample.resolved",
            SourceRootDialogTitle: "选择 Sample C# 源码目录",
            RestoreInstructions: "Restore sample packages and retry.",
            BaselineDialogTitle: "选择基线配置文件",
            BaselineDialogFilter: "配置文件|*.cfg|所有文件|*.*",
            HeaderDialogFilter: "C 头文件|*.h");

        public IWorkspaceService Workspace { get; }
        public IHardwareLoader Hardware { get; } = new StubHardwareLoader();
        public IConfigExporter ConfigExporter { get; } = new StubExporter();
        public IFirmwareGenerator FirmwareGenerator { get; } = new StubFirmwareGenerator();
        public ISourceOriginMapper SourceOrigins { get; }
    }

    sealed class StubSourceOriginMapper(string root) : ISourceOriginMapper
    {
        public string? DirectoryMenuSource => null;
        public string? OriginalSource(string logicalSource) => null;
        public int OriginalLine(string logicalSource, int generatedLine) => 0;
        public bool MatchesSource(string logicalSource, string sourceRoot) => false;
        public bool MatchesSource(string logicalSource, Func<string, string?> resolvePath) => false;
        public string? FindDefaultSourceRoot(string startDirectory) => root;
        public IReadOnlyDictionary<string, string> GetDirectoryMenuTitles() => new Dictionary<string, string>();
    }

    sealed class StubExporter : IConfigExporter
    {
        public ISymbolFormat SymbolFormat => StubSymbolFormat.Instance;
        public IReadOnlySet<string> BaselineExcludedSymbols { get; } = new HashSet<string>(StringComparer.Ordinal);
        public void Export(ConvertedConfig model, ConfigExportOptions options) =>
            model.ExportHeader(options.HeaderPath);
        public LoadedBaseline ReadBaseline(string baselinePath) =>
            new(new Dictionary<string, string>(StringComparer.Ordinal));
    }

    sealed class StubHardwareLoader : IHardwareLoader
    {
        public ILoadedHardware Load(HardwareLoadRequest request) => throw new NotSupportedException();
        public ILoadedHardware? LoadFromWorkspace(IWorkspaceSession session) => null;
        public void VerifyMatches(ILoadedHardware expected, ILoadedHardware actual) { }
    }

    sealed class StubFirmwareGenerator : IFirmwareGenerator
    {
        public FirmwareGenerationResult Generate(FirmwareGenerationRequest request) => throw new NotSupportedException();
        public void Invalidate(IWorkspaceSession workspace) { }
        public string ComputeInputsDigest(IWorkspaceSession workspace) => "stub";
        public string DecodeDtbToJson(byte[] dtbBytes) => "{}";
    }

    sealed class StubWorkspaceService(string sourceRoot) : IWorkspaceService
    {
        public IWorkspaceSession Open(string workspaceDirectory) => throw new NotSupportedException();
        public IWorkspaceSession ConfigureSelected(string workspaceDirectory, string inputsJsonPath, bool resetOnProfileChange = false, string? boardDllPath = null) => throw new NotSupportedException();
        public IWorkspaceSession OpenForUserFile(string userConfigPath) => throw new NotSupportedException();
        public IDisposable LockPublication(string workspaceDirectory) => new NoopDisposable();
        public string FormatMissingProjectMessage(ProjectIdentity project, string issue) => issue;

        public ConvertedConfig LoadCatalog(string? requestedRoot = null, string? baselinePath = null)
        {
            string activeRoot = requestedRoot ?? sourceRoot;
            var rootFile = Path.Combine(activeRoot, "CSConfig.cs");
            var subFile = Path.Combine(activeRoot, "sub", "CSConfig.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(subFile)!);

            File.WriteAllText(rootFile, """
                using CSConfig.Runtime;
                namespace Sample.Catalog;
                internal sealed class RootMenu : Menu
                {
                    internal enum OperatingEnum { Fast, Safe }

                    public Config<bool> FeatureAlpha { get; }
                    public Config<bool> FeatureBeta { get; }
                    public Config<bool> HiddenItem { get; }
                    public Config<string> HwArchRev { get; }
                    public Config<bool> HwBusDriver { get; }
                    public Config<bool> HwPromptlessDriver { get; }
                    public Config<int> BufferCount { get; }
                    public Choice<OperatingEnum> OperatingMode { get; }

                    internal RootMenu() : base("System Setup")
                    {
                        this.Comment("Empty Banner");
                        HiddenItem = this.Config("HIDDEN_ITEM", "Hidden Item", false).VisibleWhen(() => FeatureAlpha.Value);
                        this.Comment("Active Banner");
                        FeatureAlpha = this.Config("FEATURE_ALPHA", "Feature Alpha", false);
                        FeatureBeta = this.Config("FEATURE_BETA", "Feature Beta", false);
                        if (FeatureBeta.Value)
                            FeatureAlpha.Value = true;
                        HwArchRev = this.Config("HW_ARCH_REV", "Hardware Arch Revision", "rev-a");
                        HwBusDriver = this.Config("HW_BUS_DRIVER", "Hardware Bus Driver", false);
                        HwPromptlessDriver = this.Config("HW_PROMPTLESS_DRIVER", "", false);
                        BufferCount = this.Config("BUFFER_COUNT", "Buffer Count", 4);
                        OperatingMode = this.Choice<OperatingEnum>("OPERATING_MODE", choice =>
                        {
                            choice.Prompt("Operating Mode");
                            choice.Default(OperatingEnum.Fast);
                            choice.Option(OperatingEnum.Fast, "MODE_FAST", "Fast Mode");
                            choice.Option(OperatingEnum.Safe, "MODE_SAFE", "Safe Mode");
                        });
                        this.Mount(ConfigMount.Applications);
                    }
                }
                """);

            File.WriteAllText(subFile, """
                using CSConfig.Runtime;
                namespace Sample.Catalog.Sub;
                internal sealed class SubMenu : Menu
                {
                    public Config<bool> SubOption { get; }
                    internal SubMenu() : base("Sub System")
                    {
                        SubOption = this.Config("SUB_OPTION", "Sub Option", true);
                    }
                }
                """);

            var viewSummary = new HardwareViewSummary(
                MainBoardName: "AcmeBoard-Rev1",
                ChipName: "GenericMcu-X1",
                Architecture: "sample-arch (v1)",
                ConsoleDevice: "serial0",
                Devices:
                [
                    new HardwareDeviceSummary("serial0", "acme,serial-v1", "serial", "115200 8N1 ring=256", "board.cs: Devices[0]"),
                    new HardwareDeviceSummary("bus0", "acme,bus-v1", "bus", "master=0 maxHz=25000000", "board.cs: Devices[1]")
                ],
                Aliases:
                [
                    new HardwareAliasSummary("debug", "serial", "serial0", IsOptional: false),
                    new HardwareAliasSummary("storage", "block", null, IsOptional: true)
                ],
                DerivedBoards:
                [
                    new HardwareDerivedBoardSummary(
                        Name: "AcmeBoard-Rev2",
                        Source: "derived/rev2.cs",
                        Devices:
                        [
                            new HardwareDeviceSummary("serial1", "acme,serial-v1", "serial", "9600 8E1", "derived/rev2.cs: Devices[0]")
                        ],
                        Aliases:
                        [
                            new HardwareAliasSummary("debug", "serial", "serial1", IsOptional: false)
                        ],
                        ConsoleDevice: "serial1")
                ],
                AlsoSupportedDrivers: ["vendor-bus", "flash-block"]);

            var facts = new HardwareFactsModel
            {
                Identity = "AcmeBoard-Rev1",
                Fingerprint = "fp-sample-01234567",
                SourceLabel = "board.cs",
                Symbols = new Dictionary<string, HardwareSymbolFact>(StringComparer.Ordinal)
                {
                    ["HW_ARCH_REV"] = new HardwareSymbolFact("HW_ARCH_REV", ConfigValueType.String, "rev-x1", "board.cs:Chip"),
                    ["HW_SYNTH_FACT"] = new HardwareSymbolFact("HW_SYNTH_FACT", ConfigValueType.Bool, "y", "board.cs:SynthChip")
                },
                Requirements = new Dictionary<string, HardwareRequirementFact>(StringComparer.Ordinal)
                {
                    ["HW_BUS_DRIVER"] = new HardwareRequirementFact("HW_BUS_DRIVER", true, true, ["board.cs: Devices[1]"]),
                    ["HW_PROMPTLESS_DRIVER"] = new HardwareRequirementFact("HW_PROMPTLESS_DRIVER", true, true, ["board.cs: Firmware.AlsoSupport[0]"]),
                    ["HW_SYNTH_REQ"] = new HardwareRequirementFact("HW_SYNTH_REQ", true, true, ["board.cs: Devices[9]"])
                },
                SupersededChoicePrefixes = [],
                ViewSummary = viewSummary
            };

            return ConvertedConfig.Load(new SidecarLoadOptions
            {
                EntrySource = "CSConfig.cs",
                Roots = [new SidecarRootSpec("", activeRoot)],
                MountPrefixes = new Dictionary<ConfigMount, string> { [ConfigMount.Applications] = "sub/" },
                HardwareFacts = facts,
                SymbolFormat = StubSymbolFormat.Instance,
                SourceRootForOriginMapping = activeRoot
            });
        }

        sealed class NoopDisposable : IDisposable { public void Dispose() { } }
    }

    static void RunGenericWithStubHost(string? screenshots)
    {
        var tempRoot = Directory.CreateTempSubdirectory("csconfig-wpf-stub-");
        try
        {
            var stubHost = new StubHostAdapter(tempRoot.FullName);
            var window = new CatalogWindow([], demo: true, host: stubHost);
            window.Show();

            T ui<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
            var tree = ui<ListBox>("Tree");
            var search = ui<TextBox>("Search");
            var source = ui<Expander>("SourcePanel");
            var status = ui<TextBlock>("Status");

            static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
            {
                int count = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(root, i);
                    if (child is T match) yield return match;
                    foreach (var nested in VisualDescendants<T>(child))
                        yield return nested;
                }
            }
            T field<T>(string name) where T : FrameworkElement
            {
                var panels = ui<ConfigFields>("Fields").Children.OfType<Panel>();
                return panels.SelectMany(p => p.Children.OfType<T>()).Single(x => AutomationProperties.GetAutomationId(x) == name);
            }
            void pick(string name, string value)
            {
                var combo = field<ComboBox>("editor-" + name);
                combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(o => (string)o.Tag == value);
            }
            void pump() => window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
            void wait(Func<bool> done)
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(90);
                while (!done())
                {
                    pump();
                    if (status.Text.StartsWith("配置加载失败", StringComparison.Ordinal))
                        throw new InvalidOperationException(status.Text);
                    if (DateTime.UtcNow > deadline) throw new TimeoutException(status.Text);
                    Thread.Sleep(25);
                }
            }
            void click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void check(bool passed, string message)
            {
                if (!passed) throw new InvalidOperationException(message);
                Console.WriteLine(message);
            }
            ConfigNode select(string query, Func<ConfigNode, bool>? match = null)
            {
                search.Text = query;
                string stripped = query.StartsWith("STUB_", StringComparison.OrdinalIgnoreCase) && query.Length > 5 ? query[5..] : query;
                bool matches(CatalogRow r) => r.Node is { } n && (match?.Invoke(n) ?? n.Name == stripped);
                wait(() => tree.Items.Cast<CatalogRow>().Any(matches) &&
                    tree.Items.Cast<CatalogRow>().All(r => r.Entry.Matches(stripped)));
                var row = tree.Items.Cast<CatalogRow>().First(matches);
                tree.SelectedItem = row;
                window.UpdateLayout();
                return row.Node!;
            }
            void snap(string name)
            {
                if (screenshots is null) return;
                window.UpdateLayout();
                pump();
                var visual = (FrameworkElement)window.Content;
                var bitmap = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(screenshots, name + ".png"));
                png.Save(file);
            }

            wait(() => window.IsEnabled && ui<Grid>("Editor").IsVisible);
            check(ui<TextBlock>("BannerTitle").Text == "CSConfig  /  SampleTarget 配置" &&
                window.Title == "CSConfig · SampleTarget 配置",
                "Banner and title reflect IHostAdapter.Metadata.");

            // 1. Flat tree expand/collapse, keyboard nav, comment auto-hide
            var setup = window.RootMenus.Single(x => x.Node?.Prompt == "System Setup");
            var setupRow = window.VisibleRows.Single(r => ReferenceEquals(r.Entry, setup));
            tree.SelectedItem = setupRow;
            window.UpdateLayout();
            var setupItem = (ListBoxItem)tree.ItemContainerGenerator.ContainerFromItem(setupRow);
            setupItem.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent });
            window.UpdateLayout();
            check(setup.IsExpanded && window.VisibleRows.Any(r => ReferenceEquals(r.ParentRow?.Entry, setup) && r.Depth == 1),
                "Double-clicking expands stub root menu.");

            var emptyComment = setup.Children.Single(c => c.Node is { Kind: "comment", Prompt: "Empty Banner" });
            var activeComment = setup.Children.Single(c => c.Node is { Kind: "comment", Prompt: "Active Banner" });
            check(!window.IsEntryVisible(emptyComment) && window.IsEntryVisible(activeComment),
                "Empty comment banner auto-hides while active banner remains visible.");

            var keySource = PresentationSource.FromVisual(tree)!;
            void pressKey(Key k)
            {
                tree.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, keySource, 0, k)
                    { RoutedEvent = UIElement.PreviewKeyDownEvent });
                window.UpdateLayout();
            }
            pressKey(Key.Left);
            check(!setup.IsExpanded, "Left arrow collapses expanded menu.");
            pressKey(Key.Right);
            check(setup.IsExpanded, "Right arrow expands collapsed menu.");
            pressKey(Key.Return);
            check(!setup.IsExpanded, "Enter key toggles menu expansion.");

            // 2. Search stripping STUB_ prefix, copy buttons, Ctrl+C, causal jump
            select("STUB_FEATURE_BETA");
            pick("FEATURE_BETA", "y");
            var alpha = select("STUB_FEATURE_ALPHA");
            check(alpha.Value == "y" && !alpha.Editable &&
                ui<TextBlock>("Symbol").Text == "STUB_FEATURE_ALPHA" &&
                ui<WrapPanel>("SelectorLinks").IsVisible,
                "STUB_ prefix formatting and causal selector jump link work.");
            click(ui<Button>("CopyMacroButton"));
            check(window.LastCopiedText == "STUB_FEATURE_ALPHA", "CopyMacroButton copies STUB_FEATURE_ALPHA.");
            ApplicationCommands.Copy.Execute(null, tree);
            check(window.LastCopiedText == "STUB_FEATURE_ALPHA", "Ctrl+C copies STUB_FEATURE_ALPHA.");
            click(ui<Button>("CopyTitleButton"));
            check(window.LastCopiedText == "Feature Alpha", "CopyTitleButton copies display heading.");

            var jumpBeta = ui<WrapPanel>("SelectorLinks").Children.OfType<Button>()
                .Single(b => AutomationProperties.GetAutomationId(b) == "jump-FEATURE_BETA");
            click(jumpBeta);
            window.UpdateLayout();
            check(search.Text.Length == 0 && ((CatalogRow?)tree.SelectedItem)?.Node?.Name == "FEATURE_BETA",
                "Clicking causal selector jump navigates directly to FEATURE_BETA.");

            // 3. By-file grouping + filtered view
            var grouping = ui<ComboBox>("Grouping");
            grouping.SelectedIndex = 1;
            search.Text = "SUB_OPTION";
            window.UpdateLayout();
            var subFileRow = window.VisibleRows.Single(r => r.Source == "sub/CSConfig.cs" && r.Depth == 0);
            var subOptRow = window.VisibleRows.Single(r => r.Node?.Name == "SUB_OPTION" && r.Depth == 1);
            check(!subFileRow.HasChildren && ReferenceEquals(subOptRow.ParentRow, subFileRow),
                "By-file search flattens matched child under its file header.");
            grouping.SelectedIndex = 0;
            search.Clear();
            window.UpdateLayout();

            // 4. Locked hardware provenance in ConfigTab
            select("HW_ARCH_REV");
            check(ui<TextBlock>("State").Text.Contains("只读 · 由板级设备树 (board.cs) 硬件参数决定", StringComparison.Ordinal) &&
                ui<TextBlock>("State").Text.Contains("硬件来源  board.cs:Chip", StringComparison.Ordinal),
                "Hardware-fact symbol displays board.cs provenance and member source.");
            select("HW_BUS_DRIVER");
            check(ui<TextBlock>("State").Text.Contains("只读 · 当前板级设备树外设运行依赖", StringComparison.Ordinal),
                "Hardware-required symbol displays peripheral dependency provenance.");

            // 5. Generic Hardware View tab (IHardwareFacts.ViewSummary + locked symbols + search + jump)
            var hwTab = ui<TabItem>("HardwareTab");
            check(hwTab.Visibility == Visibility.Visible, "HardwareTab is visible when IHardwareFacts is attached.");
            hwTab.IsSelected = true;
            window.UpdateLayout();
            pump();
            check(ui<TextBlock>("HwMainBoard").Text == "AcmeBoard-Rev1" &&
                ui<TextBlock>("HwChip").Text == "GenericMcu-X1" &&
                ui<TextBlock>("HwArchitecture").Text == "sample-arch (v1)" &&
                ui<TextBlock>("HwConsole").Text == "serial0" &&
                ui<TextBlock>("HwAlsoSupport").Text == "vendor-bus, flash-block",
                "Hardware View overview card renders all HardwareViewSummary fields.");
            check(ui<DataGrid>("HwDevicesGrid").Items.Count == 2 &&
                ui<DataGrid>("HwAliasesGrid").Items.Count == 2 &&
                ui<ItemsControl>("HwDerivedBoardsList").Items.Count == 1,
                "Hardware View grids render devices, aliases, and derived boards.");
            var hwLockedGrid = ui<DataGrid>("HwLockedSymbolsGrid");
            check(hwLockedGrid.Items.Count == 5, "Hardware View locked symbols grid lists symbol facts and requirements.");
            ui<TextBox>("HwLockedSearch").Text = "BUS_DRIVER";
            window.UpdateLayout();
            check(hwLockedGrid.Items.Count == 1, "HwLockedSearch filters locked symbols table.");
            ui<TextBox>("HwLockedSearch").Clear();
            window.UpdateLayout();
            snap("wpf-generic-hardware-view");

            var showHiddenBox = ui<CheckBox>("ShowHidden");
            check(showHiddenBox.IsChecked != true &&
                window.JumpToLockedSymbol("HW_ARCH_REV") &&
                showHiddenBox.IsChecked != true &&
                ui<TabItem>("ConfigTab").IsSelected &&
                ui<TextBlock>("Symbol").Text == "STUB_HW_ARCH_REV",
                "JumpToLockedSymbol switches back to ConfigTab and selects HW_ARCH_REV without enabling ShowHidden.");

            // [D3-F4] Virtual @hardware/symbols provenance & non-file-backed SourcePanel handling
            source.IsExpanded = true;
            window.UpdateLayout();
            check(window.JumpToLockedSymbol("HW_SYNTH_REQ") &&
                ui<TextBlock>("Location").Text == "board.cs: Devices[9]" &&
                source.Visibility == Visibility.Collapsed &&
                !source.IsExpanded,
                "Virtual @hardware/symbols requirement resolves req.Sources provenance and collapses SourcePanel.");
            check(window.JumpToLockedSymbol("HW_SYNTH_FACT") &&
                ui<TextBlock>("Location").Text == "board.cs:SynthChip" &&
                source.Visibility == Visibility.Collapsed &&
                !source.IsExpanded,
                "Virtual @hardware/symbols fact resolves symFact.Source provenance and collapses SourcePanel.");

            // By-file grouping renders a clean virtual header for @hardware/symbols instead of raw source text.
            grouping.SelectedIndex = 1;
            window.UpdateLayout();
            var virtualHeaderRow = window.VisibleRows.Single(r => r.Source == "@hardware/symbols" && r.Depth == 0);
            check(virtualHeaderRow.Title == "硬件约束（自动合成）",
                $"By-file header for @hardware/symbols should be localized virtual label, got '{virtualHeaderRow.Title}'.");
            tree.SelectedItem = virtualHeaderRow;
            window.UpdateLayout();
            check(ui<TextBlock>("Kind").Text == "虚拟来源" &&
                ui<TextBlock>("Location").Text == "硬件约束（自动合成）" &&
                source.Visibility == Visibility.Collapsed &&
                !ui<TextBox>("Converted").Text.Contains("找不到源码文件", StringComparison.Ordinal),
                "Selecting @hardware/symbols virtual group header shows 虚拟来源 and collapses SourcePanel cleanly.");
            grouping.SelectedIndex = 0;
            showHiddenBox.IsChecked = false;
            window.UpdateLayout();

            hwTab.IsSelected = true;
            window.UpdateLayout();
            check(showHiddenBox.IsChecked != true &&
                window.JumpToLockedSymbol("HW_PROMPTLESS_DRIVER") &&
                ui<TabItem>("ConfigTab").IsSelected &&
                showHiddenBox.IsChecked == true &&
                ((CatalogRow?)tree.SelectedItem)?.Node?.Name == "HW_PROMPTLESS_DRIVER" &&
                ui<TextBlock>("Symbol").Text == "STUB_HW_PROMPTLESS_DRIVER" &&
                ui<ConfigFields>("Fields").Children.OfType<Panel>().Single().IsVisible,
                "JumpToLockedSymbol on a promptless hidden symbol enables ShowHidden, selects row, and keeps ConfigFields visible.");

            window.Hide();
        }
        finally
        {
            tempRoot.Delete(true);
        }
    }

    static void RunAuthoringExample(string? screenshots)
    {
        var window = new CatalogWindow([], demo: true);
        window.Show();

        T ui<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var tree = ui<ListBox>("Tree");
        var source = ui<Expander>("SourcePanel");
        var status = ui<TextBlock>("Status");

        T field<T>(string name) where T : FrameworkElement
        {
            var panels = ui<ConfigFields>("Fields").Children.OfType<Panel>();
            return panels.SelectMany(p => p.Children.OfType<T>()).Single(x => AutomationProperties.GetAutomationId(x) == name);
        }
        void focusSum(string name)
        {
            var row = window.VisibleRows.Single(r => r.Node?.Name == name || r.Node?.Prompt == name);
            tree.SelectedItem = row;
            window.UpdateLayout();
        }
        void pick(string name, string value)
        {
            focusSum(name);
            var combo = field<ComboBox>("editor-" + name);
            combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(o => (string)o.Tag == value);
        }
        void type(string name, string text)
        {
            focusSum(name);
            var box = field<TextBox>("editor-" + name);
            box.BringIntoView();
            window.Activate();
            Keyboard.Focus(box);
            box.SelectAll();
            if (text.Length == 0) EditingCommands.Backspace.Execute(null, box);
            else foreach (char ch in text)
                TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, box, ch.ToString()));
            if (!box.IsKeyboardFocused || box.Text != text || box.CaretIndex != text.Length)
                throw new Exception($"Lost edit or caret for {name}: expected {text}, actual {box.Text}/{box.CaretIndex}");
        }
        void pump() => window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
        void wait(Func<bool> done)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            while (!done())
            {
                pump();
                if (status.Text.StartsWith("配置加载失败", StringComparison.Ordinal))
                    throw new InvalidOperationException(status.Text);
                if (DateTime.UtcNow > deadline) throw new TimeoutException(status.Text);
                Thread.Sleep(25);
            }
        }
        void check(bool passed, string message)
        {
            if (!passed) throw new InvalidOperationException(message);
            Console.WriteLine(message);
        }
        void exported(params string[] expected)
        {
            var model = (ConvertedConfig)typeof(CatalogWindow).GetField("config", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            string header = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".h");
            try
            {
                model.ExportHeader(header);
                var lines = File.ReadAllLines(header);
                foreach (var line in expected) check(lines.Contains(line), line);
            }
            finally { File.Delete(header); }
        }

        wait(() => window.IsEnabled && ui<Grid>("Editor").IsVisible);
        var hwTab = ui<TabItem>("HardwareTab");
        check(hwTab.Visibility == Visibility.Collapsed, "HardwareTab hides for pure-software authoring example.");
        var menuEntry = window.RootMenus.Single(x => x.Node?.Prompt == "Arithmetic example");
        window.SetExpanded(menuEntry, true);
        tree.SelectedItem = window.VisibleRows.Single(r => ReferenceEquals(r.Entry, menuEntry));
        window.UpdateLayout();
        bool treeVisible(string name) => window.VisibleRows.Any(r => r.Node?.Name == name);
        var menu = menuEntry.Node!;
        var first = menu.Children.Single(n => n.Name == "SUM_FIRST");
        var result = menu.Children.Single(n => n.Name == "SUM_RESULT");
        var second = menu.Children.Single(n => n.Name == "SUM_SECOND");
        source.IsExpanded = false;
        check(ui<ConfigFields>("Fields").Children.Count == 0, "An ordinary menu shows no child editors.");
        focusSum("SUM_RESULT");
        check(!result.Editable && field<TextBlock>("value-SUM_RESULT").Text == "5" &&
            ui<TextBlock>("State").Text.Contains("只读 · 由其他配置项自动计算得出", StringComparison.Ordinal),
            "Default sum is read-only with computed provenance and equals 5");
        type("SUM_FIRST", "");
        check(first.Value == "2" && result.Value == "5", "Empty transient input preserves last valid result and focus");
        type("SUM_FIRST", "-");
        check(first.Value == "2", "Lone sign preserves last valid number and caret");
        type("SUM_FIRST", "-1");
        check(first.Value == "2" && status.Text.Contains("non-negative", StringComparison.OrdinalIgnoreCase), status.Text);
        exported("#define SUM_FIRST 2", "#define SUM_RESULT 5");
        type("SUM_FIRST", "1");
        check(second.Value == "2" && result.Value == "3", "First field focused: 1 + computed default 2 = 3");
        type("SUM_SECOND", "-");
        check(!ui<ConfigFields>("Fields").Valid && status.Text.Contains("SUM_SECOND"), "Invalid current input blocks saving.");
        type("SUM_SECOND", "2");
        check(result.Value == "3" && ui<ConfigFields>("Fields").Valid, "Second field focused: 1 + 2 = 3, no Enter or blur");
        type("SUM_FIRST", "19");
        check(first.Value == "19" && second.Value == "2" && result.Value == "21", "Two successive keystrokes retain focus, caret and explicit second input");
        type("SUM_FIRST", "7"); type("SUM_SECOND", "8");
        focusSum("SUM_RESULT");
        check(field<TextBlock>("value-SUM_RESULT").Text == "15", "Edited sum is 15");
        exported("#define SUM_FIRST 7", "#define SUM_SECOND 8", "#define SUM_RESULT 15");
        pick("ARITHMETIC_OPERATION", "SUM_SUBTRACT");
        check(result.Value == "-1", "Subtract choice recomputes 7 - 8 = -1");
        pick("SUM_ENABLED", "n");
        window.UpdateLayout();
        check(!treeVisible("SUM_ACTIVE_DETAIL") && treeVisible("SUM_IDLE_DETAIL"), "Tree hides the active branch and displays the else branch");
        pick("SUM_ENABLED", "y");
        window.UpdateLayout();
        check(treeVisible("SUM_ACTIVE_DETAIL") && !treeVisible("SUM_IDLE_DETAIL"), "Tree restores the active branch and hides the else branch");
        pick("SUM_ENABLED", "n");

        var scratch = Directory.CreateTempSubdirectory("csconfig-wpf-");
        try
        {
            string saved = Path.Combine(scratch.FullName, "saved.csconfig");
            string old = Path.Combine(scratch.FullName, "older.csconfig");
            string updated = Path.Combine(scratch.FullName, "updated.csconfig");
            var open = ui<MenuItem>("OpenChoicesButton");
            var save = ui<MenuItem>("SaveChoicesButton");
            FileDialogChecks.Choose(save, "另存配置选择", saved);
            check(File.Exists(saved), "Native Save As dialog wrote selections");
            const string previous = """
                {"kind":"product",
                 "values":{
                   "SUM_FIRST":6,
                   "SUM_REMOVED_INPUT":27
                 },
                 "choices":{
                   "ARITHMETIC_OPERATION":"SUM_OLD_OPERATION"
                 }}
                """;
            File.WriteAllText(old, previous);
            FileDialogChecks.Choose(open, "打开配置选择", old);
            var messages = ui<TextBox>("RestoreMessages").Text;
            check(messages.Contains("SUM_REMOVED_INPUT") && messages.Contains("SUM_OLD_OPERATION"), messages);
            check(first.Value == "6" && result.Visible && result.Value == "13", "Restored first=6, deleted choice member uses current Add default");
            type("SUM_FIRST", "12");
            FileDialogChecks.Choose(save, "另存配置选择", updated);
            check(File.Exists(updated) && File.ReadAllText(old) == previous, "Edited compatible profile saved separately, original unchanged");
            FileDialogChecks.Choose(open, "打开配置选择", saved);
            check(first.Value == "7" && !result.Visible, "Native Open dialog restored saved inputs and choice");
            FileDialogChecks.Choose(open, "打开配置选择", updated);
            check(first.Value == "12" && result.Value == "25" && !ui<Expander>("RestorePanel").IsVisible, "Compatible resave reopens cleanly");
            string cliFile = Path.Combine(scratch.FullName, "cli.csconfig");
            string edit = Path.Combine(scratch.FullName, "edits.json");
            File.WriteAllText(edit, """{"SUM_FIRST":"4"}""");
            var command = new System.Diagnostics.ProcessStartInfo("dotnet") { UseShellExecute = false };
            foreach (var arg in new[] { ResolveCliDll(), "export-standalone",
                "--source", "authoring-example", "--output", Path.Combine(scratch.FullName, "cli.h"),
                "--edits", edit, "--user-config", updated, "--save-user", cliFile })
                command.ArgumentList.Add(arg);
            using var cli = System.Diagnostics.Process.Start(command)!;
            cli.WaitForExit();
            check(cli.ExitCode != 0 && !File.Exists(cliFile), "Unregistered example CLI cannot save a product configuration.");
        }
        finally { scratch.Delete(true); }

        window.Hide();
    }

    static void VerifyCycleUi()
    {
        Config<int>? partA = null;
        Config<int>? partB = null;
        Config<int>? ping = null;
        Config<int>? pong = null;
        Config<bool>? ruleGate = null;
        Config<int>? cycA = null;
        Config<int>? cycB = null;

        var customModel = ConvertedConfig.FromModule(new("cycle-ui/CSConfig.cs", m =>
        {
            m.Menu("Cycle Test Menu", menu =>
            {
                partA = menu.Config("PART_A", "Part A", 40);
                partB = menu.Config("PART_B", "Part B", 60);
                partA.Changed += (_, _) => partB!.Value = 100 - partA.Value;
                partB.Changed += (_, _) => partA!.Value = 100 - partB.Value;

                ping = menu.Config("PING", "Ping", 5);
                pong = menu.Config("PONG", "Pong", 6);
                ping.Changed += (_, _) => pong!.Value = ping.Value + 1;
                pong.Changed += (_, _) => ping!.Value = pong.Value + 1;

                ruleGate = menu.Config("ENABLE_RULE_CYCLE", "Enable Rule Cycle", false);
                cycA = menu.Config<int>("CYCLE_A").Prompt("Cycle A").DefaultFrom(() => ruleGate.Value ? cycB!.Value + 1 : 1);
                cycB = menu.Config<int>("CYCLE_B").Prompt("Cycle B").DefaultFrom(() => ruleGate.Value ? cycA!.Value + 1 : 2);
            });
        }));

        var window = new CatalogWindow([], demo: true);
        window.Show();
        void pump() => window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
        T ui<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var tree = ui<ListBox>("Tree");
        var search = ui<TextBox>("Search");
        var fields = ui<ConfigFields>("Fields");

        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (typeof(CatalogWindow).GetField("config", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window) == null)
        {
            pump();
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Initial window load timed out in VerifyCycleUi.");
            Thread.Sleep(20);
        }

        var oldCfg = (ConvertedConfig)typeof(CatalogWindow).GetField("config", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var modelChangedMethod = typeof(CatalogWindow).GetMethod("ModelChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handler = (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), window, modelChangedMethod);
        oldCfg.Session.Changed -= handler;
        typeof(CatalogWindow).GetField("config", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, customModel);
        customModel.Session.Changed += handler;
        typeof(CatalogWindow).GetMethod("IndexCatalog", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [customModel]);
        typeof(CatalogWindow).GetMethod("Filter", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [null, false]);
        window.UpdateLayout();
        pump();

        void SelectByName(string symbolName)
        {
            search.Text = symbolName;
            window.UpdateLayout();
            pump();
            var row = tree.Items.Cast<CatalogRow>().First(r => r.Node?.Name == symbolName);
            tree.SelectedItem = row;
            window.UpdateLayout();
            pump();
        }

        T Editor<T>(string id) where T : FrameworkElement =>
            fields.Children.OfType<Panel>().SelectMany(p => p.Children.OfType<T>())
                .Single(x => AutomationProperties.GetAutomationId(x) == id);

        // 1. Convergent bidirectional edit in WPF succeeds cleanly.
        SelectByName("PART_A");
        Editor<TextBox>("editor-PART_A").Text = "35";
        window.UpdateLayout();
        pump();
        if (!fields.Valid || partA!.Value != 35 || partB!.Value != 65)
            throw new InvalidOperationException($"WPF convergent edit failed: valid={fields.Valid}, A={partA?.Value}, B={partB?.Value}");

        // 2. .Changed ping-pong cycle in WPF shows exact minimal cycle error and rolls back model.
        var status = ui<TextBlock>("Status");
        SelectByName("PING");
        Editor<TextBox>("editor-PING").Text = "10";
        window.UpdateLayout();
        pump();
        const string expectedPingErr = "无法应用 PING = 10。检测到配置联动死循环（事件反复振荡未收敛）：PING -> PONG -> PING";
        if (fields.Valid || fields.ValidationMessage != expectedPingErr ||
            !ReferenceEquals(status.Foreground, Brushes.Firebrick) ||
            ApplicationCommands.Save.CanExecute(null, window) ||
            ping!.Value != 5 || pong!.Value != 6)
            throw new InvalidOperationException($"WPF .Changed cycle rollback/message failed: msg={fields.ValidationMessage}, ping={ping?.Value}, pong={pong?.Value}");

        // 2b. Switching selection to PART_A clears bottom Status Firebrick error immediately.
        SelectByName("PART_A");
        if (!fields.Valid || ReferenceEquals(status.Foreground, Brushes.Firebrick) ||
            status.Text.Contains("PING", StringComparison.Ordinal) ||
            !ApplicationCommands.Save.CanExecute(null, window))
            throw new InvalidOperationException($"Switching tree node after cycle error did not clear Status bar: fg={status.Foreground}, text={status.Text}");

        // 2c. Re-selecting PING, triggering error "10", then fixing in-place back to "5" clears border/status and restores Save.
        SelectByName("PING");
        var pingBox = Editor<TextBox>("editor-PING");
        pingBox.Text = "10";
        window.UpdateLayout();
        pump();
        if (fields.Valid || ApplicationCommands.Save.CanExecute(null, window) || !ReferenceEquals(pingBox.BorderBrush, Brushes.Firebrick))
            throw new InvalidOperationException("Expected invalid state on PING=10 before in-place recovery.");
        pingBox.Text = "5";
        window.UpdateLayout();
        pump();
        if (!fields.Valid || ReferenceEquals(pingBox.BorderBrush, Brushes.Firebrick) ||
            ReferenceEquals(status.Foreground, Brushes.Firebrick) ||
            status.Text.Contains("无法应用", StringComparison.Ordinal) ||
            !ApplicationCommands.Save.CanExecute(null, window))
            throw new InvalidOperationException($"In-place recovery on PING=5 failed: valid={fields.Valid}, status={status.Text}");

        // 3. Declarative rule cycle via ComboBox shows red ValidationMessage and restores ComboBox to "n".
        SelectByName("ENABLE_RULE_CYCLE");
        var gateCombo = Editor<ComboBox>("editor-ENABLE_RULE_CYCLE");
        gateCombo.SelectedItem = gateCombo.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == "y");
        window.UpdateLayout();
        pump();
        if (fields.Valid || fields.ValidationMessage is not string gateErr ||
            !gateErr.Contains("检测到配置规则循环依赖", StringComparison.Ordinal) ||
            !gateErr.Contains("CYCLE_A", StringComparison.Ordinal) ||
            !gateErr.Contains("CYCLE_B", StringComparison.Ordinal) ||
            ruleGate!.Value || (string)((ComboBoxItem)gateCombo.SelectedItem!).Tag != "n")
            throw new InvalidOperationException($"WPF declarative cycle rollback/message failed: msg={fields.ValidationMessage}, gate={ruleGate?.Value}");

        Console.WriteLine("VerifyCycleUi passed (convergent edit + .Changed cycle rollback + declarative cycle rollback).");
        window.Hide();
    }
}
