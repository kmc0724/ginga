using System.Text.Json;
using Microsoft.Win32;

namespace Ginga;

internal sealed record ShellOverrides(string[]? Arguments, Dictionary<string, string> Environment);

internal sealed record TerminalInteraction(bool CopyOnSelect = false, bool RichCopy = false,
    bool SingleLine = false, bool CopyAnsi = false, bool TrimBlock = true, bool KeepSelection = false,
    string? SelectionColor = null, string? WordDelimiters = null, bool DetectUrls = true,
    int? Opacity = null, bool UseWindowsDefaults = false,
    bool BlockByDefault = false, bool Reflow = true, bool FilterPaste = false,
    bool CtrlShortcuts = true, bool ExtendedSelection = true, bool TrimLeadingZeros = false)
{
    public TerminalInteraction ApplyWindowsDefaults()
    {
        if (!UseWindowsDefaults || !OperatingSystem.IsWindows())
            return this;

        try
        {
            using var console = Registry.CurrentUser.OpenSubKey("Console");
            using var cmd = console?.OpenSubKey("%SystemRoot%_system32_cmd.exe");
            object? Value(string name) => cmd?.GetValue(name) ?? console?.GetValue(name);
            bool Enabled(string name, bool fallback) => Value(name) is int value ? value != 0 : fallback;
            return this with
            {
                Opacity = Opacity ?? (Value("WindowsAlpha") is int alpha ? (Math.Clamp(alpha, 76, 255) * 100 + 127) / 255 : null),
                WordDelimiters = WordDelimiters ?? Value("WordDelimiters") as string,
                BlockByDefault = !Enabled("LineSelection", !BlockByDefault),
                Reflow = Enabled("LineWrap", Reflow),
                FilterPaste = Enabled("FilterOnPaste", FilterPaste),
                CtrlShortcuts = !Enabled("CtrlKeyShortcutsDisabled", !CtrlShortcuts),
                ExtendedSelection = Enabled("ExtendedEdit Keys", ExtendedSelection),
                TrimLeadingZeros = Enabled("TrimLeadingZeros", TrimLeadingZeros)
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return this;
        }
    }
}

internal sealed record TerminalSettings(string FontFamily, int FontSize, bool Light, string? Profile, string? Directory,
    Dictionary<string, ShellOverrides>? Shells = null, Dictionary<string, string>? Shortcuts = null,
    TerminalInteraction? Interaction = null, string? Theme = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public TerminalInteraction InteractionDefaults => (Interaction ?? new()).ApplyWindowsDefaults();
    public ShellProfile ApplyShellOverrides(ShellProfile profile) =>
        Shells?.TryGetValue(profile.Name, out var value) == true
            ? profile with { Arguments = value.Arguments ?? profile.Arguments, Environment = value.Environment }
            : profile;
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ginga", "settings.json");

    public static TerminalSettings Load(string? path = null)
    {
        path ??= FilePath;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<TerminalSettings>(File.ReadAllText(path)) is { } settings
                && !string.IsNullOrWhiteSpace(settings.FontFamily) && settings.FontSize is >= 9 and <= 32)
                return settings;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable or invalid settings file falls back to usable defaults.
        }

        return new(OperatingSystem.IsWindows() ? "Consolas" : "Menlo", 13, false, null, null);
    }

    public void Save(string? path = null)
    {
        path ??= FilePath;
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, path, overwrite: true);
    }
}
