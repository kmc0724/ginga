using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Porta.Pty;

namespace Ginga;

internal sealed class TerminalPane : UserControl
{
    private const double PaddingSize = 12;
    private static readonly IBrush SelectionForeground = Brush.Parse("#FFFFFF");
    private IBrush selectionBackground;
    private TerminalInteraction interaction;
    private static readonly IBrush[] AnsiPalette =
    [
        Brush.Parse("#101716"), Brush.Parse("#E87575"), Brush.Parse("#8BC58F"), Brush.Parse("#E3C183"),
        Brush.Parse("#89A8EB"), Brush.Parse("#D39ACF"), Brush.Parse("#83CCC9"), Brush.Parse("#DCE6E3"),
        Brush.Parse("#64726E"), Brush.Parse("#FFA0A0"), Brush.Parse("#ADDEA7"), Brush.Parse("#FFDC9B"),
        Brush.Parse("#AEC5FF"), Brush.Parse("#F4BAF2"), Brush.Parse("#A6EEE8"), Brush.Parse("#F5FAF8")
    ];
    private readonly TerminalScreen screen = new();
    private readonly ScrollBar historyBar = new() { Orientation = Avalonia.Layout.Orientation.Vertical,
        Width = 12, SmallChange = 3, IsEnabled = false };
    private bool updatingScrollBar;
    private readonly Canvas wideGlyphs = new() { IsHitTestVisible = false };
    private readonly Canvas overlay = new() { IsHitTestVisible = false };
    private readonly Border terminalCaret = new() { Width = 2, IsHitTestVisible = false };
    private readonly TerminalInputBox inputBox;
    private readonly TextBlock pendingHangul = new() { IsHitTestVisible = false };
    private readonly StringBuilder committedJamo = new();
    private readonly TextBlock display = new()
    {
        FontFamily = new FontFamily(OperatingSystem.IsWindows() ? "Consolas" : "Menlo"),
        FontSize = 13,
        LineHeight = 19,
        Foreground = new SolidColorBrush(Color.Parse("#DCE6E3")),
        IsHitTestVisible = false
    };
    private readonly double cellWidth;
    private IBrush themeBackground;
    private readonly bool lightTerminal;
    private int? appliedForeground;
    private int? appliedBackground;
    private readonly ShellProfile profile;
    private readonly string directory;
    public string? ShellTitle => screen.ReportedTitle;
    public string ShellName => profile.Name;
    public ShellProfile Profile => profile;
    private bool readOnly;
    public bool ReadOnly
    {
        get => readOnly;
        set
        {
            if (readOnly == value)
                return;
            readOnly = value;
            if (value)
                TakeJamo();
        }
    }
    public bool HasCommandIntegration => screen.CommandIntegration;
    public bool NotifyOnCompletion { get; set; }
    public event Action<int?>? CommandCompleted;
    public string SessionStatus => shellFinished ? (shellFailed ? "Shell error" : "Exited")
        : shell is not null ? "Local session" : "Starting";
    public string GridSize => $"{screen.Columns} × {screen.Rows}";
    public string TerminalEncoding => Encoding.UTF8.WebName.ToUpperInvariant();
    public event Action? PresentationChanged;
    private bool shellFailed;
    public event Action? ShellTitleChanged;
    public event Action? FindRequested;
    public event Action? ShellExited;
    private readonly bool cmdFileCompletion;
    private bool started;
    private IPtyConnection? shell;
    private Task lastWrite = Task.CompletedTask;
    private bool closed;
    private bool shellFinished;
    private bool submittedCommand;
    private double wheelRows;
    private int selectionAnchor;
    private int selectionCaret;
    private bool blockSelection;
    private bool singleCellBlock;
    private bool marking;
    private bool keyboardSelection;
    private int dragClickCount;
    private (int Start, int End) dragOrigin;
    private IPointer? selectionPointer;
    private int? mouseButton;
    private (int Column, int Row)? lastMouseCell;

    private string? preservedSelection;
    private bool HasSelection => selectionAnchor != selectionCaret || singleCellBlock || preservedSelection is not null;
    private bool HasCmdShortcuts => OperatingSystem.IsWindows() && profile.Name == "Command Prompt" && interaction.CtrlShortcuts;
    private bool IsConsoleView => !screen.IsAlternateScreen && screen.MouseMode == 0 && !screen.BracketedPaste;

    public TerminalPane(ShellProfile profile, string directory, TerminalSettings settings)
    {
        this.profile = profile;
        screen.CommandFinished += status =>
        {
            if (!NotifyOnCompletion)
                return;
            NotifyOnCompletion = false;
            CommandCompleted?.Invoke(status);
        };
        this.directory = directory;
        cmdFileCompletion = profile.Name == "Command Prompt" && CmdFileCompletionEnabled(profile.Arguments);
        interaction = settings.InteractionDefaults;
        screen.ReflowOnResize = interaction.Reflow;
        screen.WordDelimiters = interaction.WordDelimiters;
        selectionBackground = new SolidColorBrush(Color.TryParse(interaction.SelectionColor ?? "", out var highlight)
            ? highlight : Color.Parse("#385A73"));
        display.FontSize = settings.FontSize;
        display.LineHeight = settings.FontSize + 6;
        display.FontFamily = new FontFamily(settings.FontFamily);
        lightTerminal = settings.Light;
        var theme = GingaTheme.Resolve(settings.Theme);
        display.Foreground = Brush.Parse(lightTerminal ? "#202826" : theme.Text);
        cellWidth = new FormattedText("M", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(display.FontFamily), display.FontSize, display.Foreground).Width;
        Background = themeBackground = Brush.Parse(lightTerminal ? "#F6F5F0" : theme.Background);
        pendingHangul.FontFamily = display.FontFamily;
        pendingHangul.FontSize = display.FontSize;
        pendingHangul.Foreground = display.Foreground;
        pendingHangul.Background = Background;
        pendingHangul.LineHeight = display.LineHeight;
        pendingHangul.TextDecorations = TextDecorations.Underline;
        pendingHangul.IsVisible = false;
        inputBox = new TerminalInputBox(CommitInput)
        {
            FontFamily = display.FontFamily,
            FontSize = display.FontSize,
            Foreground = display.Foreground,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CaretBrush = Brushes.Transparent,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            Height = display.LineHeight,
            IsTabStop = false,
            IsHitTestVisible = false,
            Template = new FuncControlTemplate<TextBox>((box, scope) =>
            {
                var presenter = new TextPresenter
                {
                    FontFamily = box.FontFamily,
                    FontSize = box.FontSize,
                    Foreground = box.Foreground,
                    CaretBrush = Brushes.Transparent
                };
                scope.Register("PART_TextPresenter", presenter);
                return presenter;
            })
        };
        overlay.Children.Add(pendingHangul);
        overlay.Children.Add(terminalCaret);
        overlay.Children.Add(inputBox);
        inputBox.LostFocus += (_, _) => FlushJamo();
        var layer = new Grid();
        layer.Children.Add(display);
        layer.Children.Add(wideGlyphs);
        layer.Children.Add(overlay);
        var content = new DockPanel();
        DockPanel.SetDock(historyBar, Dock.Right);
        content.Children.Add(historyBar);
        content.Children.Add(new Border { Padding = new Thickness(PaddingSize), Child = layer, ClipToBounds = true });
        Content = content;
        historyBar.ValueChanged += (_, _) =>
        {
            if (!updatingScrollBar && screen.Scroll(screen.AvailableHistory - (int)Math.Round(historyBar.Value) - screen.ScrollOffset))
            {
                ClearSelection();
                RenderScreen();
            }
        };
        Focusable = true;
        SizeChanged += async (_, _) =>
        {
            ResizeTerminal();
            if (!started && !closed && Bounds.Width > 0 && Bounds.Height > 0)
            {
                started = true;
                RenderScreen();
                await RunShellAsync();
            }
        };
        TextInput += (_, input) => input.Handled = input.Text is { } text && CommitInput(text);
        AddHandler(KeyDownEvent, HandleKey, RoutingStrategies.Tunnel);
        PointerPressed += BeginSelection;
        PointerMoved += ExtendSelection;
        PointerReleased += EndSelection;
        PointerCaptureLost += (_, _) =>
        {
            selectionPointer = null;
            mouseButton = null;
        };
        PointerWheelChanged += (_, input) =>
        {
            if (ApplicationTracksMouse && !input.KeyModifiers.HasFlag(KeyModifiers.Shift)
                && input.Delta.Y != 0 && ReportMouse(input, input.Delta.Y > 0 ? 64 : 65))
            {
                input.Handled = true;
                return;
            }

            wheelRows += input.Delta.Y * 3;
            int rows = (int)wheelRows;
            wheelRows -= rows;
            if (screen.Scroll(rows))
            {
                ClearSelection();
                RenderScreen();
            }
            input.Handled = true;
        };
    }

    private string lastQuery = "";
    private int matchIndex = -1;

    public bool Find(string query, bool forward)
    {
        if (lastQuery != query)
            matchIndex = -1;
        lastQuery = query;
        ClearSelection();
        var match = string.IsNullOrEmpty(query) ? null : screen.Find(query, forward, ref matchIndex);
        if (match is { } hit)
            (selectionAnchor, selectionCaret) = hit;
        RenderScreen();
        return match is not null;
    }

    public List<(int Row, int Start, int End)> FindMatches(string query, StringComparison comparison,
        System.Text.RegularExpressions.Regex? expression) => screen.FindMatches(query, comparison, expression);

    public void SelectSearchMatch((int Row, int Start, int End) hit)
    {
        ClearSelection();
        (selectionAnchor, selectionCaret) = screen.RevealMatch(hit);
        RenderScreen();
    }

    public string? SelectedOutputLine()
    {
        if (!HasSelection)
            return null;
        int start = Math.Min(selectionAnchor, selectionCaret);
        int column = (start % screen.Columns + screen.Columns) % screen.Columns;
        int first = start - column;
        return screen.GetLogicalLine(first);
    }

    public void JumpToCommand(bool forward)
    {
        if (screen.JumpToCommand(forward) is not { } hit)
            return;
        ClearSelection();
        (selectionAnchor, selectionCaret) = hit;
        RenderScreen();
    }

    public async Task CopyLastCommandOutputAsync()
    {
        if (screen.LastCommandOutput() is { } output && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(output);
    }

    public void FocusInput()
    {
        if (inputBox.Focus())
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!closed && IsEffectivelyVisible)
                inputBox.Focus();
        }, DispatcherPriority.Loaded);
    }

    public void ToggleMarkMode()
    {
        bool enable = !marking;
        ClearSelection();
        marking = enable;
        if (enable && screen.ScrollOffset == 0)
            selectionAnchor = selectionCaret = screen.CursorRow * screen.Columns + screen.CursorColumn;
        blockSelection = enable && interaction.BlockByDefault;
        FocusInput();
        RenderScreen();
    }

    public void SelectAllOutput()
    {
        ClearSelection();
        selectionAnchor = (screen.ScrollOffset - screen.AvailableHistory) * screen.Columns;
        selectionCaret = (screen.ScrollOffset + screen.Rows) * screen.Columns;
        FocusInput();
        RenderScreen();
    }

    private void SelectCmdInput()
    {
        if (marking || screen.ScrollOffset != 0 || screen.PromptInputBounds() is not { } input
            || input.Start == input.End
            || (!blockSelection && Math.Min(selectionAnchor, selectionCaret) == input.Start
                && Math.Max(selectionAnchor, selectionCaret) == input.End))
        {
            SelectAllOutput();
            return;
        }

        ClearSelection();
        (selectionAnchor, selectionCaret) = input;
        keyboardSelection = true;
        RenderScreen();
    }

    internal static bool CmdFileCompletionEnabled(string[] arguments)
    {
        // Only options before the /C or /K command string describe this CMD instance.
        bool? enabled = null;
        foreach (string option in arguments.SelectMany(arg => arg.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
        {
            if (option.StartsWith("/c", StringComparison.OrdinalIgnoreCase)
                || option.StartsWith("/k", StringComparison.OrdinalIgnoreCase))
                break;
            if (option.Equals("/f:on", StringComparison.OrdinalIgnoreCase))
                enabled = true;
            else if (option.Equals("/f:off", StringComparison.OrdinalIgnoreCase))
                enabled = false;
        }
        if (enabled.HasValue || !OperatingSystem.IsWindows())
            return enabled ?? false;

        try
        {
            const string path = @"Software\Microsoft\Command Processor";
            using var user = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path);
            using var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
            return UsesCtrlF("CompletionChar") || UsesCtrlF("PathCompletionChar");

            bool UsesCtrlF(string name) => (user?.GetValue(name) ?? machine?.GetValue(name)) is 6;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public void ToggleBlockSelection()
    {
        if (!HasSelection || preservedSelection is not null)
            return;
        int limit = screen.Rows * screen.Columns - 1;
        if (!blockSelection && (selectionAnchor < 0 || selectionCaret < 0 || selectionAnchor > limit || selectionCaret > limit))
            return;
        // Linear endpoints are exclusive on the right, whereas the rectangle includes its corner cells.
        if (selectionAnchor <= selectionCaret)
            selectionCaret += blockSelection ? 1 : -1;
        else if (selectionCaret < selectionAnchor)
            selectionAnchor += blockSelection ? 1 : -1;
        blockSelection = !blockSelection;
        singleCellBlock = blockSelection && selectionAnchor == selectionCaret;
        RenderScreen();
    }

    public void ApplyInteraction(TerminalInteraction updated)
    {
        interaction = updated;
        screen.ReflowOnResize = updated.Reflow;
        screen.WordDelimiters = updated.WordDelimiters;
        selectionBackground = new SolidColorBrush(Color.TryParse(updated.SelectionColor ?? "", out var color)
            ? color : Color.Parse("#385A73"));
        RenderScreen();
    }

    public void SwitchSelectionEndpoint()
    {
        if (!HasSelection)
            return;
        (selectionCaret, selectionAnchor) = (selectionAnchor, selectionCaret);
        if (marking)
        {
            int offset = screen.ScrollOffset;
            BringSelectionIntoView(selectionCaret);
            int shift = (screen.ScrollOffset - offset) * screen.Columns;
            selectionCaret += shift;
            selectionAnchor += shift;
        }
        RenderScreen();
    }

    public async Task<string> GetWorkingDirectoryAsync()
    {
        string? current = OperatingSystem.IsMacOS() && shell is { } connection
            ? await ShellSession.GetMacWorkingDirectoryAsync(connection.Pid)
            : screen.ReportedDirectory;
        return Directory.Exists(current) ? current! : directory;
    }

    public void CloseSession()
    {
        closed = true;
        StopShell();
    }

    private async void BeginSelection(object? sender, PointerPressedEventArgs input)
    {
        var point = input.GetCurrentPoint(display);
        if (ApplicationTracksMouse && !input.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            int? button = point.Properties.PointerUpdateKind switch
            {
                PointerUpdateKind.LeftButtonPressed => 0,
                PointerUpdateKind.MiddleButtonPressed => 1,
                PointerUpdateKind.RightButtonPressed => 2,
                _ => null
            };
            if (button is int code && ReportMouse(input, code))
            {
                FocusInput();
                mouseButton = code;
                input.Pointer.Capture(this);
                input.Handled = true;
                return;
            }
        }

        Point position = input.GetPosition(display);
        if (position.X < 0 || position.X > screen.Columns * cellWidth
            || position.Y < 0 || position.Y >= screen.Rows * display.LineHeight)
            return;

        if (point.Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
        {
            input.Handled = true;
            FocusInput();
            bool hadSelection = HasSelection;
            await HandleClipboardAsync(hadSelection ? Key.C : Key.V, clearSelectionAfterCopy: true);
            if (hadSelection && interaction.CopyOnSelect)
                await HandleClipboardAsync(Key.V);
            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
            return;

        FocusInput();
        marking = false;
        keyboardSelection = false;
        singleCellBlock = false;
        preservedSelection = null;
        bool extend = input.KeyModifiers.HasFlag(KeyModifiers.Shift) && HasSelection && input.ClickCount == 1;
        if (!extend)
            blockSelection = input.ClickCount == 1 && (input.KeyModifiers.HasFlag(KeyModifiers.Alt) != interaction.BlockByDefault);

        dragClickCount = input.ClickCount;
        int boundary = GetCellBoundary(position);
        dragOrigin = MouseSelectionUnit(position, boundary);
        if (!extend)
            selectionAnchor = dragOrigin.Start;
        selectionCaret = dragOrigin.End;
        selectionPointer = input.Pointer;
        input.Pointer.Capture(this);
        RenderScreen();
        input.Handled = true;
    }

    private void ExtendSelection(object? sender, PointerEventArgs input)
    {
        if (input.Pointer != selectionPointer && !input.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && (screen.MouseMode == 1003 || (screen.MouseMode == 1002 && mouseButton is not null)))
        {
            input.Handled = ReportMouse(input, 32 + (mouseButton ?? 3), movement: true);
            return;
        }

        if (input.Pointer != selectionPointer)
            return;

        Point position = input.GetPosition(display);
        int boundary = GetCellBoundary(position);
        var unit = MouseSelectionUnit(position, boundary);
        int anchor = selectionAnchor;
        int caret = unit.End;
        if (dragClickCount >= 2)
        {
            bool backward = unit.Start < dragOrigin.Start;
            anchor = backward ? dragOrigin.End : dragOrigin.Start;
            caret = backward ? unit.Start : unit.End;
        }
        if (caret != selectionCaret || anchor != selectionAnchor)
        {
            selectionAnchor = anchor;
            selectionCaret = caret;
            RenderScreen();
        }
        input.Handled = true;
    }

    private (int Start, int End) MouseSelectionUnit(Point position, int boundary)
    {
        if (dragClickCount < 2)
            return (boundary, boundary);
        int row = Math.Clamp((int)Math.Floor(position.Y / display.LineHeight), 0, screen.Rows - 1);
        int column = Math.Clamp((int)Math.Floor(position.X / cellWidth), 0, screen.Columns - 1);
        int start = row * screen.Columns;
        if (dragClickCount != 2)
            return (start, start + screen.Columns);
        var bounds = screen.GetWordBounds(start + column);
        if (interaction.TrimLeadingZeros)
        {
            string word = screen.GetSelectedText(bounds.Start, bounds.End);
            if (word.Length > 1 && word.All(char.IsAsciiDigit))
                bounds.Start += Math.Min(word.Length - 1, word.Length - word.TrimStart('0').Length);
        }
        return bounds;
    }

    private async void EndSelection(object? sender, PointerReleasedEventArgs input)
    {
        if (mouseButton is int code)
        {
            if (screen.MouseMode is 1000 or 1002 or 1003)
                ReportMouse(input, code, released: true, clamp: true);
            mouseButton = null;
            input.Pointer.Capture(null);
            input.Handled = true;
            return;
        }

        if (input.Pointer != selectionPointer)
            return;

        ExtendSelection(sender, input);
        input.Pointer.Capture(null);
        selectionPointer = null;
        if (interaction.CopyOnSelect && HasSelection)
            await HandleClipboardAsync(Key.C);
    }

    private bool ReportMouse(PointerEventArgs input, int code, bool released = false, bool movement = false, bool clamp = false)
    {
        if (closed || shell is not { } connection)
            return false;

        Point position = input.GetPosition(display);
        int column = (int)Math.Floor(position.X / cellWidth) + 1;
        int row = (int)Math.Floor(position.Y / display.LineHeight) + 1;
        if (clamp)
        {
            column = Math.Clamp(column, 1, screen.Columns);
            row = Math.Clamp(row, 1, screen.Rows);
        }
        if (column < 1 || row < 1 || column > screen.Columns || row > screen.Rows)
            return false;
        if (movement && lastMouseCell == (column, row))
            return true;

        lastMouseCell = (column, row);
        if (input.KeyModifiers.HasFlag(KeyModifiers.Alt))
            code |= 8;
        if (input.KeyModifiers.HasFlag(KeyModifiers.Control))
            code |= 16;

        byte[] bytes;
        if (screen.SgrMouse)
            bytes = Encoding.ASCII.GetBytes(FormattableString.Invariant($"\x1b[<{code};{column};{row}{(released ? 'm' : 'M')}"));
        else
        {
            if (column > 223 || row > 223)
                return true;
            if (released)
                code = (code & ~3) | 3;
            bytes = [27, (byte)'[', (byte)'M', (byte)(code + 32), (byte)(column + 32), (byte)(row + 32)];
        }

        if (!ReadOnly)
            lastWrite = WriteInputAsync(lastWrite, connection, bytes);
        return true;
    }

    private int GetCellBoundary(Point position)
    {
        if (blockSelection)
        {
            int y = Math.Clamp((int)Math.Floor(position.Y / display.LineHeight), 0, screen.Rows - 1);
            int x = Math.Clamp((int)Math.Floor(position.X / cellWidth), 0, screen.Columns - 1);
            return y * screen.Columns + x;
        }
        if (position.Y < 0)
            return 0;
        if (position.Y >= screen.Rows * display.LineHeight)
            return screen.Rows * screen.Columns;

        int row = (int)(position.Y / display.LineHeight);
        int column = Math.Clamp((int)Math.Round(position.X / cellWidth), 0, screen.Columns);
        return row * screen.Columns + column;
    }

    private void ClearSelection()
    {
        preservedSelection = null;
        blockSelection = false;
        singleCellBlock = false;
        marking = false;
        keyboardSelection = false;
        selectionAnchor = selectionCaret = 0;
        selectionPointer?.Capture(null);
        selectionPointer = null;
    }

    private static IBrush ColorBrush(int value)
    {
        if (value < 16)
            return AnsiPalette[value];

        if (value >= 0x1000000)
            return new SolidColorBrush(Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value));

        if (value >= 232)
        {
            byte gray = (byte)(8 + 10 * (value - 232));
            return new SolidColorBrush(Color.FromRgb(gray, gray, gray));
        }

        int index = value - 16;
        return new SolidColorBrush(Color.FromRgb(Level(index / 36), Level(index / 6 % 6), Level(index % 6)));

        static byte Level(int component) => (byte)(component == 0 ? 0 : 55 + component * 40);
    }

    public void ApplyTheme(GingaTheme theme)
    {
        if (!lightTerminal)
        {
            themeBackground = Brush.Parse(theme.Background);
            display.Foreground = Brush.Parse(theme.Text);
            if (appliedBackground is null)
                pendingHangul.Background = Background = themeBackground;
            if (appliedForeground is null)
                pendingHangul.Foreground = inputBox.Foreground = display.Foreground;
        }
        RenderScreen();
    }

    private void RenderScreen()
    {
        if (appliedForeground != screen.DefaultForeground)
        {
            appliedForeground = screen.DefaultForeground;
            pendingHangul.Foreground = inputBox.Foreground = appliedForeground is int color ? ColorBrush(color) : display.Foreground;
        }
        if (appliedBackground != screen.DefaultBackground)
        {
            appliedBackground = screen.DefaultBackground;
            pendingHangul.Background = Background = appliedBackground is int color ? ColorBrush(color) : themeBackground;
        }
        var inlines = new InlineCollection();
        wideGlyphs.Children.Clear();
        for (int row = 0; row < screen.Rows; row++)
        {
            if (row > 0)
                inlines.Add(new LineBreak());

            int column = 0;
            var (start, end) = SelectionForRow(row);
            foreach (var (text, style, selected, fixedCells) in screen.GetRowRuns(row, start, end,
                marking || keyboardSelection ? selectionCaret : null))
            {
                IBrush foreground = style.Foreground is int fg ? ColorBrush(fg) : inputBox.Foreground!;
                IBrush? background = style.Background is int bg ? ColorBrush(bg) : null;
                if (style.Reverse)
                    (foreground, background) = (background ?? Background!, foreground);
                if (selected)
                    (foreground, background) = (SelectionForeground, selectionBackground);
                var decorations = style.Underline ? TextDecorations.Underline : null;
                FontWeight weight = style.Bold ? FontWeight.Bold : FontWeight.Normal;

                if (fixedCells == 0)
                {
                    inlines.Add(new Run(text) { Foreground = foreground, Background = background, FontWeight = weight, TextDecorations = decorations });
                    column += text.Length;
                    continue;
                }

                // Keep the cells in the text line and draw fallback-font glyphs on the fixed grid.
                inlines.Add(new Run(new string(' ', fixedCells)));
                var glyph = new TextBlock
                {
                    Text = text, FontFamily = display.FontFamily, FontSize = display.FontSize,
                    FontWeight = weight, LineHeight = display.LineHeight,
                    Foreground = foreground, Background = background, TextDecorations = decorations,
                    Width = cellWidth * fixedCells, Height = display.LineHeight,
                    ClipToBounds = true
                };
                Canvas.SetLeft(glyph, column * cellWidth);
                Canvas.SetTop(glyph, row * display.LineHeight);
                wideGlyphs.Children.Add(glyph);
                column += fixedCells;
            }
        }
        display.Inlines = inlines;
        updatingScrollBar = true;
        historyBar.Maximum = screen.AvailableHistory;
        historyBar.ViewportSize = screen.Rows;
        historyBar.LargeChange = screen.Rows;
        historyBar.Value = screen.AvailableHistory - screen.ScrollOffset;
        historyBar.IsEnabled = screen.AvailableHistory > 0;
        updatingScrollBar = false;
        PositionInput();
    }

    private (int Start, int End) SelectionForRow(int row)
    {
        int start = Math.Min(selectionAnchor, selectionCaret);
        int end = Math.Max(selectionAnchor, selectionCaret);
        if (!blockSelection || (start == end && !singleCellBlock))
            return (start, end);
        int columns = screen.Columns;
        if (row < start / columns || row > end / columns)
            return (0, 0);
        int left = Math.Min(start % columns, end % columns);
        int right = Math.Max(start % columns, end % columns);
        return (row * columns + left, row * columns + right + 1);
    }

    private void PositionInput()
    {
        string pending = HangulComposition.Compose(committedJamo.ToString());
        int pendingColumns = 2 * pending.Length;
        pendingHangul.Text = pending;
        pendingHangul.IsVisible = pending.Length > 0;
        double caretX = screen.CursorColumn * cellWidth;
        double caretY = screen.CursorRow * display.LineHeight;
        terminalCaret.IsVisible = screen.CursorVisible && !marking && !keyboardSelection && !shellFinished;
        if (terminalCaret.IsVisible)
        {
            var (ink, paper) = CopyColors(screen.CursorTextStyle);
            Color color = Math.Abs(Brightness(ink) - Brightness(paper)) >= 80
                ? ink : Brightness(paper) >= 128 ? Colors.Black : Colors.White;
            if (terminalCaret.Background is not ISolidColorBrush brush || brush.Color != color)
                terminalCaret.Background = new SolidColorBrush(color);
            terminalCaret.Height = display.LineHeight - 4;
            double right = screen.Columns * cellWidth - terminalCaret.Width;
            double position = screen.CursorAtRightMargin ? right : caretX + pendingColumns * cellWidth;
            Canvas.SetLeft(terminalCaret, Math.Clamp(position, 0, Math.Max(0, right)));
            Canvas.SetTop(terminalCaret, caretY + 2);
        }
        Canvas.SetLeft(pendingHangul, caretX);
        Canvas.SetTop(pendingHangul, caretY);
        Canvas.SetLeft(inputBox, caretX + pendingColumns * cellWidth);
        Canvas.SetTop(inputBox, caretY);
        inputBox.Width = Math.Max(cellWidth, (screen.Columns - screen.CursorColumn - pendingColumns) * cellWidth);

        static double Brightness(Color color) => 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
    }

    private bool CommitInput(string text)
    {
        if (ReadOnly)
            return true;
        // macOS sometimes commits individual compatibility jamo before its IME starts composing.
        if (OperatingSystem.IsMacOS() && text.Length == 1 && HangulComposition.IsJamo(text[0]))
        {
            if (closed || shell is null)
                return false;
            committedJamo.Append(text);
            PositionInput();
            return true;
        }

        return Send(TakeJamo() + text);
    }

    private string TakeJamo()
    {
        if (committedJamo.Length == 0)
            return "";

        string composed = HangulComposition.Compose(committedJamo.ToString());
        committedJamo.Clear();
        PositionInput();
        return composed;
    }

    private void FlushJamo()
    {
        if (committedJamo.Length > 0)
            Send(TakeJamo());
    }

    private void ResizeTerminal()
    {
        Size size = Bounds.Size;
        if (closed || size.Width <= 0 || size.Height <= 0)
            return;

        int columns = Math.Max(1, (int)((size.Width - historyBar.Width - 2 * PaddingSize) / cellWidth));
        int rows = Math.Max(1, (int)((size.Height - 2 * PaddingSize) / display.LineHeight));
        if (columns == screen.Columns && rows == screen.Rows)
            return;

        string? selected = HasSelection ? GetSelectionText() : null;
        preservedSelection = null;
        int limit = screen.Rows * screen.Columns;
        if (blockSelection || marking || selectionAnchor < 0 || selectionCaret < 0 || selectionAnchor > limit || selectionCaret > limit)
            ClearSelection();
        screen.LeavePrompt();
        (selectionAnchor, selectionCaret) = screen.Resize(columns, rows, selectionAnchor, selectionCaret);
        if (selected is not null && selected != GetSelectionText())
            preservedSelection = selected;
        RenderScreen();
        ResizeShell();
        PresentationChanged?.Invoke();
    }

    private void ResizeShell()
    {
        try
        {
            shell?.Resize(screen.Columns, screen.Rows);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            // The PTY can close while a window resize is in flight.
        }
    }

    private async Task RunShellAsync()
    {
        bool closeOnExit = false;
        var renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        renderTimer.Tick += (_, _) =>
        {
            renderTimer.Stop();
            if (!closed)
                RenderScreen();
        };
        try
        {
            int columns = screen.Columns;
            int rows = screen.Rows;
            using IPtyConnection connection = await ShellSession.OpenAsync(columns, rows, profile, directory);
            if (closed)
            {
                connection.Kill();
                return;
            }

            shell = connection;
            PresentationChanged?.Invoke();
            if (columns != screen.Columns || rows != screen.Rows)
                ResizeShell();
            using var reader = new StreamReader(connection.ReaderStream, Encoding.UTF8, leaveOpen: true);
            var buffer = new char[8192];
            var turn = System.Diagnostics.Stopwatch.StartNew();
            int length;
            while ((length = await reader.ReadAsync(buffer.AsMemory())) > 0 && !closed)
            {
                string? selected = HasSelection ? GetSelectionText() : null;
                string? title = ShellTitle;
                screen.Write(buffer.AsSpan(0, length));
                if (title != ShellTitle)
                    ShellTitleChanged?.Invoke();
                string replies = screen.TakeReplies();
                if (replies.Length > 0)
                    lastWrite = WriteInputAsync(lastWrite, connection, Encoding.UTF8.GetBytes(replies));
                if (selected is not null && selected != GetSelectionText())
                    ClearSelection();
                if (!renderTimer.IsEnabled)
                    renderTimer.Start();
                if (turn.ElapsedMilliseconds >= 12)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    turn.Restart();
                }
            }
            if (!closed)
            {
                shellFinished = true;
                // The output stream can reach EOF before the process watcher records its exit.
                bool exited = connection.HasExited || await Task.Run(() => connection.WaitForExit(500));
                closeOnExit = exited && (connection.ExitCode == 0 || submittedCommand) && connection.ExitSignal == 0
                    && !ShellSession.KeepOutputOnExit(profile);
                if (!closed && !closeOnExit)
                {
                    RenderScreen();
                    ToolTip.SetTip(this, exited ? $"Shell exited ({connection.ExitCode})" : "Shell exited");
                }
            }
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception
            or InvalidOperationException or PlatformNotSupportedException)
        {
            if (!closed)
            {
                closeOnExit = false;
                shellFinished = true;
                shellFailed = true;
                terminalCaret.IsVisible = false;
                ToolTip.SetTip(this, "Shell error");
                display.Inlines?.Clear();
                wideGlyphs.Children.Clear();
                display.Text = error.Message;
            }
        }
        finally
        {
            renderTimer.Stop();
            shell = null;
            PresentationChanged?.Invoke();
        }
        if (closeOnExit && !closed)
            ShellExited?.Invoke();
    }

    private async void HandleKey(object? sender, KeyEventArgs input)
    {
        KeyModifiers clipboardKeys = OperatingSystem.IsMacOS()
            ? KeyModifiers.Meta : KeyModifiers.Control | KeyModifiers.Shift;
        Key clipboardKey = input.KeyModifiers == clipboardKeys && input.Key is Key.C or Key.V ? input.Key : Key.None;
        if (HasCmdShortcuts)
        {
            clipboardKey = (input.Key, input.KeyModifiers) switch
            {
                (Key.C, KeyModifiers.Control) when HasSelection => Key.C,
                (Key.Insert, KeyModifiers.Control) when HasSelection => Key.C,
                (Key.V, KeyModifiers.Control) => Key.V,
                (Key.Insert, KeyModifiers.Shift) => Key.V,
                _ => clipboardKey
            };
        }
        if (clipboardKey != Key.None)
        {
            input.Handled = true;
            await HandleClipboardAsync(clipboardKey, clearSelectionAfterCopy: HasCmdShortcuts && input.Key == Key.C
                && input.KeyModifiers == KeyModifiers.Control);
            return;
        }

        if (inputBox.IsComposing && input.KeyModifiers == KeyModifiers.None
            && input.Key is Key.Enter or Key.Back or Key.Tab or Key.Escape
                or Key.Up or Key.Down or Key.Left or Key.Right or Key.Delete
                or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            return;
        }

        if (marking && input.KeyModifiers == KeyModifiers.None && input.Key is Key.Enter or Key.Escape)
        {
            input.Handled = true;
            if (input.Key == Key.Enter && HasSelection)
                await HandleClipboardAsync(Key.C, clearSelectionAfterCopy: true);
            else
            {
                ClearSelection();
                RenderScreen();
            }
            return;
        }

        if (marking && input.Key == Key.Tab && input.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            input.Handled = true;
            NavigateLink(input.KeyModifiers == KeyModifiers.None);
            return;
        }

        if (marking && input.Key is Key.LeftAlt or Key.RightAlt)
        {
            input.Handled = true;
            StartLineMark();
            RenderScreen();
            return;
        }

        if (HasCmdShortcuts && TryHandleCmdShortcut(input.Key, input.KeyModifiers))
        {
            input.Handled = true;
            return;
        }

        if (TryMoveSelection(input.Key, input.KeyModifiers))
        {
            input.Handled = true;
            return;
        }

        if (HasCmdShortcuts && IsConsoleView
            && input.KeyModifiers == KeyModifiers.Control && input.Key is Key.Up or Key.Down)
        {
            input.Handled = true;
            if (screen.Scroll(input.Key == Key.Up ? 1 : -1))
            {
                ClearSelection();
                RenderScreen();
            }
            return;
        }

        if (HasCmdShortcuts && IsConsoleView
            && input.KeyModifiers == KeyModifiers.Control && input.Key is Key.Home or Key.End
            && (screen.ScrollOffset != 0 || screen.IsAtEmptyPrompt))
        {
            input.Handled = true;
            if (screen.Scroll(input.Key == Key.Home ? screen.AvailableHistory : -screen.ScrollOffset))
            {
                ClearSelection();
                RenderScreen();
            }
            return;
        }

        if (HasSelection && input.Key == Key.Escape && input.KeyModifiers == KeyModifiers.None)
        {
            input.Handled = true;
            ClearSelection();
            RenderScreen();
            return;
        }

        if (committedJamo.Length > 0 && input.KeyModifiers == KeyModifiers.None && input.Key == Key.Back)
        {
            committedJamo.Length--;
            PositionInput();
            input.Handled = true;
            return;
        }

        string? sequence = TerminalKeys.Encode(input.Key, input.KeyModifiers, screen.ApplicationCursor, OperatingSystem.IsWindows());

        if (sequence is not null)
        {
            string pending = TakeJamo();
            input.Handled = Send(sequence is "\x03" or "\x1b" ? sequence : pending + sequence);
        }
    }

    private bool TryHandleCmdShortcut(Key key, KeyModifiers modifiers)
    {
        if (!IsConsoleView || inputBox.IsComposing)
            return false;

        var prompt = screen.PromptInputBounds();
        if (!marking && screen.ScrollOffset == 0 && prompt is null)
            return false;

        if (!marking && screen.ScrollOffset == 0 && prompt is { } input && interaction.ExtendedSelection
            && modifiers is KeyModifiers.Shift or (KeyModifiers.Shift | KeyModifiers.Control)
            && key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            if (!HasSelection)
            {
                ClearSelection();
                selectionAnchor = selectionCaret = screen.CursorRow * screen.Columns + screen.CursorColumn;
                keyboardSelection = true;
            }
            if (modifiers == KeyModifiers.Shift && !blockSelection && key is Key.Home or Key.End)
            {
                int limit = key == Key.Home ? input.Start : input.End;
                if (selectionCaret == limit && key == Key.End)
                    limit = (Math.Max(input.Start, input.End - 1) / screen.Columns + 1) * screen.Columns;
                if (selectionCaret != limit)
                {
                    selectionCaret = limit;
                    keyboardSelection = true;
                    RenderScreen();
                    return true;
                }
            }
            return TryMoveSelection(key, modifiers);
        }
        if (modifiers != KeyModifiers.Control)
            return false;

        if (key == Key.A)
            SelectCmdInput();
        else if (key == Key.F && !cmdFileCompletion)
            FindRequested?.Invoke();
        else
            return false;
        return true;
    }

    private void StartLineMark()
    {
        blockSelection = false;
        singleCellBlock = false;
        selectionAnchor = selectionCaret;
    }

    private bool TryMoveSelection(Key key, KeyModifiers modifiers)
    {
        bool useAlt = marking && modifiers.HasFlag(KeyModifiers.Alt);
        bool extend = modifiers.HasFlag(KeyModifiers.Shift) || useAlt;
        bool control = modifiers.HasFlag(KeyModifiers.Control);
        if (useAlt)
            modifiers &= ~KeyModifiers.Alt;
        if ((!marking && (!interaction.ExtendedSelection || !extend || (!HasSelection && !keyboardSelection) || preservedSelection is not null))
            || (modifiers & ~(KeyModifiers.Shift | KeyModifiers.Control)) != 0)
            return false;

        int columns = screen.Columns;
        int offset = screen.ScrollOffset;
        int first = -screen.AvailableHistory * columns;
        int last = screen.Rows * columns - 1;
        int position = Math.Clamp(selectionCaret - offset * columns, first, last);
        int column = (position % columns + columns) % columns;
        int rowStart = position - column;
        int target = key switch
        {
            Key.Left when control => screen.GetWordBounds(Math.Max(first, position - 1) + offset * columns).Start - offset * columns,
            Key.Right when control => screen.GetWordBounds(position + offset * columns).End - offset * columns,
            Key.Left => position - 1,
            Key.Right => position + 1,
            Key.Up => position - columns,
            Key.Down => position + columns,
            Key.PageUp => position - screen.Rows * columns,
            Key.PageDown => position + screen.Rows * columns,
            Key.Home => control ? first : rowStart,
            Key.End => control ? last : rowStart + columns - 1,
            _ => int.MinValue
        };
        if (target == int.MinValue)
            return false;

        if (useAlt && blockSelection)
            StartLineMark();

        target = blockSelection ? Math.Clamp(target, -offset * columns, (screen.Rows - offset) * columns - 1)
            : Math.Clamp(target, first, last);
        BringSelectionIntoView(target + offset * columns);
        selectionCaret = target + screen.ScrollOffset * columns;
        selectionAnchor = extend ? selectionAnchor + (screen.ScrollOffset - offset) * columns : selectionCaret;
        singleCellBlock = blockSelection && extend && selectionAnchor == selectionCaret;
        keyboardSelection = extend;
        RenderScreen();
        return true;
    }

    private void BringSelectionIntoView(int visible)
    {
        int columns = screen.Columns;
        if (visible < 0)
            screen.Scroll((-visible + columns - 1) / columns);
        else if (visible >= screen.Rows * columns)
            screen.Scroll(screen.Rows - 1 - visible / columns);
    }

    private void NavigateLink(bool forward)
    {
        int pivot = HasSelection ? Math.Min(selectionAnchor, selectionCaret) : selectionCaret + (forward ? -1 : 0);
        if (screen.FindLink(pivot, forward, interaction.DetectUrls) is not { } link)
            return;

        int offset = screen.ScrollOffset;
        BringSelectionIntoView(link.Start);
        int shift = (screen.ScrollOffset - offset) * screen.Columns;
        selectionAnchor = link.Start + shift;
        selectionCaret = link.End + shift;
        blockSelection = false;
        singleCellBlock = false;
        preservedSelection = null;
        RenderScreen();
    }

    private string GetSelectionText() => ReadSelection();

    private string ReadSelection(Action<StringBuilder, string, TerminalStyle>? append = null)
    {
        if (preservedSelection is not null)
            return preservedSelection;
        int start = Math.Min(selectionAnchor, selectionCaret);
        int end = Math.Max(selectionAnchor, selectionCaret);
        if (!blockSelection || (start == end && !singleCellBlock))
            return screen.GetSelectedText(start, end, append: append);

        int columns = screen.Columns;
        return string.Join('\n', Enumerable.Range(start / columns, end / columns - start / columns + 1).Select(row =>
        {
            var (left, right) = SelectionForRow(row);
            return screen.GetSelectedText(left, right, interaction.TrimBlock, append, trimSpaces: true);
        }));
    }

    private async Task CopySelectionAsync(IClipboard clipboard, string plain, bool singleLine, bool includeAnsi, bool rich)
    {
        string Normalize(string text) => singleLine ? text.Replace('\n', ' ') : text;
        if ((!rich && !includeAnsi) || preservedSelection is not null)
        {
            await clipboard.SetTextAsync(Normalize(plain));
            return;
        }

        var runs = new List<(string Text, TerminalStyle Style)>();
        var text = new StringBuilder();
        TerminalStyle current = default;
        void Append(string glyph, TerminalStyle style)
        {
            if (style != current && text.Length > 0)
            {
                runs.Add((Normalize(text.ToString()), current));
                text.Clear();
            }
            current = style;
            text.Append(glyph);
        }
        if (blockSelection)
        {
            int first = Math.Min(selectionAnchor, selectionCaret) / screen.Columns;
            int last = Math.Max(selectionAnchor, selectionCaret) / screen.Columns;
            for (int row = first; row <= last; row++)
            {
                if (row != first)
                    Append("\n", default);
                var (left, right) = SelectionForRow(row);
                screen.GetSelectedText(left, right, interaction.TrimBlock, (_, glyph, style) => Append(glyph, style), trimSpaces: true);
            }
        }
        else
            ReadSelection((_, glyph, style) => Append(glyph, style));
        if (text.Length > 0)
            runs.Add((Normalize(text.ToString()), current));

        if (includeAnsi)
        {
            var ansi = new StringBuilder();
            foreach (var (part, style) in runs)
            {
                ansi.Append("\x1b[0");
                if (style.Bold) ansi.Append(";1");
                if (style.Underline) ansi.Append(";4");
                if (style.Reverse) ansi.Append(";7");
                if (style.Foreground is int foreground) AppendColor(ansi, 38, foreground);
                if (style.Background is int background) AppendColor(ansi, 48, background);
                ansi.Append('m').Append(part);
            }
            plain = ansi.Append("\x1b[0m").ToString();
        }
        if (rich)
            await clipboard.SetDataAsync(TerminalClipboard.Format(Normalize(plain), runs, display.FontFamily.Name,
                display.FontSize, CopyColors));
        else
            await clipboard.SetTextAsync(Normalize(plain));

        static void AppendColor(StringBuilder output, int channel, int value)
        {
            if (value >= 0x1000000)
                output.Append(CultureInfo.InvariantCulture, $";{channel};2;{(byte)(value >> 16)};{(byte)(value >> 8)};{(byte)value}");
            else
                output.Append(CultureInfo.InvariantCulture, $";{channel};5;{value}");
        }
    }

    private (Color Fg, Color Bg) CopyColors(TerminalStyle style)
    {
        Color foreground = ((ISolidColorBrush)(style.Foreground is int fg ? ColorBrush(fg) : inputBox.Foreground!)).Color;
        Color background = ((ISolidColorBrush)(style.Background is int bg ? ColorBrush(bg) : Background!)).Color;
        return style.Reverse ? (background, foreground) : (foreground, background);
    }

    public bool HasOutputSelection => HasSelection;
    public bool ApplicationTracksMouse => !ReadOnly && screen.MouseMode != 0;
    public Task CopyOutputAsync() => HandleClipboardAsync(Key.C);
    public Task PasteInputAsync() => HandleClipboardAsync(Key.V);

    public async Task CopyAsAsync(bool singleLine = false, bool ansi = false, bool rich = false)
    {
        try
        {
            if (HasSelection && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await CopySelectionAsync(clipboard, GetSelectionText(), singleLine, ansi, rich);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            // Another application can temporarily hold the system clipboard.
        }
    }

    private async Task HandleClipboardAsync(Key key, bool clearSelectionAfterCopy = false)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;

        try
        {
            if (key == Key.C)
            {
                if (!HasSelection)
                    return;
                string text = GetSelectionText();
                await CopySelectionAsync(clipboard, text, interaction.SingleLine, interaction.CopyAnsi, interaction.RichCopy);
                if (clearSelectionAfterCopy && !interaction.KeepSelection && !closed && HasSelection && GetSelectionText() == text)
                {
                    ClearSelection();
                    RenderScreen();
                }
                return;
            }

            if (await clipboard.TryGetTextAsync() is not { Length: > 0 } contents || closed)
                return;

            string textToPaste = contents.ReplaceLineEndings("\n");
            textToPaste = new string(textToPaste.Where(c => !char.IsControl(c) || c is '\n' or '\t').ToArray());
            if (interaction.FilterPaste)
                textToPaste = textToPaste.Replace('\u2018', '\'').Replace('\u2019', '\'')
                    .Replace('\u201c', '"').Replace('\u201d', '"').Replace('\u00a0', ' ');
            if (textToPaste.Length == 0)
                return;

            // A shell without bracketed paste treats pasted newlines like Enter.
            string paste = screen.BracketedPaste
                ? $"\x1b[200~{textToPaste}\x1b[201~"
                : textToPaste.Replace('\n', ' ').Replace('\t', ' ');
            Send(TakeJamo() + paste);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            // Another application can temporarily hold the system clipboard.
        }
    }

    private bool Send(string text)
    {
        if (ReadOnly)
            return true;
        if (closed || shellFinished || shell is not { } connection)
            return false;

        lastWrite = WriteInputAsync(lastWrite, connection, Encoding.UTF8.GetBytes(text));
        if (text.EndsWith('\r'))
            submittedCommand = true;
        if (text.EndsWith('\r') || text == "\x03")
            screen.LeavePrompt();
        bool redraw = HasSelection || marking;
        ClearSelection();
        if (screen.ScrollToLatest() || redraw)
            RenderScreen();
        return true;
    }

    private async Task WriteInputAsync(Task previous, IPtyConnection connection, byte[] data)
    {
        await previous;
        if (closed || shell != connection)
            return;

        try
        {
            await Task.Run(() =>
            {
                connection.WriterStream.Write(data);
                connection.WriterStream.Flush();
            });
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            // A queued write can race with shell exit or window close.
        }
    }

    private void StopShell()
    {
        if (shell is not { } connection)
            return;

        try
        {
            connection.Kill();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The shell exited before the window closed.
        }
    }
    private sealed class TerminalInputBox(Func<string, bool> commit) : TextBox
    {
        private TextPresenter? presenter;
        protected override Type StyleKeyOverride => typeof(TextBox);
        public bool IsComposing => !string.IsNullOrEmpty(presenter?.PreeditText);

        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            base.OnApplyTemplate(e);
            presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
        }

        protected override void OnTextInput(TextInputEventArgs e)
        {
            if (e.Handled || e.Text is not { Length: > 0 } text)
                return;

            // Avalonia renders the marked text. Only committed input belongs in the PTY.
            e.Handled = commit(text);
        }
    }
}
