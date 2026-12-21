using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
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
    private bool navigatingRows;
    private WatchGridRow? pressedWatch;
    private DispatcherOperation? detailsFocusHandoff;
    private UIElement? detailsEntryTarget;
    private UIElement? detailsFocusDuringReload;
    private Button? detailsButtonDuringReload;

    private bool DetailsReloading => DataContext is WatchListViewModel
        { State: { IsLoading: true } or { SelectionPending: true } };

    internal event Action<string, UIElement?>? DetailsFocusAttempt;

    private static readonly DependencyProperty WatchStateProperty = DependencyProperty.Register(
        "WatchState", typeof(WatchListState), typeof(MyWatchesView),
        new PropertyMetadata(null, (target, change) => ((MyWatchesView)target).ApplyState((WatchListState?)change.NewValue)));

    /// <summary>Creates the responsive watch list/detail surface.</summary>
    public MyWatchesView()
    {
        InitializeComponent();
        // The grid's class handler runs before this handler, even when it handles the navigation key.
        WatchRows.AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => navigatingRows = false), handledEventsToo: true);
        WatchRows.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnWatchRowsMouseDown), handledEventsToo: true);
        WatchRows.AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler(OnWatchRowsMouseUp), handledEventsToo: true);
        WatchRows.MouseLeave += (_, _) => pressedWatch = null;
        DetailsScroll.AddHandler(LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnDetailsButtonLostKeyboardFocus), handledEventsToo: true);
        DetailsScroll.PreviewKeyDown += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, DetailsScroll)
                && args.Key is Key.PageUp or Key.PageDown or Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End)
                CancelDetailsScrollRecovery();
        };
        DetailsScroll.PreviewMouseWheel += (_, _) => CancelDetailsScrollRecovery();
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
            MatchSelection(selectedId);
            if (lastSelectedId != selectedId)
            {
                detailsButtonDuringReload = null;
                lastSelectedId = selectedId;
                if (compact == true && selectedId is not null && !navigatingRows && pressedWatch?.Id != selectedId)
                    ShowDetails();
            }
        }
        finally { applyingState = false; }

        if (!DetailsReloading && detailsFocusHandoff is null && detailsFocusDuringReload is { } interim)
            detailsFocusHandoff = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FocusDetails(interim));
    }

    private void MatchSelection(Guid? selectedId)
    {
        var selected = rows.FirstOrDefault(row => row.Id == selectedId);
        if (!ReferenceEquals(WatchRows.SelectedItem, selected))
            WatchRows.SelectedItem = selected;
    }

    private void OnWatchSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (applyingState || !ReferenceEquals(args.OriginalSource, WatchRows) || DataContext is not WatchListViewModel model)
            return;
        if (args.AddedItems.Count > 0 && args.AddedItems[0] is WatchGridRow row)
            model.SelectedRow = row.Snapshot;
        if ((WatchRows.SelectedItem as WatchGridRow)?.Id == model.SelectedRow?.Id) return;

        // Let WPF finish its selection transaction, then read whichever watch the model has selected now.
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            if (DataContext is not WatchListViewModel current) return;
            applyingState = true;
            try { MatchSelection(current.State.SelectedId); }
            finally { applyingState = false; }
        });
    }

    private void OnWatchRowsPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (compact != true) return;
        navigatingRows = args.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Tab;
        // A handled preview can prevent WPF from raising the bubbling event that normally clears the flag.
        if (navigatingRows)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => navigatingRows = false);
        if (args.Key == Key.Enter && WatchAt(args.OriginalSource as DependencyObject) is { } row)
        {
            args.Handled = true;
            OpenWatch(row);
        }
    }

    private void OnWatchRowsMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton == MouseButton.Left)
            pressedWatch = compact == true ? WatchAt(args.OriginalSource as DependencyObject) : null;
    }

    private void OnWatchRowsMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Left) return;
        var row = pressedWatch;
        pressedWatch = null;
        if (compact == true && row is not null && ReferenceEquals(WatchAt(args.OriginalSource as DependencyObject), row))
            OpenWatch(row);
    }

    private void OpenWatch(WatchGridRow row)
    {
        if (DataContext is not WatchListViewModel model) return;
        model.SelectedRow = row.Snapshot;
        if (model.State.SelectedId == row.Id) ShowDetails();
    }

    private static WatchGridRow? WatchAt(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is WatchSelectionCheckBox) return null;
            if (source is DataGridRow { Item: WatchGridRow row }) return row;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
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
        var hideList = compact == true && showingDetails;
        var listIsClosing = hideList && ListPanel.Visibility == Visibility.Visible;
        var keyboardWasInList = listIsClosing && ListPanel.IsKeyboardFocusWithin;

        CompactNavigation.Visibility = compact == true ? Visibility.Visible : Visibility.Collapsed;
        ListPanel.Visibility = hideList ? Visibility.Collapsed : Visibility.Visible;
        DetailsPanel.Visibility = compact == true && !showingDetails ? Visibility.Collapsed : Visibility.Visible;
        ListNavigation.FontWeight = showingDetails ? FontWeights.Normal : FontWeights.SemiBold;
        DetailsNavigation.FontWeight = showingDetails ? FontWeights.SemiBold : FontWeights.Normal;
        ListNavigation.BorderThickness = new(showingDetails ? 1 : 2);
        DetailsNavigation.BorderThickness = new(showingDetails ? 2 : 1);

        if (!hideList) CancelDetailsFocus();
        if (keyboardWasInList)
        {
            DetailsFocusAttempt?.Invoke("handoff-queued", null);
            // WPF queues a focus recheck when the old owner becomes invisible. Queue after the collapse,
            // below layout and binding, so that recheck cannot undo the handoff.
            detailsFocusHandoff = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FocusDetails());
        }
        else if (listIsClosing)
        {
            DetailsFocusAttempt?.Invoke("list-closed-without-keyboard-focus", null);
        }
    }

    private void OnDetailsEntryLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (ReferenceEquals(args.OldFocus, detailsEntryTarget)) CancelDetailsFocus();
    }

    private void OnDetailsButtonLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        // WPF moves focus to the scroller when a reload disables a focused command button.
        if (args.OldFocus is Button { IsEnabled: false, IsVisible: true } button
            && ReferenceEquals(args.NewFocus, DetailsScroll) && DetailsReloading)
        {
            RememberDetailsEntry(DetailsScroll);
            detailsButtonDuringReload = button;
        }
    }

    private void CancelDetailsScrollRecovery()
    {
        if (ReferenceEquals(detailsFocusDuringReload, DetailsScroll)) CancelDetailsFocus();
    }

    private void CancelDetailsFocus()
    {
        detailsFocusHandoff?.Abort();
        detailsFocusHandoff = null;
        if (detailsEntryTarget is { } target) target.LostKeyboardFocus -= OnDetailsEntryLostKeyboardFocus;
        detailsEntryTarget = null;
        detailsFocusDuringReload = null;
        detailsButtonDuringReload = null;
    }

    private void FocusDetails(UIElement? interim = null)
    {
        detailsFocusHandoff = null;
        if (interim is not null && DetailsReloading) return;
        var previousButton = detailsButtonDuringReload;
        if (interim is not null) CancelDetailsFocus();
        if (!DetailsPanel.IsVisible)
        {
            DetailsFocusAttempt?.Invoke("handoff-pane-not-visible", null);
            return;
        }

        var focused = Keyboard.FocusedElement;
        // WPF can move focus to a list ancestor, such as PageContent, while it collapses the focused row.
        var ownsFocus = interim is not null ? ReferenceEquals(focused, interim) :
            focused is null || focused is Visual visual &&
            (ReferenceEquals(visual, ListPanel) || ListPanel.IsAncestorOf(visual) || visual.IsAncestorOf(ListPanel));
        if (!ownsFocus)
        {
            DetailsFocusAttempt?.Invoke("handoff-focus-moved", focused as UIElement);
            return;
        }

        if (previousButton is { IsVisible: true, IsEnabled: true } && previousButton.Focus())
        {
            DetailsFocusAttempt?.Invoke("target-focused", previousButton);
            return;
        }
        if (interim is not null && compact != true) return;

        var target = DetailsFocusTarget(static element => element.IsVisible);
        if (!ReferenceEquals(target, DetailsNavigation))
        {
            var tookFocus = target.Focus() && DetailsPanel.IsKeyboardFocusWithin;
            DetailsFocusAttempt?.Invoke(tookFocus ? "target-focused" : "target-focus-rejected", target);
            if (tookFocus)
            {
                RememberDetailsEntry(target);
                return;
            }
        }

        var fallbackFocused = DetailsNavigation.Focus() && DetailsNavigation.IsKeyboardFocused;
        if (fallbackFocused) RememberDetailsEntry(DetailsNavigation);
        var emptyDetails = ReferenceEquals(target, DetailsNavigation);
        DetailsFocusAttempt?.Invoke(!fallbackFocused ? "fallback-focus-rejected" :
            emptyDetails ? "empty-details-fallback-focused" : "rejected-target-fallback-focused", DetailsNavigation);
    }

    private void RememberDetailsEntry(UIElement target)
    {
        CancelDetailsFocus();
        detailsEntryTarget = target;
        target.LostKeyboardFocus += OnDetailsEntryLostKeyboardFocus;
        if (DetailsReloading) detailsFocusDuringReload = target;
    }

    internal UIElement DetailsFocusTarget(Func<UIElement, bool> available) =>
        DescendantTabStops(DetailsPanel).FirstOrDefault(available) ?? DetailsNavigation;


    // Details uses declaration order. Nested tab indices, such as a grid cell's, belong to their own controls.
    internal static UIElement? FirstDetailsTabStop(DependencyObject panel) =>
        DescendantTabStops(panel).FirstOrDefault();

    private static IEnumerable<UIElement> DescendantTabStops(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is UIElement element)
            {
                if (element.Visibility != Visibility.Visible || !element.IsEnabled) continue;
                if (element.Focusable && KeyboardNavigation.GetIsTabStop(element)) yield return element;
            }
            foreach (var tabStop in DescendantTabStops(child)) yield return tabStop;
        }
    }
}
