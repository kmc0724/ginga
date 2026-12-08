using System.Globalization;
using System.Net;
using System.Text;
using Avalonia.Input;
using Avalonia.Media;

namespace Ginga;

internal static class TerminalClipboard
{
    private static readonly DataFormat<byte[]> HtmlFormat = DataFormat.CreateBytesPlatformFormat(
        OperatingSystem.IsWindows() ? "HTML Format" : OperatingSystem.IsMacOS() ? "public.html" : "text/html");
    private static readonly DataFormat<byte[]> RtfFormat = DataFormat.CreateBytesPlatformFormat(
        OperatingSystem.IsWindows() ? "Rich Text Format" : OperatingSystem.IsMacOS() ? "public.rtf" : "text/rtf");

    public static DataTransfer Format(string text, IReadOnlyList<(string Text, TerminalStyle Style)> runs,
        string font, double size, Func<TerminalStyle, (Color Fg, Color Bg)> colors)
    {
        var item = new DataTransferItem();
        item.SetText(text);
        var html = new StringBuilder();
        var rtf = new StringBuilder();
        var palette = new Dictionary<Color, int>();

        foreach (var (part, style) in runs)
        {
            var (foreground, background) = colors(style);
            html.Append(CultureInfo.InvariantCulture, $"<span style=\"color:#{foreground.R:X2}{foreground.G:X2}{foreground.B:X2};background-color:#{background.R:X2}{background.G:X2}{background.B:X2};font-weight:{(style.Bold ? "bold" : "normal")};text-decoration:{(style.Underline ? "underline" : "none")}\">");
            html.Append(WebUtility.HtmlEncode(part)).Append("</span>");
            rtf.Append(CultureInfo.InvariantCulture, $"{{\\cf{Index(foreground)}\\highlight{Index(background)}");
            if (style.Bold)
                rtf.Append("\\b");
            if (style.Underline)
                rtf.Append("\\ul");
            rtf.Append(' ');
            foreach (char c in part)
                AppendRtf(rtf, c);
            rtf.Append('}');
        }

        string fragment = string.Create(CultureInfo.InvariantCulture,
            $"<pre style=\"font-family:{WebUtility.HtmlEncode(font)};font-size:{size}px\">{html}</pre>");
        item.Set(HtmlFormat, OperatingSystem.IsWindows() ? WindowsHtml(fragment) : Encoding.UTF8.GetBytes(fragment));

        var header = new StringBuilder("{\\rtf1\\ansi\\uc1{\\fonttbl{\\f0 ");
        foreach (char c in font.Replace(';', ' '))
            AppendRtf(header, c);
        header.Append(";}}{\\colortbl;");
        foreach (var color in palette.Keys)
            header.Append(CultureInfo.InvariantCulture, $"\\red{color.R}\\green{color.G}\\blue{color.B};");
        header.Append(CultureInfo.InvariantCulture, $"}}\\f0\\fs{Math.Round(size * 1.5)} ").Append(rtf).Append('}');
        item.Set(RtfFormat, Encoding.ASCII.GetBytes(header.ToString()));

        var data = new DataTransfer();
        data.Add(item);
        return data;

        int Index(Color color)
        {
            if (!palette.TryGetValue(color, out int index))
                palette[color] = index = palette.Count + 1;
            return index;
        }
    }

    private static void AppendRtf(StringBuilder output, char c)
    {
        if (c == '\n')
            output.Append("\\line ");
        else if (c > 127)
            output.Append(CultureInfo.InvariantCulture, $"\\u{unchecked((short)c)}?");
        else
        {
            if (c is '\\' or '{' or '}')
                output.Append('\\');
            output.Append(c);
        }
    }

    internal static byte[] WindowsHtml(string fragment)
    {
        const string prefix = "<html><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";
        string Header(int a, int b, int c, int d) => string.Create(CultureInfo.InvariantCulture,
            $"Version:1.0\r\nStartHTML:{a:D10}\r\nEndHTML:{b:D10}\r\nStartFragment:{c:D10}\r\nEndFragment:{d:D10}\r\n");
        int startHtml = Encoding.UTF8.GetByteCount(Header(0, 0, 0, 0));
        int startFragment = startHtml + Encoding.UTF8.GetByteCount(prefix);
        int endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
        int endHtml = endFragment + Encoding.UTF8.GetByteCount(suffix);
        return Encoding.UTF8.GetBytes(Header(startHtml, endHtml, startFragment, endFragment) + prefix + fragment + suffix);
    }
}
