using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace Ginga;

internal sealed class TerminalWindow : Window
{
    private sealed class SessionTab(Grid view, TerminalPane first, ShellProfile profile, string directory, string name)
    {
        public Grid View { get; } = view;
        public TerminalPane First { get; set; } = first;
        public ShellProfile Profile { get; } = profile;
        public string Directory { get; } = directory;
        public string Name { get; set; } = name;
        public TerminalPane? Second { get; set; }
        public Dictionary<TerminalPane, Border> Frames { get; } = [];
        public TerminalPane FocusedPane { get; set; } = first;
    }

    private readonly IReadOnlyList<ShellProfile> profiles = ShellSession.Profiles();
    private TerminalSettings settings = TerminalSettings.Load();
    private readonly List<SessionTab> tabs = [];
    private readonly Grid sessions = new();
    private readonly StackPanel tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly StackPanel searchBar = new() { Orientation = Orientation.Horizontal, Spacing = 6, IsVisible = false };
    private readonly TextBox query = new() { PlaceholderText = "Find in output", Width = 200 };
    private readonly TextBlock searchStatus = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button splitButton;
    private readonly TextBlock sessionStatus = StatusText();
    private readonly TextBlock sessionShell = StatusText();
    private readonly TextBlock sessionEncoding = StatusText();
    private readonly TextBlock sessionGrid = StatusText();
    private sealed record WindowCommand(string Id, string Label, string DefaultShortcut, Action Run);
    private readonly WindowCommand[] commands;
    private Dictionary<KeyGesture, WindowCommand> shortcuts = [];
    private SessionTab? active;
    private TerminalPane? activePane;
    private WindowState previousWindowState = WindowState.Normal;
    private int tabNumber;

    public TerminalWindow()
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
            new("close-split", "Close split", "", () => { if (active?.Second is not null) Split(); }),
            new("rename-tab", "Rename tab", "", async () => { if (active is { } tab) await RenameTabAsync(tab); }),
            new("tab-left", "Move tab left", "", () => { if (active is { } tab) MoveTab(tab, -1); }),
            new("tab-right", "Move tab right", "", () => { if (active is { } tab) MoveTab(tab, 1); }),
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
        root.Children.Add(searchBar);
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
                || (command.Id == "focus-pane" && active?.Second is null))
                return;
            command.Run();
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
        Opened += (_, _) => AddDefaultTab();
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
            Children = { sessionStatus, sessionShell } });
        return Surface(footer, new Thickness(0, 1, 0, 0));
    }

    private void UpdateStatus()
    {
        var pane = activePane;
        sessionStatus.Text = pane is null ? "No session" : "●  " + pane.SessionStatus;
        sessionStatus[!TextBlock.ForegroundProperty] = GingaTheme.Color(pane?.SessionStatus == "Local session" ? "Success" : "Muted");
        sessionShell.Text = pane?.ShellName;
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
            AddTab(tab.Profile, folder);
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
            if (active is { } tab && (tab.First == pane || tab.Second == pane))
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
        ToolTip.SetTip(splitButton, tab.Second is null ? "Split terminal" : "Close split");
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
        foreach (var tab in tabs)
        {
            foreach (var (pane, frame) in tab.Frames)
            {
                if (pane == activePane)
                    frame.Classes.Add("active");
                else
                    frame.Classes.Remove("active");
            }
        }
        UpdateStatus();
    }

    private Border FramePane(SessionTab tab, TerminalPane pane)
    {
        var frame = new Border { Child = pane, BorderThickness = new Thickness(2, 0, 0, 0) };
        frame.Classes.Add("ginga-pane");
        tab.Frames.Add(pane, frame);
        var outputMenu = new ContextMenu();
        outputMenu.Items.Add(MenuAction("Copy", async () => await pane.CopyOutputAsync()));
        outputMenu.Items.Add(MenuAction("Paste", async () => await pane.PasteInputAsync()));
        outputMenu.Items.Add(MenuAction("Select all", pane.SelectAllOutput));
        outputMenu.Items.Add(MenuAction("Find", ShowSearch));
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
            if (tab.Second is null)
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
            var close = IconButton("×", $"Close {pane.ShellName} pane", () => CloseSplitPane(tab, pane));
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
            header.Children.Add(IconButton("×", $"Close {item.Name}", () => CloseTab(item)));
            var tabFrame = new Border { BorderThickness = new Thickness(0, 2, 0, 0), Child = header };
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
        var tab = tabs.FirstOrDefault(item => item.First == pane || item.Second == pane);
        if (tab is null)
            return;

        if (tab.Second is not null)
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
        tab.First.CloseSession();
        tab.Second?.CloseSession();
    }

    private void Split()
    {
        if (active is not { } tab)
            return;
        if (tab.Second is { } previous)
        {
            CloseSplitPane(tab, previous);
            return;
        }
        OpenSplit(Orientation.Horizontal);
    }

    private void CloseSplitPane(SessionTab tab, TerminalPane pane)
    {
        var survivor = tab.First == pane ? tab.Second! : tab.First;
        pane.CloseSession();
        var survivorFrame = tab.Frames[survivor];
        tab.Frames.Remove(pane);
        for (int i = tab.View.Children.Count - 1; i >= 0; i--)
        {
            if (tab.View.Children[i] != survivorFrame)
                tab.View.Children.RemoveAt(i);
        }
        Grid.SetColumn(survivorFrame, 0);
        Grid.SetRow(survivorFrame, 0);
        tab.View.ColumnDefinitions.Clear();
        tab.View.RowDefinitions.Clear();
        tab.First = tab.FocusedPane = survivor;
        tab.Second = null;
        UpdatePaneHeaders(tab);
        if (active == tab)
        {
            ToolTip.SetTip(splitButton, "Split terminal");
            activePane = survivor;
            UpdateTitle();
            survivor.FocusInput();
        }
    }

    private void ShowSplitMenu()
    {
        if (active?.Second is not null)
        {
            Split();
            return;
        }
        var menu = new ContextMenu();
        menu.Items.Add(MenuAction("Split side by side", () => OpenSplit(Orientation.Horizontal)));
        menu.Items.Add(MenuAction("Split top and bottom", () => OpenSplit(Orientation.Vertical)));
        menu.Open(splitButton);
    }

    private void OpenSplit(Orientation orientation)
    {
        if (active is not { Second: null } tab)
            return;
        var pane = MakePane(tab.Profile, tab.Directory);
        tab.Second = pane;
        ToolTip.SetTip(splitButton, "Close split");
        var frame = FramePane(tab, pane);
        var splitter = new GridSplitter { ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Background = Brushes.Transparent, MinWidth = 5, MinHeight = 5 };
        var divider = new Border { IsHitTestVisible = false };
        divider[!Border.BackgroundProperty] = GingaTheme.Color("Border");
        splitter.Template = new Avalonia.Controls.Templates.FuncControlTemplate<GridSplitter>((_, _) =>
            new Border { Background = Brushes.Transparent, Child = divider });
        if (orientation == Orientation.Horizontal)
        {
            tab.View.ColumnDefinitions = new ColumnDefinitions("*,5,*");
            foreach (int index in new[] { 0, 2 })
                tab.View.ColumnDefinitions[index].MinWidth = 45;
            splitter.ResizeDirection = GridResizeDirection.Columns;
            Grid.SetColumn(splitter, 1);
            divider.Width = 1;
            divider.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(frame, 2);
        }
        else
        {
            tab.View.RowDefinitions = new RowDefinitions("*,5,*");
            foreach (int index in new[] { 0, 2 })
                tab.View.RowDefinitions[index].MinHeight = 42;
            splitter.ResizeDirection = GridResizeDirection.Rows;
            Grid.SetRow(splitter, 1);
            divider.Height = 1;
            divider.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(frame, 2);
        }
        tab.View.Children.Add(splitter);
        tab.View.Children.Add(frame);
        UpdatePaneHeaders(tab);
        activePane = tab.FocusedPane = pane;
        UpdateTitle();
        pane.FocusInput();
    }

    private void FocusOtherPane()
    {
        if (active is not { Second: { } second } tab)
            return;
        activePane = tab.FocusedPane = activePane == second ? tab.First : second;
        UpdateTitle();
        activePane.FocusInput();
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

    private void Search(bool forward)
    {
        bool found = activePane?.Find(query.Text ?? "", forward) == true;
        searchStatus.Text = string.IsNullOrEmpty(query.Text) || found ? "" : "No matches";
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

    private async Task ConfigureAsync(bool defaults)
    {
        var profile = new ComboBox { ItemsSource = profiles.Select(item => item.Name).ToArray(), SelectedItem = settings.Profile };
        if (profile.SelectedIndex < 0)
            profile.SelectedIndex = 0;
        var directory = new TextBox { Text = DefaultDirectory };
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

        var dialog = new Window { Title = defaults ? "Ginga Settings" : "New terminal tab",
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
            else
                AddTab(selected, directory.Text!);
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
                tab.First.ApplyInteraction(applied);
                tab.Second?.ApplyInteraction(applied);
            }
            dialog.Close();
        }));
        await dialog.ShowDialog(this);
        activePane?.FocusInput();
    }
}
