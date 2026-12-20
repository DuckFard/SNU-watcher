using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SnuWatcher.Application.Sources;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Windows.Presentation.Watches;

namespace SnuWatcher.Desktop.Views;

/// <summary>Bindings only; source requests and watch mutations belong to the injected view model.</summary>
public partial class MyWatchesView : UserControl
{
    // Below this width the list and the details take turns. The list's four columns need at least 407 px, which the
    // list pane (about 1.1/2.1 of the view, less its card) only reaches from about 850 px; two panes any narrower
    // pushed the last column out of view, for example at 150% on a 1280x800 screen.
    internal const double CompactWidth = 850;
    private bool? compact;
    private bool showingDetails;
    private bool refitPending;
    private Guid? lastSelectedId;
    private WatchGridRow[] rows = [];
    private bool applyingState;

    private static readonly DependencyProperty WatchStateProperty = DependencyProperty.Register(
        "WatchState", typeof(WatchListState), typeof(MyWatchesView),
        new PropertyMetadata(null, (target, change) => ((MyWatchesView)target).ApplyState((WatchListState?)change.NewValue)));

    /// <summary>Creates the responsive watch list/detail surface.</summary>
    public MyWatchesView()
    {
        InitializeComponent();
        SetBinding(WatchStateProperty, new Binding(nameof(WatchListViewModel.State)));
    }

    /// <summary>Shows the bounded list and paging controls in the compact layout.</summary>
    public void ShowList() { showingDetails = false; ApplyPanelVisibility(); }

    /// <summary>Shows the selected watch's independently scrolling details in the compact layout.</summary>
    public void ShowDetails() { showingDetails = true; ApplyPanelVisibility(); }

    private void OnShowList(object sender, RoutedEventArgs args) => ShowList();
    private void OnShowDetails(object sender, RoutedEventArgs args) => ShowDetails();

    private void OnAdditionalSectionClicked(object sender, RoutedEventArgs args)
    {
        if (sender is CheckBox { DataContext: CourseSearchRow row } check && DataContext is WatchListViewModel model)
        {
            model.Additions.ToggleSection(row.Key, check.IsChecked == true);
            BindingOperations.GetMultiBindingExpression(check, CheckBox.IsCheckedProperty)?.UpdateTarget();
        }
    }

    private void ApplyState(WatchListState? state)
    {
        var snapshots = state?.Rows ?? [];
        applyingState = true;
        try
        {
            // A grouped source reset disconnects the focused cell. Only change the items when the page structure changes.
            if (rows.Length != snapshots.Length
                || !rows.Select(row => (row.Id, row.Term)).SequenceEqual(snapshots.Select(row => (row.Id, row.Term))))
            {
                rows = snapshots.Select(row => new WatchGridRow(row)).ToArray();
                ((CollectionViewSource)Resources["WatchGroups"]).Source = rows;
            }
            else
            {
                for (var index = 0; index < rows.Length; index++)
                    rows[index].Update(snapshots[index]);
            }

            var selectedId = state?.SelectedId;
            var selected = rows.FirstOrDefault(row => row.Id == selectedId);
            if (!ReferenceEquals(WatchRows.SelectedItem, selected))
                WatchRows.SelectedItem = selected;

            if (lastSelectedId != selectedId)
            {
                lastSelectedId = selectedId;
                // Arrowing through rows must leave the compact list visible for the next key.
                if (compact == true && selectedId is not null &&
                    (!WatchRows.IsKeyboardFocusWithin || Mouse.LeftButton == MouseButtonState.Pressed))
                    ShowDetails();
            }
        }
        finally { applyingState = false; }
    }

    private void OnWatchSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!applyingState && args.AddedItems.Count > 0 && args.AddedItems[0] is WatchGridRow row
            && DataContext is WatchListViewModel model)
            model.SelectedRow = row.Snapshot;
    }


    private void OnMarkToggled(object? sender, EventArgs args)
    {
        if (sender is CheckBox { IsEnabled: true, DataContext: WatchGridRow row } && DataContext is WatchListViewModel model)
            model.SetMarked(row.Id, !model.State.MarkedIds.Contains(row.Id));
    }

    private void OnMarkPressed(object sender, MouseButtonEventArgs args)
    {
        // Handling the press keeps the grid from also selecting (and, compact, opening) the row: marks are not the selection.
        if (sender is not CheckBox { IsEnabled: true }) return;
        args.Handled = true;
        OnMarkToggled(sender, args);
    }

    private void OnMarkAllToggled(object? sender, EventArgs args)
    {
        if (DataContext is WatchListViewModel model) model.SetAllMarked(!model.State.AllMarked);
    }

    private void OnRemovalConfirmationVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        // The buttons that had focus hide; after command availability settles, keep keyboard focus in the button area.
        var shown = args.NewValue is true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (shown) { CancelRemoveButton.Focus(); return; }
            if (Keyboard.FocusedElement is UIElement { IsVisible: true, IsEnabled: true }) return;
            if (!RemoveMarkedButton.Focus()) MarkAllField.Focus();
        });
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (LayoutGrid is null) return;
        var useCompact = args.NewSize.Width < CompactWidth;
        if (compact == useCompact) return;
        compact = useCompact;
        LayoutGrid.ColumnDefinitions[0].Width = new(useCompact ? 1 : 1.1, GridUnitType.Star);
        LayoutGrid.ColumnDefinitions[1].Width = useCompact ? new(0) : new(1, GridUnitType.Star);
        Grid.SetColumn(DetailsPanel, useCompact ? 0 : 1);
        ListPanel.Margin = useCompact ? new(0) : new(0, 0, 12, 0);
        ApplyPanelVisibility();
    }

    private void OnWatchRowsSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!args.WidthChanged || refitPending) return;
        // A star column keeps the width it had in an earlier, wider layout (for example while the list was hidden behind
        // the details in the compact layout) and pushes the last column out of view. Assigning the star width again, once
        // this layout pass has settled, makes the grid fit its columns to the new width instead of scrolling sideways.
        refitPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            refitPending = false;
            foreach (var column in WatchRows.Columns)
                if (column.Width.IsStar) column.Width = new DataGridLength(column.Width.Value, DataGridLengthUnitType.Star);
        });
    }

    private void ApplyPanelVisibility()
    {
        if (CompactNavigation is null) return;
        CompactNavigation.Visibility = compact == true ? Visibility.Visible : Visibility.Collapsed;
        ListPanel.Visibility = compact == true && showingDetails ? Visibility.Collapsed : Visibility.Visible;
        DetailsPanel.Visibility = compact == true && !showingDetails ? Visibility.Collapsed : Visibility.Visible;
        ListNavigation.FontWeight = showingDetails ? FontWeights.Normal : FontWeights.SemiBold;
        DetailsNavigation.FontWeight = showingDetails ? FontWeights.SemiBold : FontWeights.Normal;
        ListNavigation.BorderThickness = new(showingDetails ? 1 : 2);
        DetailsNavigation.BorderThickness = new(showingDetails ? 2 : 1);
    }
}
