using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace OpenControlCenter.App.Helpers;

/// <summary>Static x:Bind helpers for Visibility, inversion, and swatch brushes.</summary>
public static class Ui
{
    public static Visibility Vis(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility NotVis(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility ShowOption(bool hideUnsupported, bool supported) =>
        (hideUnsupported && !supported) ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    public static double DisabledOpacity(bool disabled) => disabled ? 0.45 : 1.0;

    public static object? TooltipOrNull(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    public static SolidColorBrush Brush(Color color) => new(color);

    public static SolidColorBrush SupportBadgeBg(bool supported) => supported
        ? (SolidColorBrush)Application.Current.Resources["StatusBadgeSuccessBgBrush"]
        : (SolidColorBrush)Application.Current.Resources["SystemControlBackgroundChromeMediumLowBrush"];

    public static SolidColorBrush SupportBadgeBorder(bool supported) => supported
        ? (SolidColorBrush)Application.Current.Resources["StatusBadgeSuccessBorderBrush"]
        : (SolidColorBrush)Application.Current.Resources["CardStrokeColorDefaultBrush"];

    public static SolidColorBrush TempBrush(double celsius) =>
        celsius > 0 ? new SolidColorBrush(TemperatureScale.ColorFor(celsius, App.Current?.IsLightTheme == true))
                    : new SolidColorBrush(Colors.Gray);

    public static Geometry? Geometry(string? pathData)
    {
        if (string.IsNullOrWhiteSpace(pathData))
        {
            return null;
        }

        string trimmed = pathData.TrimStart();
        string normalized = trimmed.StartsWith("F", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : "F0 " + trimmed;
        Geometry geo = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), normalized);
        if (geo is PathGeometry pg)
        {
            pg.FillRule = FillRule.EvenOdd;
        }
        return geo;
    }

    public static readonly DependencyProperty PathDataProperty =
        DependencyProperty.RegisterAttached(
            "PathData",
            typeof(string),
            typeof(Ui),
            new PropertyMetadata(null, OnPathDataChanged));

    public static string? GetPathData(DependencyObject obj) => (string?)obj.GetValue(PathDataProperty);

    public static void SetPathData(DependencyObject obj, string? value) => obj.SetValue(PathDataProperty, value);

    private static void OnPathDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Microsoft.UI.Xaml.Shapes.Path path)
        {
            path.Data = Geometry(e.NewValue as string);
        }
    }
}
