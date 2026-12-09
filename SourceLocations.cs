using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Ginga;

internal sealed partial class TerminalWindow
{
    private static readonly Regex sourceLocation = new(
        @"^\s*(?<file>.+?)(?:\((?<line>[1-9]\d*)(?:,(?<column>[1-9]\d*))?\)|:(?<line>[1-9]\d*)(?::(?<column>[1-9]\d*))?)(?:$|[:\s])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static (string Path, int Line, int Column)? ParseSourceLocation(string text, string directory)
    {
        var match = sourceLocation.Match(text);
        if (!match.Success || !int.TryParse(match.Groups["line"].Value, out int line))
            return null;
        int column = int.TryParse(match.Groups["column"].Value, out int parsed) ? parsed : 1;
        string file = match.Groups["file"].Value.Trim().Trim('"');
        if (file.Length == 0 || file.Any(char.IsControl))
            return null;
        try
        {
            string path = Path.GetFullPath(file, directory);
            return File.Exists(path) ? (path, line, column) : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task OpenSourceLocationAsync(TerminalPane? from = null)
    {
        if ((from ?? activePane) is not { } pane)
            return;
        string initial = pane.SelectedOutputLine() ?? "";
        string directory = await pane.GetWorkingDirectoryAsync();
        var line = new TextBox { Text = initial, PlaceholderText = "File:line:column or File(line,column)" };
        var editor = new ComboBox { ItemsSource = new[] { "VS Code", "Cursor", "Neovim (new terminal tab)" }, SelectedIndex = 0 };
        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var dialog = new Window { Title = "Open source location", Width = 510, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var open = Button("Open", "Open the file at the specified line", () =>
        {
            if (ParseSourceLocation(line.Text ?? "", directory) is not { } location)
            {
                error.Text = "Enter a valid location in an existing file.";
                return;
            }
            try
            {
                if (editor.SelectedIndex == 2)
                    OpenNeovim(location, directory);
                else
                {
                    string executable = editor.SelectedIndex == 1 ? "cursor" : "code";
                    string binary = FindEditor(executable);
                    var start = new ProcessStartInfo(binary) { UseShellExecute = false };
                    start.ArgumentList.Add("--goto");
                    start.ArgumentList.Add($"{location.Path}:{location.Line}:{location.Column}");
                    using var process = Process.Start(start);
                }
                dialog.Close();
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                error.Text = failure.Message;
            }
        });
        dialog.Content = new StackPanel { Margin = new Thickness(14), Spacing = 8,
            Children = { line, editor, open, error } };
        await dialog.ShowDialog(this);
    }

    private static string FindEditor(string editor)
    {
        string executable = OperatingSystem.IsWindows() ? editor + ".exe" : editor;
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(folder.Trim('"'), executable);
            if (File.Exists(candidate))
                return candidate;
            if (OperatingSystem.IsWindows())
            {
                string appCandidate = Path.GetFullPath(Path.Combine(folder.Trim('"'), "..", executable));
                if (File.Exists(appCandidate))
                    return appCandidate;
            }
        }

        if (editor == "nvim")
            throw new FileNotFoundException("Could not find Neovim on PATH.");
        string product = editor == "code" ? "Visual Studio Code" : "Cursor";
        string installed = OperatingSystem.IsMacOS()
            ? $"/Applications/{product}.app/Contents/Resources/app/bin/{editor}"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs",
                editor == "code" ? "Microsoft VS Code" : "cursor", executable);
        return File.Exists(installed) ? installed : throw new FileNotFoundException($"Could not find {product} on this computer.");
    }

    private void OpenNeovim((string Path, int Line, int Column) location, string directory)
    {
        string executable = FindEditor("nvim");
        AddTab(new ShellProfile("Neovim", executable,
            [$"+call cursor({location.Line}, {location.Column})", "--", location.Path]), directory);
    }
}
