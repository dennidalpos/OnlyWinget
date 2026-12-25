using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OnlyWinget.Application.Presentation;

namespace OnlyWinget.Services;

internal sealed class ConfirmationService(IAppSettingsService settings) : IConfirmationService
{
    public async Task<bool> ConfirmAsync(XamlRoot? xamlRoot, UiCommand command) =>
        !command.RequiresConfirmation(settings.Current.ConfirmDestructiveActions) ||
        (xamlRoot is not null && await AskAsync(xamlRoot, command.LabelResourceKey, command.ConfirmationResourceKey ?? command.LabelResourceKey));

    public async Task<bool> ConfirmAsync(XamlRoot xamlRoot, string titleResourceKey, string messageResourceKey) =>
        !settings.Current.ConfirmDestructiveActions || await AskAsync(xamlRoot, titleResourceKey, messageResourceKey);

    private static async Task<bool> AskAsync(XamlRoot xamlRoot, string titleResourceKey, string messageResourceKey)
    {
        var dialog = new ContentDialog
        {
            Title = TextResources.Get(titleResourceKey),
            Content = TextResources.Get(messageResourceKey),
            PrimaryButtonText = TextResources.Get("Dialog_Confirm"),
            CloseButtonText = TextResources.Get("Dialog_Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot
        };
        DialogTheme.Follow(dialog, xamlRoot);

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
