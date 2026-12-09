using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace Ginga;

internal sealed partial class TerminalWindow : Window
{
    private sealed class SessionTab(Grid view, TerminalPane first, ShellProfile profile, string directory, string name)
    {
        public Grid View { get; } = view;
        public ShellProfile Profile { get; } = profile;
        public string Directory { get; } = directory;
        public string Name { get; set; } = name;
        public Dictionary<TerminalPane, Border> Frames { get; } = [];
        public TerminalPane FocusedPane { get; set; } = first;
        public Border? ZoomedFrame { get; set; }
        public Grid? ZoomParent { get; set; }
        public Control Root => View.Children[0];
    }

    private sealed class SplitGrid(Orientation direction) : Grid
    {
        public Orientation Direction { get; } = direction;
        public Control First => Children[0];
        public Control Second => Children[2];

        public double Ratio
        {
            get
            {
                double first = Direction == Orientation.Horizontal ? ColumnDefinitions[0].ActualWidth : RowDefinitions[0].ActualHeight;
                double second = Direction == Orientation.Horizontal ? ColumnDefinitions[2].ActualWidth : RowDefinitions[2].ActualHeight;
                if (first + second <= 0)
                {
                    first = Direction == Orientation.Horizontal ? ColumnDefinitions[0].Width.Value : RowDefinitions[0].Height.Value;
                    second = Direction == Orientation.Horizontal ? ColumnDefinitions[2].Width.Value : RowDefinitions[2].Height.Value;
                }
                return Math.Clamp(first / (first + second), .05, .95);
            }
        }
    }

    private readonly IReadOnlyList<ShellProfile> profiles = ShellSession.Profiles();
    private TerminalSettings settings = TerminalSettings.Load();
    private readonly List<SessionTab> tabs = [];
    private readonly Grid sessions = new();
    private readonly StackPanel tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly StackPanel searchBar = new() { Orientation = Orientation.Horizontal, Spacing = 6, IsVisible = false };
    private readonly TextBox query = new() { PlaceholderText = "Find in output", Width = 200 };
    private readonly CheckBox matchCase = new() { Content = "Aa" };
    private readonly CheckBox regexSearch = new() { Content = ".*" };
    private readonly CheckBox tabSearch = new() { Content = "All panes" };
    private readonly TextBlock searchStatus = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button splitButton;
    private readonly TextBlock sessionStatus = StatusText();
    private readonly TextBlock sessionShell = StatusText();
    private readonly TextBlock sessionEncoding = StatusText();
    private readonly TextBlock sessionGrid = StatusText();
    private readonly TextBlock commandStatus = StatusText();
    private sealed record WindowCommand(string Id, string Label, string DefaultShortcut, Action Run);
    private readonly WindowCommand[] commands;
    private Dictionary<KeyGesture, WindowCommand> shortcuts = [];
    private SessionTab? active;
    private TerminalPane? activePane;
    private WindowState previousWindowState = WindowState.Normal;
    private int tabNumber;

    public TerminalWindow() : this(null) { }

    private TerminalWindow(WorkspaceLayout? startupLayout)
    {
        Title = "Ginga";
        Width = 980;
        Height = 650;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 42;
        if (OperatingSystem.IsWindows())
            WindowDecorations = WindowDecorations.BorderOnly;
        GingaTheme.Resolve(settings.Theme).Apply(this);
        GingaTheme.InstallStyles(this);
        this[!BackgroundProperty] = GingaTheme.Color("Background");
        MinWidth = 340;
        MinHeight = 190;
        var interaction = settings.InteractionDefaults;
        SetWindowOpacity(interaction.Opacity ?? 100);
        string modifier = OperatingSystem.IsMacOS() ? "Meta" : "Ctrl+Shift";
        commands =
        [
            new("new", "New tab", $"{modifier}+T", AddDefaultTab),
            new("new-here", "New tab in current folder", $"{modifier}+N", async () => await AddTabHereAsync()),
            new("find", "Find in output", $"{modifier}+F", ShowSearch),
            new("mark", "Mark terminal output", OperatingSystem.IsWindows() && interaction.CtrlShortcuts ? "Ctrl+M" : "", () => activePane?.ToggleMarkMode()),
            new("select-all", "Select all terminal output", OperatingSystem.IsMacOS() ? "Meta+Shift+A" : "Ctrl+Shift+A", () => activePane?.SelectAllOutput()),
            new("block-selection", "Toggle block selection", "", () => activePane?.ToggleBlockSelection()),
            new("switch-selection-end", "Switch selection endpoint", "", () => activePane?.SwitchSelectionEndpoint()),
            new("copy-single-line", "Copy selection as one line", "", async () => { if (activePane is { } pane) await pane.CopyAsAsync(singleLine: true); }),
            new("copy-ansi", "Copy selection with ANSI styles", "", async () => { if (activePane is { } pane) await pane.CopyAsAsync(ansi: true); }),
            new("copy-rich", "Copy formatted selection", "", async () => { if (activePane is { } pane) await pane.CopyAsAsync(rich: true); }),
            new("selection-settings", "Selection, clipboard and window settings", "", async () => await ConfigureInteractionAsync()),
            new("full-screen", "Toggle full screen", OperatingSystem.IsWindows() ? "Alt+Enter" : "", ToggleFullScreen),
            new("more-transparent", "Increase window transparency", OperatingSystem.IsWindows() ? "Ctrl+Shift+OemPlus" : "", () => ChangeTransparency(5)),
            new("less-transparent", "Decrease window transparency", OperatingSystem.IsWindows() ? "Ctrl+Shift+OemMinus" : "", () => ChangeTransparency(-5)),
            new("palette", "Command palette", $"{modifier}+P", async () => await ShowPaletteAsync()),
            new("focus-pane", "Focus other pane", OperatingSystem.IsWindows() ? "Ctrl+Shift+F6" : "F6", FocusOtherPane),
            new("split-horizontal", "Split side by side", "", () => OpenSplit(Orientation.Horizontal)),
            new("split-vertical", "Split top and bottom", "", () => OpenSplit(Orientation.Vertical)),
            new("close-split", "Close active split", "", () =>
            {
                if (active is { Frames.Count: > 1 } tab && activePane is { ReadOnly: false } pane)
                    CloseSplitPane(tab, pane);
            }),
            new("zoom-pane", "Toggle pane zoom", "", TogglePaneZoom),
            new("read-only-pane", "Toggle read-only pane", "", ToggleReadOnlyPane),
            new("focus-pane-left", "Focus pane left", $"{modifier}+F7", () => FocusPaneDirection(-1, 0)),
            new("focus-pane-right", "Focus pane right", $"{modifier}+F8", () => FocusPaneDirection(1, 0)),
            new("focus-pane-up", "Focus pane up", $"{modifier}+F9", () => FocusPaneDirection(0, -1)),
            new("focus-pane-down", "Focus pane down", $"{modifier}+F10", () => FocusPaneDirection(0, 1)),
            new("rename-tab", "Rename tab", "", async () => { if (active is { } tab) await RenameTabAsync(tab); }),
            new("tab-left", "Move tab left", "", () => { if (active is { } tab) MoveTab(tab, -1); }),
            new("tab-right", "Move tab right", "", () => { if (active is { } tab) MoveTab(tab, 1); }),
            new("previous-command", "Jump to previous command", "", () => activePane?.JumpToCommand(false)),
            new("next-command", "Jump to next command", "", () => activePane?.JumpToCommand(true)),
            new("copy-command-output", "Copy last command output", "", async () =>
            {
                if (activePane is { HasCommandIntegration: true } pane)
                    await pane.CopyLastCommandOutputAsync();
            }),
            new("notify-command", "Notify when command finishes", "", ToggleCommandNotification),
            new("open-source-location", "Open source location in editor…", "", async () => await OpenSourceLocationAsync()),
            new("workspaces", "Workspaces…", "", async () => await ShowWorkspacesAsync()),
            new("shell-settings", "Shell settings", "", async () => await ConfigureAsync(true)),
            new("shortcut-settings", "Keyboard shortcuts", "", async () => await ConfigureShortcutsAsync())
        ];
        TryApplyShortcuts(null, out _);
        TryApplyShortcuts(settings.Shortcuts, out _);
        var chrome = new DockPanel { Height = 42, LastChildFill = true,
            Margin = OperatingSystem.IsMacOS() ? new Thickness(72, 0, 0, 0) : default };
        WindowDecorationProperties.SetElementRole(chrome, WindowDecorationsElementRole.TitleBar);
        var brand = new TextBlock { Text = "◉  Ginga", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0) };
        brand[!TextBlock.ForegroundProperty] = GingaTheme.Color("Text");
        SizeChanged += (_, args) => brand.Text = args.NewSize.Width < 490 ? "◉" : "◉  Ginga";
        DockPanel.SetDock(brand, Dock.Left);
        chrome.Children.Add(brand);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(3, 0) };
        WindowDecorationProperties.SetElementRole(actions, WindowDecorationsElementRole.User);
        var add = IconButton("+", "New terminal", AddDefaultTab);
        var more = IconButton("⌄", "Choose shell and starting folder", () => { });
        var newMenu = new ContextMenu();
        newMenu.Items.Add(MenuAction("New terminal…", async () => await ConfigureAsync(false)));
        newMenu.Items.Add(MenuAction("New tab in current folder", async () => await AddTabHereAsync()));
        newMenu.Items.Add(MenuAction("Workspaces…", async () => await ShowWorkspacesAsync()));
        more.Click += (_, _) => newMenu.Open(more);
        add.ContextMenu = new ContextMenu();
        add.ContextMenu.Items.Add(MenuAction("New tab in current folder", async () => await AddTabHereAsync()));
        actions.Children.Add(add);
        actions.Children.Add(more);
        splitButton = IconButton("◫", "Split terminal", ShowSplitMenu);
        actions.Children.Add(splitButton);
        var findButton = IconButton("⌕", "Search terminal output", ShowSearch);
        var paletteButton = IconButton("⌘", "Command palette", async () => await ShowPaletteAsync());
        actions.Children.Add(findButton);
        actions.Children.Add(paletteButton);
        newMenu.Items.Add(MenuAction("Find in output", ShowSearch));
        newMenu.Items.Add(MenuAction("Command palette", async () => await ShowPaletteAsync()));
        SizeChanged += (_, args) =>
        {
            findButton.IsVisible = args.NewSize.Width >= 440;
            paletteButton.IsVisible = args.NewSize.Width >= 520;
        };
        actions.Children.Add(IconButton("⚙", "Settings", async () => await ConfigureAsync(true)));
        if (OperatingSystem.IsWindows())
        {
            actions.Children.Add(IconButton("−", "Minimize", () => WindowState = WindowState.Minimized));
            actions.Children.Add(IconButton("□", "Maximize or restore", () => WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal : WindowState.Maximized));
            actions.Children.Add(IconButton("×", "Close window", Close));
        }
        DockPanel.SetDock(actions, Dock.Right);
        chrome.Children.Add(actions);
        var tabsScroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = tabBar };
        WindowDecorationProperties.SetElementRole(tabsScroll, WindowDecorationsElementRole.User);
        chrome.Children.Add(tabsScroll);

        searchBar.Children.Add(query);
        foreach (var option in new[] { matchCase, regexSearch, tabSearch })
        {
            option.IsCheckedChanged += (_, _) => ResetSearch();
            searchBar.Children.Add(option);
        }
        ToolTip.SetTip(matchCase, "Match case");
        ToolTip.SetTip(regexSearch, "Use a regular expression");
        query.TextChanged += (_, _) => ResetSearch();
        searchBar.Children.Add(IconButton("↑", "Previous match", () => Search(false)));
        searchBar.Children.Add(IconButton("↓", "Next match", () => Search(true)));
        searchBar.Children.Add(IconButton("×", "Close search", HideSearch));
        searchBar.Children.Add(searchStatus);
        searchBar.Margin = new Thickness(12, 4);
        query.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                Search(!args.KeyModifiers.HasFlag(KeyModifiers.Shift));
                args.Handled = true;
            }
            else if (args.Key == Key.Escape)
            {
                HideSearch();
                args.Handled = true;
            }
        };

        var root = new DockPanel();
        var header = Surface(chrome, new Thickness(0, 0, 0, 1));
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(searchBar, Dock.Top);
        var footer = MakeStatusBar();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(header);
        var searchScroll = new ScrollViewer { Content = searchBar, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        DockPanel.SetDock(searchScroll, Dock.Top);
        root.Children.Add(searchScroll);
        root.Children.Add(footer);
        root.Children.Add(sessions);
        Content = root;
        UpdateStatus();
        AddHandler(PointerWheelChangedEvent, (_, args) =>
        {
            if (OperatingSystem.IsWindows() && args.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && args.Delta.Y != 0)
            {
                ChangeTransparency(args.Delta.Y > 0 ? 5 : -5);
                args.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (!shortcuts.TryGetValue(new KeyGesture(args.Key, args.KeyModifiers), out var command)
                || (command.Id == "focus-pane" && active is not { Frames.Count: > 1 }))
                return;
            command.Run();
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            if (startupLayout is null)
                AddDefaultTab();
            else
                OpenWorkspace(startupLayout);
        };
        Closing += (_, args) =>
        {
            if (tabs.Any(tab => tab.Frames.Keys.Any(pane => pane.ReadOnly)))
            {
                args.Cancel = true;
                commandStatus.Text = "Unlock read-only panes before closing";
            }
        };
        Closed += (_, _) =>
        {
            foreach (var tab in tabs)
                ClosePanes(tab);
        };
    }

    private static Button Button(string label, string tip, Action click)
    {
        var button = new Button { Content = label, MinHeight = 29 };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    private static Button IconButton(string glyph, string tooltip, Action click)
    {
        var button = Button(glyph, tooltip, click);
        button.Classes.Add("ginga-icon");
        button.Width = 29;
        button.FontSize = 16;
        button.VerticalAlignment = VerticalAlignment.Center;
        Avalonia.Automation.AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static TextBlock StatusText()
    {
        var label = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        label[!TextBlock.ForegroundProperty] = GingaTheme.Color("Muted");
        return label;
    }

    private static Border Surface(Control child, Thickness border)
    {
        var result = new Border { Child = child, BorderThickness = border };
        result[!Border.BackgroundProperty] = GingaTheme.Color("Surface");
        result[!Border.BorderBrushProperty] = GingaTheme.Color("Border");
        return result;
    }

    private Border MakeStatusBar()
    {
        var version = StatusText();
        version.Text = "v" + typeof(TerminalWindow).Assembly.GetName().Version?.ToString(3);
        var footer = new DockPanel { Height = 24, Margin = new Thickness(10, 0), LastChildFill = false };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
            Children = { sessionEncoding, sessionGrid, version } };
        DockPanel.SetDock(right, Dock.Right);
        footer.Children.Add(right);
        footer.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
            Children = { sessionStatus, sessionShell, commandStatus } });
        return Surface(footer, new Thickness(0, 1, 0, 0));
    }

    private void UpdateStatus()
    {
        var pane = activePane;
        sessionStatus.Text = pane is null ? "No session" : "●  " + pane.SessionStatus;
        sessionStatus[!TextBlock.ForegroundProperty] = GingaTheme.Color(pane?.SessionStatus == "Local session" ? "Success" : "Muted");
        sessionShell.Text = pane is null ? "" : pane.ShellName + (pane.ReadOnly ? " · Read-only" : "")
            + (active?.ZoomedFrame is not null ? " · Zoom" : "");
        sessionEncoding.Text = pane?.TerminalEncoding;
        sessionGrid.Text = pane?.GridSize;
    }

    private string DefaultDirectory
    {
        get
        {
            if (System.IO.Directory.Exists(settings.Directory))
                return settings.Directory!;
            string current = Environment.CurrentDirectory;
            if (OperatingSystem.IsMacOS() && current == "/")
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (System.IO.Directory.Exists(home))
                    return home;
            }
            return current;
        }
    }

    private void AddDefaultTab()
    {
        var profile = profiles.FirstOrDefault(item => item.Name == settings.Profile) ?? profiles.FirstOrDefault();
        if (profile is not null)
            AddTab(profile, DefaultDirectory);
    }

    private async Task AddTabHereAsync()
    {
        if (active is not { } tab || activePane is not { } pane)
            return;
        string folder = await pane.GetWorkingDirectoryAsync();
        if (tabs.Contains(tab) && IsVisible)
            AddTab(pane.Profile, folder);
    }

    private void AddTab(ShellProfile profile, string directory)
    {
        var pane = MakePane(profile, directory);
        var view = new Grid();
        var tab = new SessionTab(view, pane, profile, directory, $"{profile.Name} {++tabNumber}");
        view.Children.Add(FramePane(tab, pane));
        tabs.Add(tab);
        sessions.Children.Add(view);
        SelectTab(tab);
    }

    private TerminalPane MakePane(ShellProfile profile, string directory)
    {
        var pane = new TerminalPane(settings.ApplyShellOverrides(profile), directory, settings);
        pane.PresentationChanged += () =>
        {
            if (activePane == pane)
                UpdateStatus();
        };
        pane.ShellExited += () => CloseExitedPane(pane);
        pane.CommandCompleted += status =>
        {
            commandStatus.Text = status is int exitCode ? $"Command finished ({exitCode})" : "Command finished";
        };
        pane.FindRequested += () =>
        {
            if (activePane == pane)
                ShowSearch();
        };
        pane.ShellTitleChanged += () =>
        {
            if (activePane == pane)
                UpdateTitle();
        };
        pane.GotFocus += (_, _) =>
        {
            if (active is { } tab && tab.Frames.ContainsKey(pane))
            {
                activePane = pane;
                tab.FocusedPane = pane;
                UpdateTitle();
            }
        };
        return pane;
    }

    private void SelectTab(SessionTab tab)
    {
        active = tab;
        ResetSearch();
        foreach (var item in tabs)
            item.View.IsVisible = item == active;
        RefreshTabs();
        activePane = tab.FocusedPane;
        UpdateTitle();
        activePane.FocusInput();
    }

    private void UpdateTitle()
    {
        Title = activePane?.ShellTitle is { } title ? $"{title} — Ginga" : "Ginga";
        UpdateStatus();
    }

    private void ToggleCommandNotification()
    {
        if (activePane is not { HasCommandIntegration: true } pane)
        {
            commandStatus.Text = "Shell command markers unavailable";
            return;
        }
        pane.NotifyOnCompletion = !pane.NotifyOnCompletion;
        commandStatus.Text = pane.NotifyOnCompletion ? "Waiting for command to finish" : "";
    }

    private void ToggleReadOnlyPane()
    {
        if (activePane is not { } pane)
            return;
        pane.ReadOnly = !pane.ReadOnly;
        UpdateTitle();
    }

    private Border FramePane(SessionTab tab, TerminalPane pane)
    {
        var frame = new Border { Child = pane };
        tab.Frames.Add(pane, frame);
        var outputMenu = new ContextMenu();
        outputMenu.Items.Add(MenuAction("Copy", async () => await pane.CopyOutputAsync()));
        outputMenu.Items.Add(MenuAction("Paste", async () => await pane.PasteInputAsync()));
        outputMenu.Items.Add(MenuAction("Select all", pane.SelectAllOutput));
        outputMenu.Items.Add(MenuAction("Find", () => { FocusPane(tab, pane); ShowSearch(); }));
        outputMenu.Items.Add(MenuAction("Open source location in editor…", async () => await OpenSourceLocationAsync(pane)));
        var readOnly = MenuAction("Make read-only", () =>
        {
            pane.ReadOnly = !pane.ReadOnly;
            UpdateTitle();
        });
        outputMenu.Items.Add(readOnly);
        outputMenu.Opening += (_, _) => readOnly.Header = pane.ReadOnly ? "Allow input" : "Make read-only";
        outputMenu.Opening += (_, _) => ((MenuItem)outputMenu.Items[0]!).IsEnabled = pane.HasOutputSelection;
        frame.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Apps)
            {
                pane.FocusInput();
                outputMenu.Open(frame);
                args.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        frame.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (!pane.ApplicationTracksMouse && args.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)
                && args.GetCurrentPoint(frame).Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
            {
                pane.FocusInput();
                outputMenu.Open(frame);
                args.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        return frame;
    }

    private void UpdatePaneHeaders(SessionTab tab)
    {
        foreach (var (pane, frame) in tab.Frames)
        {
            if (tab.Frames.Count == 1)
            {
                if (frame.Child is DockPanel previous)
                    previous.Children.Remove(pane);
                frame.Child = pane;
                continue;
            }
            if (frame.Child is DockPanel)
                continue;
            frame.Child = null;
            var title = StatusText();
            title.Text = pane.ShellName;
            var bar = new DockPanel { Height = 30, Margin = new Thickness(8, 0, 4, 0) };
            var close = IconButton("×", $"Close {pane.ShellName} pane", () => TryCloseSplit(tab, pane));
            DockPanel.SetDock(close, Dock.Right);
            bar.Children.Add(close);
            bar.Children.Add(title);
            var wrapper = new DockPanel();
            var header = Surface(bar, new Thickness(0, 0, 0, 1));
            DockPanel.SetDock(header, Dock.Top);
            wrapper.Children.Add(header);
            wrapper.Children.Add(pane);
            frame.Child = wrapper;
        }
    }

    private void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen)
            WindowState = previousWindowState;
        else
        {
            previousWindowState = WindowState;
            WindowState = WindowState.FullScreen;
        }
    }

    private void SetWindowOpacity(int percentage)
    {
        double opacity = Math.Clamp(percentage, 30, 100) / 100d;
        TransparencyLevelHint = opacity < 1 ? [WindowTransparencyLevel.Transparent] : [WindowTransparencyLevel.None];
        Opacity = opacity;
    }

    private void ChangeTransparency(int percentage) => SetWindowOpacity((int)Math.Round(Opacity * 100) - percentage);

    private void RefreshTabs()
    {
        tabBar.Children.Clear();
        foreach (var item in tabs)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            var shellIcon = item.Profile.Name switch { "PowerShell" => "›_", "Command Prompt" => "▣", _ => "$" };
            var select = Button($"{shellIcon}  {item.Name}", item.Directory, () => SelectTab(item));
            select.Classes.Add("ginga-icon");
            int index = tabs.IndexOf(item);
            var menu = new ContextMenu();
            menu.Items.Add(MenuAction("Rename…", async () => await RenameTabAsync(item)));
            menu.Items.Add(MenuAction("Move left", () => MoveTab(item, -1), index > 0));
            menu.Items.Add(MenuAction("Move right", () => MoveTab(item, 1), index < tabs.Count - 1));
            select.ContextMenu = menu;
            header.Children.Add(select);
            header.Children.Add(IconButton("×", $"Close {item.Name}", () => { if (item.Frames.Keys.Any(pane => pane.ReadOnly)) commandStatus.Text = "Unlock read-only panes before closing"; else CloseTab(item); }));
            var tabFrame = new Border { BorderThickness = new Thickness(0, 0, 0, 2), Child = header };
            tabFrame.Classes.Add("ginga-tab");
            if (item == active)
                tabFrame.Classes.Add("active");
            tabBar.Children.Add(tabFrame);
            if (item == active)
                Avalonia.Threading.Dispatcher.UIThread.Post(tabFrame.BringIntoView, Avalonia.Threading.DispatcherPriority.Loaded);
        }

    }

    private static MenuItem MenuAction(string name, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = name, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private void MoveTab(SessionTab tab, int direction)
    {
        int index = tabs.IndexOf(tab);
        int target = index + direction;
        if (index < 0 || target < 0 || target >= tabs.Count)
            return;
        (tabs[index], tabs[target]) = (tabs[target], tabs[index]);
        RefreshTabs();
        activePane?.FocusInput();
    }

    private async Task RenameTabAsync(SessionTab tab)
    {
        var name = new TextBox { Text = tab.Name, MaxLength = 80 };
        var dialog = new Window { Title = "Rename tab", Width = 320, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false };
        void Save()
        {
            if (!string.IsNullOrWhiteSpace(name.Text))
            {
                tab.Name = name.Text.Trim();
                RefreshTabs();
                dialog.Close();
            }
        }
        var fields = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
        fields.Children.Add(name);
        fields.Children.Add(Button("Save", "Apply tab name", Save));
        dialog.Content = fields;
        dialog.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        name.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
                Save();
            else if (args.Key == Key.Escape)
                dialog.Close();
        };
        await dialog.ShowDialog(this);
        activePane?.FocusInput();
    }

    private void CloseTab(SessionTab tab)
    {
        int index = tabs.IndexOf(tab);
        ClosePanes(tab);
        sessions.Children.Remove(tab.View);
        tabs.Remove(tab);
        if (tabs.Count == 0)
        {
            tabBar.Children.Clear();
            active = null;
            activePane = null;
            UpdateTitle();
            ToolTip.SetTip(splitButton, "Split terminal");
        }
        else
            SelectTab(active == tab ? tabs[Math.Min(index, tabs.Count - 1)] : active!);
    }

    private void CloseExitedPane(TerminalPane pane)
    {
        var tab = tabs.FirstOrDefault(item => item.Frames.ContainsKey(pane));
        if (tab is null)
            return;

        if (tab.Frames.Count > 1)
        {
            CloseSplitPane(tab, pane);
            return;
        }

        CloseTab(tab);
        if (tabs.Count == 0)
            Close();
    }

    private static void ClosePanes(SessionTab tab)
    {
        foreach (var pane in tab.Frames.Keys)
            pane.CloseSession();
    }

    private static void ReplaceVisual(Grid parent, Control old, Control replacement)
    {
        int index = parent.Children.IndexOf(old);
        Grid.SetRow(replacement, Grid.GetRow(old));
        Grid.SetColumn(replacement, Grid.GetColumn(old));
        parent.Children.RemoveAt(index);
        parent.Children.Insert(index, replacement);
    }

    private void TryCloseSplit(SessionTab tab, TerminalPane pane)
    {
        if (pane.ReadOnly)
            commandStatus.Text = "Unlock this read-only pane before closing";
        else
            CloseSplitPane(tab, pane);
    }

    private void CloseSplitPane(SessionTab tab, TerminalPane pane)
    {
        RestorePaneZoom(tab);
        var frame = tab.Frames[pane];
        var branch = (SplitGrid)frame.Parent!;
        var parent = (Grid)branch.Parent!;
        var survivor = branch.First == frame ? branch.Second : branch.First;
        branch.Children.Remove(survivor);
        ReplaceVisual(parent, branch, survivor);
        branch.Children.Clear();
        tab.Frames.Remove(pane);
        if (tab.FocusedPane == pane)
            tab.FocusedPane = tab.Frames.First(item => survivor == item.Value || IsInside(item.Value, survivor)).Key;
        pane.CloseSession();
        UpdatePaneHeaders(tab);
        if (active == tab)
            FocusPane(tab, tab.FocusedPane);

        static bool IsInside(Control child, Control ancestor)
        {
            for (var parent = child.Parent; parent is not null; parent = parent.Parent)
                if (parent == ancestor)
                    return true;
            return false;
        }
    }

    private void ShowSplitMenu()
    {
        if (active is null)
            return;
        var menu = new ContextMenu();
        menu.Items.Add(MenuAction("Split side by side", () => OpenSplit(Orientation.Horizontal)));
        menu.Items.Add(MenuAction("Split top and bottom", () => OpenSplit(Orientation.Vertical)));
        menu.Items.Add(MenuAction("Split with chosen shell or folder…", async () => await ConfigureAsync(false, true)));
        if (active.Frames.Count > 1)
        {
            menu.Items.Add(MenuAction("Toggle pane zoom", TogglePaneZoom));
            menu.Items.Add(MenuAction("Close active split", () =>
            {
                if (active is { Frames.Count: > 1 } tab && activePane is { ReadOnly: false } pane)
                    CloseSplitPane(tab, pane);
            }, activePane?.ReadOnly == false));
        }
        menu.Open(splitButton);
    }

    private async void OpenSplit(Orientation orientation)
    {
        if (active is not { } tab || activePane is not { } pane)
            return;
        string directory = await pane.GetWorkingDirectoryAsync();
        if (active == tab && activePane == pane && tab.Frames.ContainsKey(pane))
            AddSplit(tab, pane, orientation, pane.Profile, directory);
    }

    private void AddSplit(SessionTab tab, TerminalPane target, Orientation orientation, ShellProfile profile, string directory)
    {
        RestorePaneZoom(tab);
        var targetFrame = tab.Frames[target];
        var parent = (Grid)targetFrame.Parent!;
        var pane = MakePane(profile, directory);
        var frame = FramePane(tab, pane);
        var branch = CreateSplit(orientation, .5);
        ReplaceVisual(parent, targetFrame, branch);
        AttachSplit(branch, targetFrame, frame);
        UpdatePaneHeaders(tab);
        FocusPane(tab, pane);
    }

    private static SplitGrid CreateSplit(Orientation orientation, double ratio)
    {
        var branch = new SplitGrid(orientation);
        var splitter = new GridSplitter { ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Background = Brushes.Transparent, MinWidth = 5, MinHeight = 5 };
        var divider = new Border { IsHitTestVisible = false };
        divider[!Border.BackgroundProperty] = GingaTheme.Color("Border");
        splitter.Template = new Avalonia.Controls.Templates.FuncControlTemplate<GridSplitter>((_, _) =>
            new Border { Background = Brushes.Transparent, Child = divider });
        var first = new GridLength(ratio, GridUnitType.Star);
        var second = new GridLength(1 - ratio, GridUnitType.Star);
        if (orientation == Orientation.Horizontal)
        {
            branch.ColumnDefinitions = [
                new ColumnDefinition(first) { MinWidth = 45 }, new ColumnDefinition(new GridLength(5)),
                new ColumnDefinition(second) { MinWidth = 45 }];
            splitter.ResizeDirection = GridResizeDirection.Columns;
            Grid.SetColumn(splitter, 1);
            divider.Width = 1;
            divider.HorizontalAlignment = HorizontalAlignment.Center;
        }
        else
        {
            branch.RowDefinitions = [
                new RowDefinition(first) { MinHeight = 42 }, new RowDefinition(new GridLength(5)),
                new RowDefinition(second) { MinHeight = 42 }];
            splitter.ResizeDirection = GridResizeDirection.Rows;
            Grid.SetRow(splitter, 1);
            divider.Height = 1;
            divider.VerticalAlignment = VerticalAlignment.Center;
        }
        branch.Children.Add(splitter);
        return branch;
    }

    private static void AttachSplit(SplitGrid branch, Control first, Control second)
    {
        Grid.SetRow(first, 0);
        Grid.SetColumn(first, 0);
        Grid.SetRow(second, branch.Direction == Orientation.Vertical ? 2 : 0);
        Grid.SetColumn(second, branch.Direction == Orientation.Horizontal ? 2 : 0);
        branch.Children.Insert(0, first);
        branch.Children.Add(second);
    }

    private static void RestorePaneZoom(SessionTab tab)
    {
        if (tab.ZoomedFrame is not { } frame || tab.ZoomParent is not { } parent)
            return;
        tab.View.Children.Remove(frame);
        // The placeholder keeps the original splitter position while the pane is enlarged.
        var placeholder = parent.Children.OfType<PanelZoomPlaceholder>().Single();
        ReplaceVisual(parent, placeholder, frame);
        tab.Root.IsVisible = true;
        tab.ZoomedFrame = null;
        tab.ZoomParent = null;
    }

    private sealed class PanelZoomPlaceholder : Border;

    private void TogglePaneZoom()
    {
        if (active is not { Frames.Count: > 1 } tab || activePane is not { } pane)
            return;
        if (tab.ZoomedFrame is not null)
            RestorePaneZoom(tab);
        else
        {
            var frame = tab.Frames[pane];
            var parent = (Grid)frame.Parent!;
            ReplaceVisual(parent, frame, new PanelZoomPlaceholder());
            tab.Root.IsVisible = false;
            Grid.SetRow(frame, 0);
            Grid.SetColumn(frame, 0);
            tab.View.Children.Add(frame);
            tab.ZoomedFrame = frame;
            tab.ZoomParent = parent;
        }
        FocusPane(tab, pane);
    }

    private void FocusPane(SessionTab tab, TerminalPane pane)
    {
        if (tab.ZoomedFrame is { } frame && frame != tab.Frames[pane])
            RestorePaneZoom(tab);
        activePane = tab.FocusedPane = pane;
        UpdateTitle();
        pane.FocusInput();
    }

    private void FocusOtherPane()
    {
        if (active is not { Frames.Count: > 1 } tab)
            return;
        var panes = tab.Frames.Keys.ToArray();
        FocusPane(tab, panes[(Array.IndexOf(panes, tab.FocusedPane) + 1) % panes.Length]);
    }

    private void FocusPaneDirection(int dx, int dy)
    {
        if (active is not { Frames.Count: > 1 } tab || tab.ZoomedFrame is not null)
            return;

        Point? Center(Border frame) => frame.TranslatePoint(new Point(frame.Bounds.Width / 2, frame.Bounds.Height / 2), tab.View);

        if (Center(tab.Frames[tab.FocusedPane]) is not { } origin)
            return;
        TerminalPane? closest = null;
        double bestScore = double.PositiveInfinity;
        foreach (var (pane, frame) in tab.Frames)
        {
            if (Center(frame) is not { } center)
                continue;
            var delta = center - origin;
            double forward = delta.X * dx + delta.Y * dy;
            double sideways = Math.Abs(delta.X * dy - delta.Y * dx);
            double score = forward + 3 * sideways;
            if (forward > 1 && score < bestScore)
            {
                closest = pane;
                bestScore = score;
            }
        }
        if (closest is not null)
            FocusPane(tab, closest);
    }

    private void ShowSearch()
    {
        searchBar.IsVisible = true;
        query.Focus();
    }

    private void HideSearch()
    {
        searchBar.IsVisible = false;
        activePane?.FocusInput();
    }

    private (TerminalPane Pane, int Row, int Start, int End)? searchMatch;

    private void ResetSearch()
    {
        searchMatch = null;
        searchStatus.Text = "";
    }

    private void Search(bool forward)
    {
        if (active is not { } tab || activePane is not { } selected || string.IsNullOrEmpty(query.Text))
        {
            ResetSearch();
            return;
        }

        string pattern = query.Text;
        var comparison = matchCase.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        try
        {
            var options = System.Text.RegularExpressions.RegexOptions.CultureInvariant;
            if (matchCase.IsChecked != true)
                options |= System.Text.RegularExpressions.RegexOptions.IgnoreCase;
            var expression = regexSearch.IsChecked == true
                ? new System.Text.RegularExpressions.Regex(pattern, options | System.Text.RegularExpressions.RegexOptions.NonBacktracking,
                    TimeSpan.FromMilliseconds(100))
                : null;
            IEnumerable<TerminalPane> panes = tabSearch.IsChecked == true ? tab.Frames.Keys : [selected];
            var hits = panes.SelectMany(pane => pane.FindMatches(pattern, comparison, expression)
                .Select(hit => (Pane: pane, hit.Row, hit.Start, hit.End))).ToList();
            if (hits.Count == 0)
            {
                searchStatus.Text = "No matches";
                searchMatch = null;
                return;
            }
            int previous = searchMatch is { } prior ? hits.IndexOf(prior) : -1;
            int index = previous < 0 ? (forward ? 0 : hits.Count - 1)
                : (previous + (forward ? 1 : hits.Count - 1)) % hits.Count;
            var hit = hits[index];
            if (tab.ZoomedFrame is { } frame && frame != tab.Frames[hit.Pane])
                RestorePaneZoom(tab);
            activePane = tab.FocusedPane = hit.Pane;
            hit.Pane.SelectSearchMatch((hit.Row, hit.Start, hit.End));
            searchMatch = hit;
            searchStatus.Text = $"{index + 1} / {hits.Count}";
            UpdateTitle();
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            searchStatus.Text = "Unsupported or invalid regular expression";
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            searchStatus.Text = "Search timed out";
        }
    }

    private bool TryApplyShortcuts(Dictionary<string, string>? overrides, out string error)
    {
        var proposed = new Dictionary<KeyGesture, WindowCommand>();
        foreach (var command in commands)
        {
            string value = overrides?.GetValueOrDefault(command.Id, command.DefaultShortcut) ?? command.DefaultShortcut;
            if (string.IsNullOrWhiteSpace(value))
                continue;
            try
            {
                var gesture = KeyGesture.Parse(value);
                if (gesture.Key == Key.None || (gesture.KeyModifiers == KeyModifiers.None && gesture.Key is < Key.F1 or > Key.F24))
                {
                    error = $"{command.Label} needs a modifier or a function key.";
                    return false;
                }
                if (!proposed.TryAdd(gesture, command))
                {
                    error = $"{value} is assigned to more than one command.";
                    return false;
                }
            }
            catch (Exception failure) when (failure is FormatException or ArgumentException or NotSupportedException)
            {
                error = $"Invalid shortcut for {command.Label}.";
                return false;
            }
        }
        shortcuts = proposed;
        error = "";
        return true;
    }

    private async Task ShowPaletteAsync()
    {
        var filter = new TextBox { PlaceholderText = "Find a command" };
        var list = new ListBox { MinHeight = 180, MaxHeight = 320 };
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
        panel.Children.Add(filter);
        panel.Children.Add(list);
        var dialog = new Window { Title = "Command palette", Width = 405, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        WindowCommand[] matching = [];
        void Refresh()
        {
            matching = commands.Where(command => command.Id != "palette" &&
                command.Label.Contains(filter.Text ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = matching.Select(command => command.Label).ToArray();
            list.SelectedIndex = matching.Length == 0 ? -1 : 0;
        }
        void RunSelection()
        {
            if (list.SelectedIndex >= 0)
                dialog.Close(matching[list.SelectedIndex]);
        }
        filter.TextChanged += (_, _) => Refresh();
        list.DoubleTapped += (_, _) => RunSelection();
        dialog.Opened += (_, _) => { Refresh(); filter.Focus(); };
        dialog.AddHandler(KeyDownEvent, (_, args) =>
        {
            switch (args.Key)
            {
                case Key.Escape: dialog.Close(); break;
                case Key.Enter: RunSelection(); break;
                case Key.Down when matching.Length > 0: list.SelectedIndex = Math.Min(list.SelectedIndex + 1, matching.Length - 1); break;
                case Key.Up when matching.Length > 0: list.SelectedIndex = Math.Max(list.SelectedIndex - 1, 0); break;
                default: return;
            }
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
        var chosen = await dialog.ShowDialog<WindowCommand?>(this);
        activePane?.FocusInput();
        chosen?.Run();
    }

    private async Task ConfigureShortcutsAsync()
    {
        var fields = new StackPanel { Margin = new Thickness(16), Spacing = 7 };
        fields.Children.Add(new TextBlock { Text = "Use Meta, Ctrl, Alt or Shift (for example Ctrl+Shift+T). Blank disables a shortcut.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var inputs = new Dictionary<string, TextBox>();
        foreach (var command in commands)
        {
            fields.Children.Add(new TextBlock { Text = command.Label });
            var input = new TextBox { Text = settings.Shortcuts?.GetValueOrDefault(command.Id, command.DefaultShortcut) ?? command.DefaultShortcut };
            fields.Children.Add(input);
            inputs.Add(command.Id, input);
        }
        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        fields.Children.Add(error);
        var dialog = new Window { Title = "Keyboard shortcuts", Width = 420, Height = 530,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new ScrollViewer { Content = fields } };
        fields.Children.Add(Button("Save", "Save keyboard shortcuts", () =>
        {
            var previous = shortcuts;
            var updated = inputs.ToDictionary(pair => pair.Key, pair => pair.Value.Text?.Trim() ?? "");
            if (!TryApplyShortcuts(updated, out string message))
                error.Text = message;
            else if (SaveSettings(settings with { Shortcuts = updated }, error))
                dialog.Close();
            else
                shortcuts = previous;
        }));
        await dialog.ShowDialog(this);
        activePane?.FocusInput();
    }

    private bool SaveSettings(TerminalSettings updated, TextBlock error)
    {
        try
        {
            updated.Save();
            settings = updated;
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            error.Text = failure.Message;
            return false;
        }
    }

    private async Task ConfigureAsync(bool defaults, bool split = false)
    {
        var splitTab = split ? active : null;
        var splitPane = split ? activePane : null;
        var orientation = new ComboBox { ItemsSource = new[] { "Side by side", "Top and bottom" }, SelectedIndex = 0 };
        var profile = new ComboBox { ItemsSource = profiles.Select(item => item.Name).ToArray(), SelectedItem = splitPane?.ShellName ?? settings.Profile };
        if (profile.SelectedIndex < 0)
            profile.SelectedIndex = 0;
        var directory = new TextBox { Text = splitPane is null ? DefaultDirectory : await splitPane.GetWorkingDirectoryAsync() };
        var font = new TextBox { Text = settings.FontFamily };
        var size = new NumericUpDown { Minimum = 9, Maximum = 32, Value = settings.FontSize };
        var theme = new ComboBox { ItemsSource = GingaTheme.Themes.Select(item => item.Name).ToArray(),
            SelectedItem = GingaTheme.Resolve(settings.Theme).Name };
        var light = new CheckBox { Content = "Light terminal", IsChecked = settings.Light };
        var arguments = new TextBox { AcceptsReturn = true, MinHeight = 55, MaxHeight = 95, PlaceholderText = "One argument per line. Blank uses defaults." };
        var environment = new TextBox { AcceptsReturn = true, MinHeight = 55, MaxHeight = 95, PlaceholderText = "NAME=value, one per line" };
        var error = new TextBlock();
        var fields = new StackPanel { Margin = new Thickness(16), Spacing = 7 };
        fields.Children.Add(new TextBlock { Text = "Shell" });
        fields.Children.Add(profile);
        fields.Children.Add(new TextBlock { Text = "Starting folder" });
        fields.Children.Add(directory);
        if (split)
            fields.Children.Add(orientation);
        if (defaults)
        {
            fields.Children.Add(new TextBlock { Text = "Font family and size" });
            fields.Children.Add(font);
            fields.Children.Add(size);
            fields.Children.Add(new TextBlock { Text = "Application theme" });
            fields.Children.Add(theme);
            fields.Children.Add(light);
            fields.Children.Add(new TextBlock { Text = "Appearance changes apply to newly opened panes." });
            fields.Children.Add(new TextBlock { Text = "Arguments for selected shell" });
            fields.Children.Add(arguments);
            fields.Children.Add(new TextBlock { Text = "Environment for selected shell" });
            fields.Children.Add(environment);
            void LoadShellFields()
            {
                arguments.PlaceholderText = profile.SelectedItem as string == "Command Prompt"
                    ? "CMD command line, for example /d /k echo Ready. Blank uses defaults."
                    : "One argument per line. Blank uses defaults.";
                var value = settings.Shells?.GetValueOrDefault(profile.SelectedItem as string ?? "");
                arguments.Text = string.Join('\n', value?.Arguments ?? []);
                environment.Text = value is null ? "" : string.Join('\n', value.Environment.Select(pair => $"{pair.Key}={pair.Value}"));
            }
            profile.SelectionChanged += (_, _) => LoadShellFields();
            LoadShellFields();
        }

        var dialog = new Window { Title = defaults ? "Ginga Settings" : split ? "New split" : "New terminal tab",
            Width = 435, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, MaxHeight = 620,
            Content = new ScrollViewer { Content = fields } };
        if (defaults)
            fields.Children.Add(Button("Selection and clipboard…", "Selection, clipboard and window settings", async () =>
            {
                dialog.Close();
                await ConfigureInteractionAsync();
            }));
        fields.Children.Add(error);
        fields.Children.Add(Button(defaults ? "Save" : "Open", defaults ? "Save defaults" : "Open tab", () =>
        {
            var selected = profiles.FirstOrDefault(item => item.Name == profile.SelectedItem as string);
            if (selected is null || !System.IO.Directory.Exists(directory.Text))
            {
                error.Text = "Choose a shell and an existing folder.";
                return;
            }
            if (defaults)
            {
                if (string.IsNullOrWhiteSpace(font.Text))
                {
                    error.Text = "Enter a font family.";
                    return;
                }

                var variables = new Dictionary<string, string>(OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (string line in (environment.Text ?? "").ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    int separator = line.IndexOf('=');
                    string name = separator > 0 ? line[..separator].Trim() : "";
                    if (name.Length == 0 || name.Any(char.IsWhiteSpace) || line.Contains('\0')
                        || !variables.TryAdd(name, line[(separator + 1)..]))
                    {
                        error.Text = "Enter unique environment variables as NAME=value.";
                        return;
                    }
                }
                string[] args = (arguments.Text ?? "").ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (args.Any(argument => argument.Contains('\0')))
                {
                    error.Text = "Shell arguments cannot contain NUL characters.";
                    return;
                }
                var overrides = new Dictionary<string, ShellOverrides>(settings.Shells ?? []);
                overrides[selected.Name] = new(args.Length == 0 ? null : args, variables);
                var updated = settings with { FontFamily = font.Text, FontSize = (int)(size.Value ?? 13),
                    Light = light.IsChecked == true, Profile = selected.Name, Directory = directory.Text, Shells = overrides, Theme = theme.SelectedItem as string };
                if (!SaveSettings(updated, error))
                    return;
                var updatedTheme = GingaTheme.Resolve(updated.Theme);
                updatedTheme.Apply(this);
                foreach (var tab in tabs)
                    foreach (var pane in tab.Frames.Keys)
                        pane.ApplyTheme(updatedTheme);
            }
            else if (!split)
                AddTab(selected, directory.Text!);
            else if (active == splitTab && splitTab is not null && splitPane is not null && splitTab.Frames.ContainsKey(splitPane))
                AddSplit(splitTab, splitPane, orientation.SelectedIndex == 0 ? Orientation.Horizontal : Orientation.Vertical,
                    selected, directory.Text!);
            dialog.Close();
        }));
        await dialog.ShowDialog(this);
    }

    private async Task ConfigureInteractionAsync()
    {
        var values = settings.Interaction ?? new TerminalInteraction();
        var fields = new StackPanel { Margin = new Thickness(16), Spacing = 7 };
        CheckBox Check(string label, bool value)
        {
            var field = new CheckBox { Content = label, IsChecked = value };
            fields.Children.Add(field);
            return field;
        }
        var autoCopy = Check("Copy mouse selection immediately", values.CopyOnSelect);
        var rich = Check("Include HTML and RTF when copying", values.RichCopy);
        var singleLine = Check("Copy as one line", values.SingleLine);
        var ansi = Check("Include ANSI styles in copied plain text", values.CopyAnsi);
        var trim = Check("Trim spaces at the end of block selections", values.TrimBlock);
        var keep = Check("Keep selection after copying", values.KeepSelection);
        var detect = Check("Detect web links in output", values.DetectUrls);
        var defaults = Check("Use Windows Console defaults", values.UseWindowsDefaults);
        defaults.IsVisible = OperatingSystem.IsWindows();
        var filter = Check("Replace smart quotes and non-breaking spaces on paste", values.FilterPaste);
        var block = Check("Use block selection by default", values.BlockByDefault);
        var reflow = Check("Reflow output when the window width changes", values.Reflow);
        var extended = Check("Extend selections with keyboard shortcuts", values.ExtendedSelection);
        var leadingZeros = Check("Skip leading zeros when double-clicking numbers", values.TrimLeadingZeros);
        var color = new TextBox { Text = values.SelectionColor, PlaceholderText = "Selection highlight, for example #385A73" };
        var delimiters = new TextBox { Text = values.WordDelimiters, PlaceholderText = "Additional word delimiters" };
        var opacity = new NumericUpDown { Minimum = 30, Maximum = 100, Value = values.Opacity,
            PlaceholderText = "Opacity percentage (30–100)" };
        fields.Children.Add(color);
        fields.Children.Add(delimiters);
        fields.Children.Add(opacity);
        var error = new TextBlock();
        fields.Children.Add(error);
        var dialog = new Window { Title = "Selection and clipboard", Width = 460, Height = 570,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new ScrollViewer { Content = fields } };
        fields.Children.Add(Button("Save", "Save selection and clipboard settings", () =>
        {
            string? highlight = string.IsNullOrWhiteSpace(color.Text) ? null : color.Text.Trim();
            if (highlight is not null && !Avalonia.Media.Color.TryParse(highlight, out _))
            {
                error.Text = "Enter a valid selection color.";
                return;
            }
            var updated = values with { CopyOnSelect = autoCopy.IsChecked == true, RichCopy = rich.IsChecked == true,
                SingleLine = singleLine.IsChecked == true, CopyAnsi = ansi.IsChecked == true, TrimBlock = trim.IsChecked == true,
                KeepSelection = keep.IsChecked == true, DetectUrls = detect.IsChecked == true, FilterPaste = filter.IsChecked == true,
                UseWindowsDefaults = defaults.IsChecked == true, SelectionColor = highlight, BlockByDefault = block.IsChecked == true,
                Reflow = reflow.IsChecked == true, ExtendedSelection = extended.IsChecked == true, TrimLeadingZeros = leadingZeros.IsChecked == true,
                WordDelimiters = string.IsNullOrEmpty(delimiters.Text) ? null : delimiters.Text,
                Opacity = (int?)opacity.Value };
            if (!SaveSettings(settings with { Interaction = updated }, error))
                return;
            var applied = settings.InteractionDefaults;
            SetWindowOpacity(applied.Opacity ?? 100);
            foreach (var tab in tabs)
            {
                foreach (var pane in tab.Frames.Keys)
                    pane.ApplyInteraction(applied);
            }
            dialog.Close();
        }));
        await dialog.ShowDialog(this);
        activePane?.FocusInput();
    }
}
