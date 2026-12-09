using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Ginga;

internal sealed record GingaTheme(string Name, string Background, string Surface, string Panel,
    string Outline, string Accent, string Text, string Muted, string Success)
{
    public static readonly GingaTheme[] Themes =
    [
        new("Galaxy", "#11131B", "#191C27", "#232735", "#303546", "#A5A6EF", "#D8DCE5", "#94A3B8", "#79C6A1"),
        new("Graphite", "#141414", "#1E1E1E", "#292929", "#404040", "#D0D0D0", "#ECECEC", "#A9A9A9", "#83C6A4"),
        new("Midnight", "#101720", "#18212C", "#212E3C", "#33465B", "#79B9EF", "#DCE7F3", "#9EB0C4", "#79C6A1")
    ];

    public static GingaTheme Resolve(string? name) => Themes.FirstOrDefault(t => t.Name == name) ?? Themes[0];

    public void Apply(Control root)
    {
        foreach (var (key, color) in new[] { ("Background", Background), ("Surface", Surface), ("Panel", Panel),
            ("Border", Outline), ("Accent", Accent), ("Text", Text), ("Muted", Muted), ("Success", Success) })
            root.Resources["Ginga." + key] = Brush.Parse(color);
    }

    public static DynamicResourceExtension Color(string name) => new("Ginga." + name);
    public static void InstallStyles(Window root)
    {
        void Add(Style style) => root.Styles.Add(style);
        Add(new Style(x => x.OfType<Button>().Class("ginga-icon"))
        {
            Setters = { new Setter(Button.BackgroundProperty, Brushes.Transparent), new Setter(Button.BorderThicknessProperty, new Thickness(0)),
                new Setter(Button.ForegroundProperty, Color("Muted")), new Setter(Button.CornerRadiusProperty, new CornerRadius(4)),
                new Setter(Button.PaddingProperty, new Thickness(5)), new Setter(Button.HorizontalContentAlignmentProperty, Avalonia.Layout.HorizontalAlignment.Center) }
        });
        Add(new Style(x => x.OfType<Button>().Class("ginga-icon").Class(":pointerover").Template().OfType<ContentPresenter>())
        {
            Setters = { new Setter(ContentPresenter.BackgroundProperty, Color("Panel")), new Setter(ContentPresenter.ForegroundProperty, Color("Text")) }
        });
        Add(new Style(x => x.OfType<Border>().Class("ginga-tab").Class("active"))
        {
            Setters = { new Setter(Border.BackgroundProperty, Color("Background")), new Setter(Border.BorderBrushProperty, Color("Accent")) }
        });
        Add(new Style(x => x.OfType<Border>().Class("ginga-pane"))
        {
            Setters = { new Setter(Border.BorderBrushProperty, Color("Border")) }
        });
        Add(new Style(x => x.OfType<Border>().Class("ginga-pane").Class("active"))
        {
            Setters = { new Setter(Border.BorderBrushProperty, Color("Accent")) }
        });
    }
}
