using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SnuWatcher.Application.Monitoring.Health;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation.Preferences;
using SnuWatcher.Core;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Windows.Presentation.Search;
using SnuWatcher.Windows.Presentation.Shell;
using SnuWatcher.Windows.Presentation.Watches;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    /// <summary>
    /// Exercises bulk actions in English and compact Korean using two temporary watches.
    /// </summary>
    private static async Task RequireBulkActionsAsync(StudentWindow window, StudentDesktopSession graph, Guid firstId,
        CancellationToken ct)
    {
        var originalRevision = graph.Watches.State.Rows.Single(row => row.Id == firstId).Definition.DefinitionRevision;
        var added = new[]
        {
            await AddBulkWatchAsync(window, graph, StudentUiValidationSource.Key012, StudentUiValidationSource.Key013, "Bulk choice 012 (Demo)", ct),
            await AddBulkWatchAsync(window, graph, StudentUiValidationSource.Key013, StudentUiValidationSource.Key012, "Bulk choice 013 (Demo)", ct),
        };
        await RequireBulkPauseResumeAsync(window, graph, firstId, added, ct);

        var restore = new Rect(window.Left, window.Top, window.Width, window.Height);
        var minimum = new Size(window.MinWidth, window.MinHeight);
        await SaveLanguageAsync(window, graph, UiLanguage.Korean, ct);
        window.MinWidth = 640; window.MinHeight = 352; window.Width = 640; window.Height = 352;
        await NavigateAsync(window, graph, StudentPage.MyWatches, ct);
        try
        {
            Require(await ShowCompactPaneAsync(window, "ListNavigation", required: false), "ui_bulk_compact_layout_missing");
            await RequireBulkPauseResumeAsync(window, graph, firstId, added, ct);

            foreach (var id in added)
            {
                await EventuallyAsync(() => graph.Watches.State.CanMark, ct);
                await ToggleWatchRowMarkAsync(window, graph, id, marked: true, ct);
            }
            graph.Shell.RefreshAges();
            await PumpUiAsync(window);
            Require(graph.Watches.State.MarkedIds.SetEquals(added), "ui_bulk_row_mark_failed");
            await RequireReachableAsync(Named<Button>(window, "RemoveMarkedButton"), window, "ui_bulk_remove_unreachable");
            InvokeButton(Named<Button>(window, "RemoveMarkedButton"));
            await EventuallyAsync(() => graph.Watches.State.IsRemovalPending, ct);
            await PumpUiAsync(window);
            var cancel = Named<Button>(window, "CancelRemoveButton");
            await EventuallyAsync(() => ReferenceEquals(Keyboard.FocusedElement, cancel), ct);
            var prompt = Named<TextBlock>(window, "RemovalPromptText");
            var expected = string.Format(CultureInfo.InvariantCulture, (string)window.FindResource("Ui.BulkRemovePrompt"), added.Length);
            Require(prompt.Text == expected && expected.Contains("관심 강좌", StringComparison.Ordinal)
                && IsRenderedTextVisible(prompt, window), "ui_bulk_removal_prompt_missing");
            Require(!Visuals<Button>(window).Any(button => button.IsVisible && button.Name == "PauseMarkedButton")
                && graph.Watches.State.Rows.Length == 3, "ui_bulk_removed_before_confirmation");
            RequireReadableAutomationNames(window, "ui_bulk_name_unreadable");
            await ObserveCommandAsync(graph.Watches.ConfirmRemoveMarkedCommand,
                () => InvokeButton(Named<Button>(window, "ConfirmRemoveButton")), ct);
            await EventuallyAsync(() => graph.Watches.State.Rows.Length == 1 && !graph.Watches.State.IsMutating, ct);
            await PumpUiAsync(window);
            Require(graph.Watches.State.Rows[0].Id == firstId
                && graph.Watches.State.Rows[0].Definition.DefinitionRevision == originalRevision
                && graph.Watches.State.BulkSummary?.Headline is { Key: "Ui.BulkRemoved", Count: 2 }
                && IsRenderedTextVisible(Named<TextBlock>(window, "BulkHeadline"), window), "ui_bulk_remove_failed");
        }
        finally
        {
            window.MinWidth = minimum.Width; window.MinHeight = minimum.Height;
            window.Width = restore.Width; window.Height = restore.Height; window.Left = restore.Left; window.Top = restore.Top;
            await PumpUiAsync(window);
        }
        await SaveLanguageAsync(window, graph, UiLanguage.English, ct);
        await NavigateAsync(window, graph, StudentPage.FindCourses, ct);
        await SetResultTickAsync(window, graph, StudentUiValidationSource.Key012, true);
        await NavigateAsync(window, graph, StudentPage.MyWatches, ct);
        await SelectWatchRowAsync(window, graph, firstId, ct);
    }

    private static async Task RequireBulkPauseResumeAsync(StudentWindow window, StudentDesktopSession graph, Guid firstId,
        Guid[] added, CancellationToken ct)
    {
        foreach (var (name, command, status, key) in new[]
        {
            ("PauseMarkedButton", graph.Watches.PauseMarkedCommand, WatchStatus.Paused, "Ui.BulkPaused"),
            ("ResumeMarkedButton", graph.Watches.ResumeMarkedCommand, WatchStatus.Active, "Ui.BulkResumed"),
        })
        {
            await ShowCompactPaneAsync(window, "ListNavigation", required: false);
            await EventuallyAsync(() => graph.Watches.State.CanMark && graph.Watches.State.Rows.Length == 3, ct);
            await PumpUiAsync(window);
            var markAll = Named<CheckBox>(window, "MarkAllField");
            Require(markAll.Focus(), "ui_bulk_mark_all_unreachable");
            Toggle(markAll);
            await EventuallyAsync(() => graph.Watches.State.AllMarked, ct);
            Require(graph.Watches.State.Rows.All(row => row.IsMarked), "ui_bulk_mark_all_failed");
            // Later stages verify the original watch's activation generation across restart.
            await ToggleWatchRowMarkAsync(window, graph, firstId, marked: false, ct);
            Require(graph.Watches.State.MarkedIds.SetEquals(added), "ui_bulk_row_mark_failed");
            RequireReadableAutomationNames(window, "ui_bulk_name_unreadable");
            var button = Named<Button>(window, name);
            await RequireReachableAsync(button, window, "ui_bulk_action_unreachable");
            await ObserveCommandAsync(command, () => InvokeButton(button), ct);
            await EventuallyAsync(() => !graph.Watches.State.IsMutating && graph.Watches.State.BulkSummary is not null, ct);
            await PumpUiAsync(window);
            Require(graph.Watches.State.Rows.All(row => row.Status == (row.Id == firstId ? WatchStatus.Active : status))
                && graph.Watches.State.MarkedIds.IsEmpty
                && graph.Watches.State.BulkSummary?.Headline is { Count: 2 } headline && headline.Key == key
                && IsRenderedTextVisible(Named<TextBlock>(window, "BulkHeadline"), window), "ui_bulk_" + name + "_failed");
        }
    }

    private static async Task<Guid> AddBulkWatchAsync(StudentWindow window, StudentDesktopSession graph, SectionKey key,
        SectionKey other, string label, CancellationToken ct)
    {
        await NavigateAsync(window, graph, StudentPage.FindCourses);
        await SetResultTickAsync(window, graph, other, false);
        await SetResultTickAsync(window, graph, key, true);
        await ShowSearchPaneAsync(window, details: true);
        Named<TabControl>(window, "SidePanel").SelectedIndex = 1;
        await PumpUiAsync(window);
        SetText(window, "WatchLabelField", label);
        var initial = Visuals<CheckBox>(window).Single(box => box.IsVisible
            && box.GetBindingExpression(ToggleButton.IsCheckedProperty)?.ParentBinding.Path.Path == nameof(WatchSelectionViewModel.InitialNoticeEnabled));
        initial.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        initial.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateSource();
        await InvokeCommandAsync(window, graph.Search.WatchSelection.SaveCommand, ct);
        var added = graph.Search.WatchSelection.Model.State.Created ?? throw new InvalidOperationException("ui_bulk_watch_receipt_missing");
        await EventuallyAsync(() => HasFailed(graph) || graph.Watches.State.SelectedId == added.Id && !graph.Watches.State.SelectionPending
            && graph.Watches.State.Details?.Members.All(member => member.Health.DataState == SectionDataState.Current) == true, ct);
        Require(!HasFailed(graph), "ui_bulk_watch_open_failed");
        return added.Id;
    }

    private static async Task ToggleWatchRowMarkAsync(StudentWindow window, StudentDesktopSession graph, Guid id,
        bool marked, CancellationToken ct)
    {
        var grid = Named<DataGrid>(window, "WatchRows");
        grid.ScrollIntoView(graph.Watches.State.Rows.Single(candidate => candidate.Id == id));
        await PumpUiAsync(window);
        await RequireReachableAsync(FindMark(), window, "ui_bulk_row_mark_unreachable");
        // Scrolling and age updates can recycle a row. Activate its current control without scrolling it again.
        var mark = FindMark();
        Require(mark.DataContext is WatchRow row && row.Id == id && !VisibleBounds(mark, window).IsEmpty,
            "ui_bulk_row_mark_control_stale");
        Toggle(mark, bringIntoView: false);
        await EventuallyAsync(() => graph.Watches.State.MarkedIds.Contains(id) == marked, ct);

        CheckBox FindMark()
        {
            var item = graph.Watches.State.Rows.Single(candidate => candidate.Id == id);
            var container = grid.ItemContainerGenerator.ContainerFromItem(item) as DataGridRow
                ?? throw new InvalidOperationException("ui_watch_row_not_realized");
            return Visuals<CheckBox>(container).Single(box => box.Name == "MarkField");
        }
    }
}
