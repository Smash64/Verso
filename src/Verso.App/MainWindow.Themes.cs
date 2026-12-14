using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Verso.App;

public partial class MainWindow
{
    private static readonly ThemeChoice[] Themes =
    [
        new("mist", "淡紫", "#F6F3FC", "#29233A", "#6848A0", "#FFFEFC"),
        new("green", "墨绿", "#F5F6F2", "#202A28", "#397D68", "#FFFFFF"),
        new("gray", "灰调", "#E2E2E2", "#292929", "#565656"),
        new("sepia", "旧韵", "#F2E9CF", "#5A4938", "#887044"),
        new("grass", "草木", "#D8DFC1", "#29321D", "#586E3E"),
        new("pink", "浅粉", "#F1D2D7", "#56261D", "#955868"),
        new("sky", "天青", "#D0E0F6", "#293247", "#496D98"),
        new("daylight", "日光", "#FFF8E5", "#354B52", "#487985"),
        new("warm", "暖黄", "#FFF3C4", "#45403A", "#8E702B"),
        new("arctic", "冰灰", "#EDF0F6", "#343A46", "#626F88"),
        new("contrast", "黑白", "#FFFFFF", "#000000", "#181818", "#FFFFFF"),
        new("sunset", "落霞", "#FFF7F0", "#4D382B", "#8C6048")
    ];
    private ThemeChoice theme = Themes[0];

    private void InitializeThemes()
    {

        var id = store.ReadSetting<string>("theme");
        ApplyTheme(Themes.FirstOrDefault(item => item.Id == id) ?? Themes[0]);
        RefreshSwatches();
    }

    private void RefreshSwatches()
    {
        if (ThemeSwatches.Children.Count == 0)
        {
            foreach (var choice in Themes)
            {
                var swatch = new Button
                {
                    Height = 40, Margin = new Thickness(0, 0, 6, 6), Tag = choice, Background = BrushOf(choice.Page),
                    Content = new TextBlock { Foreground = BrushOf(choice.Ink), TextAlignment = TextAlignment.Center }
                };
                swatch.Click += (_, _) => SelectTheme(choice);
                ThemeSwatches.Children.Add(swatch);
            }
        }
        foreach (Button swatch in ThemeSwatches.Children)
        {
            var choice = (ThemeChoice)swatch.Tag;
            var selected = theme == choice;
            var caption = UiText.Get(choice.Label);
            ((TextBlock)swatch.Content).Text = caption;
            if (swatch.ReadLocalValue(Border.BorderBrushProperty) == DependencyProperty.UnsetValue ||
                swatch.BorderThickness != new Thickness(selected ? 2 : 1))
            {
                swatch.BorderBrush = BrushOf(selected ? choice.Accent : Mix(choice.Page, choice.Ink, .2));
                swatch.BorderThickness = new Thickness(selected ? 2 : 1);
            }
            System.Windows.Automation.AutomationProperties.SetName(swatch, caption + (selected ? UiText.Get("，当前主题") : ""));
        }
    }

    private void SelectTheme(ThemeChoice choice)
    {
        if (!TryAction(() => store.SaveSetting("theme", choice.Id))) return;
        ApplyTheme(choice);
        RefreshSwatches();
    }

    private void ApplyTheme(ThemeChoice choice)
    {
        theme = choice;
        var palette = Application.Current.Resources;
        var paper = SurfaceFor(choice);
        var translated = choice.Id switch
        {
            "green" or "grass" => (Fill: "#DEEAF5", Line: "#98B3CF", Ink: "#264565"),
            "contrast" => (Fill: "#E0E0E0", Line: "#7A7A7A", Ink: "#000000"),
            _ => (Fill: "#E4EFDE", Line: "#A2B99A", Ink: "#26492F")
        };
        var colors = new Dictionary<string, string>
        {
            ["FocusSide"] = choice.Id == "mist" ? "#FAF9FC" : Mix(paper, choice.Accent, .035), ["FocusTint"] = Mix(paper, choice.Accent, .05),
            ["Page"] = choice.Page, ["Paper"] = paper, ["Ink"] = choice.Ink,
            ["Accent"] = choice.Accent, ["Muted"] = Mix(choice.Ink, paper, .22), ["Line"] = Mix(paper, choice.Ink, .19),
            ["Selection"] = Mix(paper, choice.Accent, .14), ["ChoiceHover"] = Mix(paper, choice.Accent, .22),
            ["TranslatedTile"] = translated.Fill, ["TranslatedTileLine"] = translated.Line, ["TranslatedTileInk"] = translated.Ink,
            ["Focus"] = choice.Accent, ["ScrollGrip"] = Mix(paper, choice.Ink, .42),
            ["ScrollGripActive"] = Mix(paper, choice.Ink, .69),
            ["PrimaryInk"] = Contrast("#FFFFFF", choice.Accent) >= Contrast("#000000", choice.Accent) ? "#FFFFFF" : "#000000",
            ["Warning"] = Contrast("#8B433E", paper) >= 4.5 ? "#8B433E" : "#FFB7AE"
        };
        foreach (var (key, value) in colors) palette[key] = BrushOf(value);
        SetNativeBackground();
    }

    private void SetNativeBackground()
    {
        if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource { CompositionTarget: { } target })
            target.BackgroundColor = ((SolidColorBrush)Application.Current.Resources["Page"]).Color;
    }

    private static string SurfaceFor(ThemeChoice choice) => choice.Paper ??
        Mix(choice.Page, "#FFFFFF", Luminance(choice.Page) < .25 ? .045 : .50);

    private static SolidColorBrush BrushOf(string value) => new((Color)ColorConverter.ConvertFromString(value));

    private static string Mix(string first, string second, double amount)
    {
        var a = (Color)ColorConverter.ConvertFromString(first);
        var b = (Color)ColorConverter.ConvertFromString(second);
        int Blend(int x, int y) => (int)Math.Round(x + (y - x) * amount);
        return $"#{Blend(a.R, b.R):X2}{Blend(a.G, b.G):X2}{Blend(a.B, b.B):X2}";
    }

    private static double Contrast(string first, string second)
    {
        var a = Luminance(first);
        var b = Luminance(second);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    private static double Luminance(string value)
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        return .2126 * color.ScR + .7152 * color.ScG + .0722 * color.ScB;
    }

    private sealed record ThemeChoice(string Id, string Label, string Page, string Ink, string Accent, string? Paper = null);
}
