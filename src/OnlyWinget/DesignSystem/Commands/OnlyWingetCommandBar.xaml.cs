using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OnlyWinget.Application.Presentation;
using System.Collections;

namespace OnlyWinget.DesignSystem.Commands;

public sealed class UiCommandInvokedEventArgs(UiCommand command) : EventArgs
{
    public UiCommand Command { get; } = command;
}

public sealed partial class OnlyWingetCommandBar : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(OnlyWingetCommandBar), new PropertyMetadata(null, OnItemsSourceChanged));

    private UiCommand[] shownCommands = [];

    public event EventHandler<UiCommandInvokedEventArgs>? CommandInvoked;

    public OnlyWingetCommandBar() => InitializeComponent();

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    private static void OnItemsSourceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((OnlyWingetCommandBar)sender).SetCommands((args.NewValue as IEnumerable)?.OfType<UiCommand>() ?? []);

    public void SetCommands(IEnumerable<UiCommand> commands)
    {
        var visibleCommands = commands.Where(command => command.IsVisible).ToArray();
        // Recreating the buttons drops keyboard focus. Labels cannot go stale here: a language change recreates the pages.
        if (visibleCommands.SequenceEqual(shownCommands)) return;
        shownCommands = visibleCommands;

        Bar.PrimaryCommands.Clear();
        Bar.SecondaryCommands.Clear();
        foreach (var command in visibleCommands)
        {
            var button = new AppBarButton
            {
                Label = TextResources.Get(command.LabelResourceKey),
                IsEnabled = command.IsEnabled,
                Tag = command,
                Icon = CreateIcon(command.Icon)
            };
            AutomationProperties.SetName(button, button.Label);
            AutomationProperties.SetAutomationId(button, $"Command{command.Id}");
            ToolTipService.SetToolTip(button, TextResources.Get(command.TooltipResourceKey ?? command.LabelResourceKey));
            button.Click += OnClick;
            if (command.Placement == UiCommandPlacement.Overflow)
            {
                Bar.SecondaryCommands.Add(button);
            }
            else
            {
                Bar.PrimaryCommands.Add(button);
            }
        }
    }

    private static IconElement? CreateIcon(string? icon) => Enum.TryParse<Symbol>(icon, out var symbol) ? new SymbolIcon(symbol) : null;

    private void OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is AppBarButton { Tag: UiCommand command })
        {
            CommandInvoked?.Invoke(this, new UiCommandInvokedEventArgs(command));
        }
    }
}
