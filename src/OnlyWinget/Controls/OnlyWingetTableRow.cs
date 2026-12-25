using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OnlyWinget.Presentation;

namespace OnlyWinget.Controls;

public sealed class OnlyWingetTableRow : Grid
{
    private const double DragThreshold = 4;

    private bool isInitialized;
    private CheckBox? selectionCheckBox;
    private TableLayoutHelper? subscribedLayoutHelper;
    private WeakReference<OnlyWingetTable>? cachedParentTableRef;
    private bool cachedIsSelectionEnabled;

    public OnlyWingetTableRow()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!isInitialized)
        {
            InitializeRow();
        }
        else
        {
            var parentTable = GetParentTable();
            if (parentTable != null)
            {
                cachedIsSelectionEnabled = parentTable.IsSelectionEnabled;
                SubscribeLayoutHelper(parentTable.layoutHelper);
                SyncWidths(parentTable);
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UnsubscribeLayoutHelper();
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        UpdateAutomationProperties();
    }

    private void SubscribeLayoutHelper(TableLayoutHelper layoutHelper)
    {
        if (subscribedLayoutHelper == layoutHelper) return;

        UnsubscribeLayoutHelper();

        subscribedLayoutHelper = layoutHelper;
        subscribedLayoutHelper.WidthChanged += OnColumnWidthChanged;
        subscribedLayoutHelper.CheckBoxWidthChanged += OnCheckBoxWidthChanged;
    }

    private void UnsubscribeLayoutHelper()
    {
        if (subscribedLayoutHelper != null)
        {
            subscribedLayoutHelper.WidthChanged -= OnColumnWidthChanged;
            subscribedLayoutHelper.CheckBoxWidthChanged -= OnCheckBoxWidthChanged;
            subscribedLayoutHelper = null;
        }
    }

    private void OnColumnWidthChanged(int index, double newWidth)
    {
        var colIndex = index + (cachedIsSelectionEnabled ? 1 : 0);

        if (colIndex < ColumnDefinitions.Count)
        {
            ColumnDefinitions[colIndex].Width = new GridLength(newWidth);
        }
        UpdateRowWidth();
    }

    private void OnCheckBoxWidthChanged(double newWidth)
    {
        if (ColumnDefinitions.Count > 0)
        {
            ColumnDefinitions[0].Width = new GridLength(newWidth);
        }
        UpdateRowWidth();
    }

    private void SyncWidths(OnlyWingetTable parentTable)
    {
        var layoutHelper = parentTable.layoutHelper;
        var isSelectionEnabled = parentTable.IsSelectionEnabled;

        if (isSelectionEnabled && ColumnDefinitions.Count > 0)
        {
            ColumnDefinitions[0].Width = new GridLength(layoutHelper.CheckBoxWidth);
        }

        for (int i = 0; i < parentTable.Columns.Count; i++)
        {
            var colIndex = i + (isSelectionEnabled ? 1 : 0);
            if (colIndex < ColumnDefinitions.Count)
            {
                ColumnDefinitions[colIndex].Width = new GridLength(layoutHelper.GetWidth(i));
            }
        }
        UpdateRowWidth();
    }

    private void InitializeRow()
    {
        var parentTable = GetParentTable();
        if (parentTable == null) return;

        isInitialized = true;

        var columns = parentTable.Columns;
        var layoutHelper = parentTable.layoutHelper;
        var isSelectionEnabled = parentTable.IsSelectionEnabled;
        cachedIsSelectionEnabled = isSelectionEnabled;

        SubscribeLayoutHelper(layoutHelper);

        ColumnDefinitions.Clear();
        Children.Clear();
        var cellStyle = PresentationValues.GetStyle("TableCellBorderStyle");

        if (isSelectionEnabled)
        {
            var colDef = new ColumnDefinition { Width = new GridLength(layoutHelper.CheckBoxWidth) };
            ColumnDefinitions.Add(colDef);

            var checkBox = new CheckBox
            {
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0)
            };
            selectionCheckBox = checkBox;

            var cbBinding = new Binding
            {
                Path = new PropertyPath(parentTable.SelectionBindingPath),
                Mode = BindingMode.OneWay
            };
            checkBox.SetBinding(CheckBox.IsCheckedProperty, cbBinding);
            // Only UI Automation and the keyboard can click a box that is not hit testable.
            checkBox.Click += (_, _) =>
            {
                var table = GetParentTable();
                if (table == null || DataContext == null) return;

                table.SetItemSelection(DataContext, checkBox.IsChecked == true);
                // The click replaced the binding with a local value. Bind again once the model has the change,
                // queued before this: the box then shows what the model accepted.
                DispatcherQueue.TryEnqueue(() => checkBox.SetBinding(CheckBox.IsCheckedProperty, cbBinding));
            };
            if (!string.IsNullOrEmpty(parentTable.SelectableBindingPath))
            {
                // Rows that cannot be selected keep a visible but disabled checkbox instead of looking actionable.
                checkBox.SetBinding(Control.IsEnabledProperty, new Binding
                {
                    Path = new PropertyPath(parentTable.SelectableBindingPath),
                    Mode = BindingMode.OneWay
                });
            }

            var border = new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Style = cellStyle,
                BorderThickness = new Thickness(0, 0, 1, 1),
                Padding = new Thickness(0, 8, 0, 8),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Child = checkBox
            };

            Grid.SetColumn(border, 0);
            Children.Add(border);
        }

        for (int i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            var colIndex = i + (isSelectionEnabled ? 1 : 0);

            var colDef = new ColumnDefinition { Width = new GridLength(layoutHelper.GetWidth(i)) };
            ColumnDefinitions.Add(colDef);

            var textBlock = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                IsTextSelectionEnabled = col.IsTextSelectable
            };

            var styleKey = col.IsPrimary ? "RowPrimaryTextBlockStyle" : "TableCellTextBlockStyle";
            if (global::Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue(styleKey, out var styleObj))
            {
                if (styleObj is Style style)
                {
                    textBlock.Style = style;
                }
            }

            var textBinding = new Binding
            {
                Path = new PropertyPath(col.BindingPath),
                Mode = BindingMode.OneWay
            };
            textBlock.SetBinding(TextBlock.TextProperty, textBinding);

            var isLast = i == columns.Count - 1;
            var border = new Border
            {
                Style = cellStyle,
                BorderThickness = isLast ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 1),
                Padding = new Thickness(12, 8, 12, 8),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Child = textBlock
            };

            if (col.IsTextSelectable)
            {
                AttachTextCellSelection(border);
            }

            Grid.SetColumn(border, colIndex);
            Children.Add(border);
        }

        UpdateAutomationProperties();
        UpdateRowWidth();
    }

    // Selectable text keeps the click from the list, so the cell selects the row itself. It waits for the tap:
    // on pointer press, dragging to select text would change the row too.
    private void AttachTextCellSelection(Border cell)
    {
        var pressPosition = default(Windows.Foundation.Point);
        var highlightedOnPress = false;

        cell.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            pressPosition = args.GetCurrentPoint(cell).Position;
            highlightedOnPress = DataContext != null && GetParentTable()?.IsRowHighlighted(DataContext) == true;
        }), true);

        void Toggle(PointerDeviceType device, Windows.Foundation.Point position)
        {
            var parent = GetParentTable();
            if (parent == null || DataContext == null) return;

            // A mouse drag over the text can still end as a tap.
            var dragged = device == PointerDeviceType.Mouse
                && (Math.Abs(position.X - pressPosition.X) > DragThreshold || Math.Abs(position.Y - pressPosition.Y) > DragThreshold);
            // The list already handled this click if the highlight changed since the press.
            if (dragged || parent.IsRowHighlighted(DataContext) != highlightedOnPress) return;

            parent.ToggleItemSelection(DataContext);
        }

        cell.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, args) =>
        {
            Toggle(args.PointerDeviceType, args.GetPosition(cell));
            args.Handled = true;
        }), true);
        // The second click of a double-click raises this instead of Tapped.
        cell.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, args) =>
        {
            Toggle(args.PointerDeviceType, args.GetPosition(cell));
            args.Handled = true;
        }), true);
    }

    private void UpdateRowWidth()
    {
        double total = 0;
        foreach (var colDef in ColumnDefinitions)
        {
            total += colDef.Width.Value;
        }
        Width = total;
    }

    private void UpdateAutomationProperties()
    {
        var parentTable = GetParentTable();
        if (parentTable == null) return;

        var primaryCol = parentTable.Columns.FirstOrDefault(c => c.IsPrimary) ?? parentTable.Columns.FirstOrDefault();
        if (primaryCol != null && DataContext != null)
        {
            var propName = primaryCol.BindingPath;
            var val = parentTable.GetItemPropertyValue(DataContext, propName);
            if (val != null)
            {
                AutomationProperties.SetName(this, val);
            }

            if (selectionCheckBox != null)
            {
                var cells = parentTable.Columns.SkipWhile(c => c != primaryCol)
                    .Select(c => parentTable.GetItemPropertyValue(DataContext, c.BindingPath));
                AutomationProperties.SetName(selectionCheckBox, TableAccessibility.RowSelectionName(
                    parentTable.RowSelectionLabel, cells, TextResources.Get("Value_Unknown")));
            }
        }
    }

    private OnlyWingetTable? GetParentTable()
    {
        if (cachedParentTableRef != null && cachedParentTableRef.TryGetTarget(out var table))
        {
            return table;
        }

        var parent = FindParentTable();
        if (parent != null)
        {
            cachedParentTableRef = new WeakReference<OnlyWingetTable>(parent);
            cachedIsSelectionEnabled = parent.IsSelectionEnabled;
        }
        return parent;
    }

    private OnlyWingetTable? FindParentTable()
    {
        DependencyObject curr = this;
        while (curr != null)
        {
            if (curr is OnlyWingetTable table) return table;
            curr = VisualTreeHelper.GetParent(curr);
        }
        return null;
    }
}

public sealed class OnlyWingetTableBatchSelectionEventArgs(IReadOnlyList<object> items, bool isSelected) : EventArgs
{
    public IReadOnlyList<object> Items { get; } = items;
    public bool IsSelected { get; } = isSelected;
}

public sealed class OnlyWingetTablePasteEventArgs(string text) : EventArgs
{
    public string Text { get; } = text;
}
