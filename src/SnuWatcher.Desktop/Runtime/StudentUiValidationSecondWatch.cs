using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SnuWatcher.Application.Monitoring.Health;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Core;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Windows.Presentation.Search;
using SnuWatcher.Windows.Presentation.Shell;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    /// <summary>
    /// Adds a second watch while one exists, as students do, and requires it to open cleanly and both rows to be
    /// selectable from the list. A new watch's first check can finish while the app is opening it; that once stopped
    /// monitoring with a saved-data error. The watch is removed again so later stages see the original single watch.
    /// </summary>
    private static async Task<long> RequireSecondWatchOpensAsync(StudentWindow window, StudentDesktopSession graph, StudentUiValidationClock clock, Guid firstId,
        WatchKeyboardEvidence watchKeyboard, CancellationToken ct)
    {
        await NavigateAsync(window, graph, StudentPage.FindCourses);
        await SetResultTickAsync(window, graph, StudentUiValidationSource.Key012, false);
        await SetResultTickAsync(window, graph, StudentUiValidationSource.Key013, true);
        await ShowSearchPaneAsync(window, details: true);
        Named<TabControl>(window, "SidePanel").SelectedIndex = 1;
        await PumpUiAsync(window);
        Require(graph.Search.WatchSelection.Model.State.Rows.Length == 1, "ui_second_watch_selection_failed");
        SetText(window, "WatchLabelField", "Second choice (Demo)");
        // No initial-availability alert: the saved alert history checked later stays exactly as before.
        var initial = Visuals<CheckBox>(window).Single(box => box.IsVisible
            && box.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path == nameof(WatchSelectionViewModel.InitialNoticeEnabled));
        initial.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        initial.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateSource();
        await InvokeCommandAsync(window, graph.Search.WatchSelection.SaveCommand, ct);
        var second = graph.Search.WatchSelection.Model.State.Created ?? throw new InvalidOperationException("ui_second_watch_receipt_missing");
        Require(second.Kind == SubscriptionKind.Section && !second.InitialNoticeEnabled, "ui_second_watch_receipt_invalid");
        await EventuallyAsync(() => HasFailed(graph) || graph.Shell.SelectedPage == StudentPage.MyWatches
            && graph.Watches.State.SelectedId == second.Id && graph.Watches.State.Details is not null && !graph.Watches.State.SelectionPending, ct);
        // Its first check completes while it is open; that reload must not turn into a failure either.
        await EventuallyAsync(() => HasFailed(graph)
            || graph.Watches.State.Details?.Members.All(member => member.Health.DataState == SectionDataState.Current) == true, ct);
        await PumpUiAsync(window);
        Require(!HasFailed(graph), "ui_second_watch_open_failed");

        var watchListKeyboardMilliseconds = await RequireWatchListKeyboardAsync(window, graph, clock, watchKeyboard, ct);

        await SelectWatchRowAsync(window, graph, firstId, ct);
        await SelectWatchRowAsync(window, graph, second.Id, ct);
        await RequireCompactRemovalAsync(window, graph, ct);
        await SelectWatchRowAsync(window, graph, firstId, ct);
        Require(!HasFailed(graph), "ui_second_watch_open_failed");

        // Restore the course page's original two-section selection.
        await NavigateAsync(window, graph, StudentPage.FindCourses);
        await SetResultTickAsync(window, graph, StudentUiValidationSource.Key012, true);
        Require(graph.Search.WatchSelection.Model.State.Rows.Length == 2, "ui_second_watch_selection_failed");
        await NavigateAsync(window, graph, StudentPage.MyWatches);
        await EventuallyAsync(() => graph.Watches.State.SelectedId == firstId && graph.Watches.State.Details is not null
            && !graph.Watches.State.SelectionPending && !graph.Watches.ReloadCommand.IsExecuting, ct);
        await PumpUiAsync(window);
        return watchListKeyboardMilliseconds;
    }

    private static async Task RequireCompactRemovalAsync(StudentWindow window, StudentDesktopSession graph, CancellationToken ct)
    {
        var width = window.Width;
        try
        {
            // Keep the original layout for opening and selecting watches, then exercise removal in compact details.
            if (!await ShowCompactPaneAsync(window, "DetailsNavigation", required: false))
            {
                window.Width = CompactWatchWidth;
                await PumpUiAsync(window);
                await ShowCompactPaneAsync(window, "DetailsNavigation", required: true);
            }
            await InvokeCommandAsync(window, graph.Watches.RemoveCommand, ct);
            await EventuallyAsync(() => graph.Watches.State.Rows.Length == 1 && !graph.Watches.State.IsMutating, ct);
            Require(graph.Watches.State.MessageKey == "Ui.WatchRemoved", "ui_second_watch_remove_message_failed");
            await PumpUiAsync(window);
            var message = Named<TextBlock>(window, "CompactRemovalMessage");
            Require(IsRenderedTextVisible(message, window, allowWrap: true)
                && message.Text == (string)window.FindResource("Ui.WatchRemoved"),
                "ui_second_watch_compact_remove_message_failed");
        }
        finally
        {
            if (window.Width != width)
            {
                window.Width = width;
                await PumpUiAsync(window);
            }
        }
    }

    private static bool HasFailed(StudentDesktopSession graph) => graph.FailureTask.IsCompleted || graph.Shell.State.IssueKey is not null;

    /// <summary>Selects a watch the way a click does: through the list's own selection, never the view model.</summary>
    private static async Task SelectWatchRowAsync(StudentWindow window, StudentDesktopSession graph, Guid id, CancellationToken ct)
    {
        // The compact layout (for example a laptop at 200%) shows one pane; opening a watch shows its details.
        await ShowCompactPaneAsync(window, "ListNavigation", required: false);
        var grid = Named<DataGrid>(window, "WatchRows");
        var row = grid.Items.OfType<WatchGridRow>().SingleOrDefault(candidate => candidate.Id == id)
            ?? throw new InvalidOperationException("ui_watch_row_missing");
        grid.ScrollIntoView(row); grid.UpdateLayout();
        var container = grid.ItemContainerGenerator.ContainerFromItem(row) as DataGridRow
            ?? throw new InvalidOperationException("ui_watch_row_not_realized");
        container.IsSelected = true;
        await EventuallyAsync(() => HasFailed(graph) || graph.Watches.State.SelectedId == id
            && graph.Watches.State.Details?.Source.Subscription.Id == id && !graph.Watches.State.SelectionPending, ct);
        await PumpUiAsync(window);
        Require(!HasFailed(graph) && container.IsSelected, "ui_watch_row_selection_failed");
    }

    private static async Task SetResultTickAsync(StudentWindow window, StudentDesktopSession graph, SectionKey key, bool ticked)
    {
        await ShowSearchPaneAsync(window, details: false);
        var results = Named<DataGrid>(window, "ResultsGrid");
        var item = RequireResultItem(results, key);
        results.ScrollIntoView(item); results.UpdateLayout();
        var row = results.ItemContainerGenerator.ContainerFromItem(item) as DataGridRow
            ?? throw new InvalidOperationException("ui_result_row_not_realized");
        var check = Visuals<CheckBox>(row).FirstOrDefault(box => box.DataContext is CourseResultRow)
            ?? throw new InvalidOperationException("ui_result_selection_missing");
        var expected = graph.Search.Model.State.Rows.Where(result => result.IsSelected && result.Row.Key != key)
            .Select(result => result.Row.Key).ToHashSet();
        if (ticked) expected.Add(key);
        if (check.IsChecked != ticked)
        {
            Toggle(check);
            await PumpUiAsync(window);
        }
        Require(check.IsChecked == ticked
            && expected.SetEquals(graph.Search.WatchSelection.Model.State.Rows.Select(section => section.Key)),
            "ui_result_selection_failed");
    }
}
