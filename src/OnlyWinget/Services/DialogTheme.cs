using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace OnlyWinget.Services;

internal static class DialogTheme
{
    /// <summary>Gives a dialog the theme of the window, also when it changes while the dialog is open.</summary>
    public static void Follow(ContentDialog dialog, XamlRoot xamlRoot)
    {
        // Dialogs live outside the window content, so they do not inherit the theme chosen in the app.
        if (xamlRoot.Content is not FrameworkElement content) return;
        TypedEventHandler<FrameworkElement, object> apply = (_, _) => dialog.RequestedTheme = content.ActualTheme;
        dialog.RequestedTheme = content.ActualTheme;
        dialog.Opened += (_, _) => content.ActualThemeChanged += apply;
        dialog.Closed += (_, _) => content.ActualThemeChanged -= apply;
    }
}
