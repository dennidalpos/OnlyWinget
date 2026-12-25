using Microsoft.UI.Xaml;
using OnlyWinget.Application.Presentation;

namespace OnlyWinget.Services;

internal interface IConfirmationService
{
    /// <summary>Asks when the command requires it. A confirmation that cannot be shown counts as refused.</summary>
    Task<bool> ConfirmAsync(XamlRoot? xamlRoot, UiCommand command);

    Task<bool> ConfirmAsync(XamlRoot xamlRoot, string titleResourceKey, string messageResourceKey);
}
