using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OnlyWinget.Presentation;

namespace OnlyWinget.Controls;

public enum BadgeSeverity
{
    Neutral,
    Info,
    Success,
    Warning,
    Error
}

public sealed partial class StatusBadgeControl : UserControl
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(StatusBadgeControl), new PropertyMetadata(string.Empty, OnPropertyChanged));

    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(StatusBadgeControl), new PropertyMetadata(string.Empty, OnPropertyChanged));

    public static readonly DependencyProperty SeverityProperty =
        DependencyProperty.Register(nameof(Severity), typeof(BadgeSeverity), typeof(StatusBadgeControl), new PropertyMetadata(BadgeSeverity.Neutral, OnPropertyChanged));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public BadgeSeverity Severity
    {
        get => (BadgeSeverity)GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    public StatusBadgeControl()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    private static void OnPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StatusBadgeControl badge)
        {
            badge.UpdateVisuals();
        }
    }

    private void UpdateVisuals()
    {
        BadgeText.Text = Text;
        if (!string.IsNullOrWhiteSpace(Glyph))
        {
            BadgeIcon.Glyph = Glyph;
            BadgeIcon.Visibility = Visibility.Visible;
        }
        else
        {
            BadgeIcon.Visibility = Visibility.Collapsed;
        }

        ApplySeverityTheme(Severity);
    }

    private void ApplySeverityTheme(BadgeSeverity severity)
    {
        var name = severity switch
        {
            BadgeSeverity.Error => "Critical",
            BadgeSeverity.Warning => "Attention",
            _ => "Secondary"
        };
        BadgeBorder.Style = (Style)Resources[$"{name}BadgeStyle"];
        BadgeText.Style = PresentationValues.GetStyle($"{name}CaptionTextBlockStyle");
        BadgeIcon.Style = PresentationValues.GetStyle($"{name}IconStyle");
    }
}
