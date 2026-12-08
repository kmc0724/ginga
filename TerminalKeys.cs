using System.Globalization;
using Avalonia.Input;

namespace Ginga;

internal static class TerminalKeys
{
    public static string? Encode(Key key, KeyModifiers modifiers, bool applicationCursor, bool windows)
    {
        bool shift = modifiers.HasFlag(KeyModifiers.Shift);
        bool alt = modifiers.HasFlag(KeyModifiers.Alt);
        bool control = modifiers.HasFlag(KeyModifiers.Control);
        int modifier = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (control ? 4 : 0);

        // ConPTY can distinguish Ctrl+Break from Ctrl+C using a Win32 key record.
        if (windows && (key == Key.Cancel || key == Key.Pause && control))
            return WindowsKey(0x03, 0x46, 0x03, 0x108);
        int windowsState = (shift ? 0x10 : 0) | (alt ? 0x02 : 0) | (control ? 0x08 : 0);
        // Use the physical F7/F9 keys so the Windows console can handle the history popups.
        if (windows && key is Key.F7 or Key.F9)
            return WindowsKey(0x70 + (key - Key.F1), 0x3B + (key - Key.F1), 0, windowsState);
        // Modified F3 otherwise shares its final byte with a cursor position report.
        if (windows && key == Key.F3 && modifier != 1)
            return WindowsKey(0x72, 0x3D, 0, windowsState);

        if (modifiers == KeyModifiers.Control && key is >= Key.A and <= Key.Z)
            return ((char)(key - Key.A + 1)).ToString();

        char letter = key switch
        {
            Key.Up => 'A', Key.Down => 'B', Key.Right => 'C', Key.Left => 'D',
            Key.Home => 'H', Key.End => 'F',
            Key.F1 => 'P', Key.F2 => 'Q', Key.F3 => 'R', Key.F4 => 'S',
            _ => '\0'
        };
        if (letter != '\0')
        {
            if (modifier != 1)
                return FormattableString.Invariant($"\x1b[1;{modifier}{letter}");
            return (applicationCursor || key is >= Key.F1 and <= Key.F4 ? "\x1bO" : "\x1b[") + letter;
        }

        int number = key switch
        {
            Key.Insert => 2, Key.Delete => 3, Key.PageUp => 5, Key.PageDown => 6,
            Key.F5 => 15, Key.F6 => 17, Key.F7 => 18, Key.F8 => 19,
            Key.F9 => 20, Key.F10 => 21, Key.F11 => 23, Key.F12 => 24,
            _ => 0
        };
        if (number != 0)
            return modifier == 1
                ? FormattableString.Invariant($"\x1b[{number}~")
                : FormattableString.Invariant($"\x1b[{number};{modifier}~");

        return key switch
        {
            Key.Enter => "\r",
            // ConPTY interprets 0x08 as Ctrl+Backspace and 0x7F as plain Backspace.
            Key.Back when alt => "\x1b\x7f",
            Key.Back when windows && control => "\b",
            Key.Back => "\x7f",
            Key.Tab when modifiers == KeyModifiers.Shift => "\x1b[Z",
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Space when windows && modifiers == KeyModifiers.Control => "\0",
            Key.Pause when windows && modifier == 1 => "\x1a",
            _ => null
        };
    }

    private static string WindowsKey(int key, int scan, int character, int state) =>
        string.Create(CultureInfo.InvariantCulture,
            $"\x1b[{key};{scan};{character};1;{state};1_\x1b[{key};{scan};{character};0;{state};1_");
}
