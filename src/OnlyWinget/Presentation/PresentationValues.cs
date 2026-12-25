using Microsoft.UI.Xaml;
using OnlyWinget.Application.Activity;
using OnlyWinget.Domain.Selection;

namespace OnlyWinget.Presentation;

public static class PresentationValues
{
    public static Visibility Visibility(bool value) => value ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public static bool? HeaderSelection(SelectionHeaderState state) => state switch
    {
        SelectionHeaderState.Checked => true,
        SelectionHeaderState.Mixed => null,
        _ => false
    };

    public static Visibility Selected(object? selectedItem, object item) =>
        Visibility(ReferenceEquals(selectedItem, item));

    public static Visibility NotSelected(object? selectedItem, object item) =>
        Visibility(!ReferenceEquals(selectedItem, item));

    /// <summary>
    /// Looks up an application style. Use a style, never a brush, for theme colors set from code: a brush found here
    /// belongs to the Windows theme, while the ThemeResource setters of a style follow the theme of the element.
    /// </summary>
    public static Style GetStyle(string resourceKey) =>
        (Style)Microsoft.UI.Xaml.Application.Current.Resources[resourceKey];

    public static string OperationalGlyph(bool hasWarning, bool isBusy)
    {
        return hasWarning
            ? "\uE7BA"
            : (isBusy ? "\uE895" : "\uE930");
    }

    public static Style OperationalIconStyle(bool hasWarning, bool isBusy) =>
        GetStyle(hasWarning ? "CautionIconStyle" : isBusy ? "AttentionIconStyle" : "SuccessIconStyle");

    public static Style SeverityStripStyle(ActivitySeverity severity) => GetStyle($"{SeverityName(severity)}StripStyle");

    public static Style SeverityCaptionStyle(ActivitySeverity severity) => GetStyle($"{SeverityName(severity)}CaptionTextBlockStyle");

    private static string SeverityName(ActivitySeverity severity) => severity switch
    {
        ActivitySeverity.Success => "Success",
        ActivitySeverity.Warning => "Caution",
        ActivitySeverity.Error => "Critical",
        _ => "Attention"
    };
}
