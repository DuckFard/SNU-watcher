using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Common;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    private const double CompactWatchWidth = 800;

    private static async Task<long> RequireWatchListKeyboardAsync(StudentWindow window, StudentDesktopSession graph,
        StudentUiValidationClock clock, WatchKeyboardEvidence evidence, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var step = "ui_watch_keyboard_list_missing";
        var view = Visuals<MyWatchesView>(window).Single(element => element.IsVisible);
        var list = (Border)view.FindName("ListPanel");
        var details = (Border)view.FindName("DetailsPanel");
        Require(Named<ContentControl>(window, "PageContent").IsAncestorOf(list), "ui_watch_keyboard_list_ancestor_missing");
        using var trace = new WatchFocusTrace(window, list, details, view);
        try
        {
            var compact = await ShowCompactPaneAsync(window, "ListNavigation", required: false).WaitAsync(token);
            var grid = Named<DataGrid>(window, "WatchRows");
            Require(grid.Items.Count == 2, "ui_watch_keyboard_fixture_missing");
            var first = grid.Items[0];
            var second = grid.Items[1];

            var markAll = Named<CheckBox>(window, "MarkAllField");
            step = "ui_watch_keyboard_mark_all_unreachable";
            await TabToAsync(markAll);
            step = "ui_watch_keyboard_tab_entry_failed";
            Press(Key.Tab);
            await PumpAsync();
            Require(grid.IsKeyboardFocusWithin, step);

            var row = grid.ItemContainerGenerator.ContainerFromItem(first) as DataGridRow;
            if (row is not { IsKeyboardFocusWithin: true })
                await MoveAsync(Key.Up, first, "ui_watch_keyboard_initial_row_unreachable");
            else if (!row.IsSelected)
            {
                await MoveAsync(Key.Down, second, "ui_watch_keyboard_initial_selection_failed");
                await MoveAsync(Key.Up, first, "ui_watch_keyboard_initial_row_unreachable");
            }

            step = "ui_watch_keyboard_focus_lost_on_tick";
            row = grid.ItemContainerGenerator.ContainerFromItem(first) as DataGridRow;
            var focused = Keyboard.FocusedElement;
            Require(row is { IsSelected: true, IsKeyboardFocusWithin: true }, step);
            for (var tick = 0; tick < 3; tick++)
            {
                clock.AdvanceUtc(TimeSpan.FromSeconds(2));
                graph.Shell.RefreshAges();
                await PumpAsync();
                Require(ReferenceEquals(Keyboard.FocusedElement, focused) && row!.IsSelected && grid.IsEnabled, step);
            }

            await MoveAsync(Key.Down, second, "ui_watch_keyboard_down_failed");
            await MoveAsync(Key.Up, first, "ui_watch_keyboard_up_failed");
            await MoveAsync(Key.Down, second, "ui_watch_keyboard_down_failed");

            if (compact)
            {
                await TabThroughCompactListAsync(grid, first, second);
                await OpenCompactDetailsAsync(grid, details);
            }
            else
            {
                // With two watches the First button is enabled; Previous and Next have nowhere to go.
                step = "ui_watch_keyboard_paging_unreachable";
                await TabToAsync(Named<Button>(window, "FirstWatchPageButton"));
                step = "ui_watch_keyboard_details_unreachable";
                await TabToAsync(details);
                var width = window.Width;
                var minimum = window.MinWidth;
                try
                {
                    step = "ui_watch_keyboard_compact_layout_missing";
                    window.MinWidth = 640;
                    window.Width = CompactWatchWidth;
                    await PumpAsync();
                    await ShowCompactPaneAsync(window, "ListNavigation", required: true).WaitAsync(token);
                    await TabThroughCompactListAsync(grid, first, second);
                    await OpenCompactDetailsAsync(grid, details);
                }
                finally
                {
                    window.Width = width;
                    window.MinWidth = minimum;
                }
            }

            step = "ui_watch_keyboard_layout_restore_failed";
            await PumpAsync();
            evidence.Exit = trace.CaptureExit();
            evidence.SampleMouse(window, "watch-keyboard-exit");
            return evidence.WatchListKeyboardMilliseconds = elapsed.ElapsedMilliseconds;
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(step, error);
        }
        finally
        {
            if (evidence.Exit is null)
                evidence.WatchListKeyboardMilliseconds = elapsed.ElapsedMilliseconds;
        }

        Task PumpAsync() => PumpUiAsync(window).WaitAsync(token);

        void Press(Key key)
        {
            token.ThrowIfCancellationRequested();
            var focused = Keyboard.FocusedElement as UIElement ?? window;
            var source = PresentationSource.FromVisual(focused) ?? throw new InvalidOperationException(step);
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
                Source = focused
            });
        }

        async Task MoveAsync(Key key, object expected, string failure)
        {
            step = failure;
            Press(key);
            var id = ((WatchGridRow)expected).Id;
            await EventuallyAsync(() => graph.Watches.State.Details?.Source.Subscription.Id == id
                && !graph.Watches.State.SelectionPending, token);
            await PumpAsync();
            var grid = Named<DataGrid>(window, "WatchRows");
            Require(grid.ItemContainerGenerator.ContainerFromItem(expected) is DataGridRow
                { IsSelected: true, IsKeyboardFocusWithin: true }, step);
        }

        async Task OpenCompactDetailsAsync(DataGrid grid, Border details)
        {
            step = "ui_watch_keyboard_tab_reentry_failed";
            await TabToAsync(grid);
            step = "ui_watch_keyboard_enter_details_failed";
            var item = grid.CurrentCell.Item as WatchGridRow ?? throw new InvalidOperationException(step);
            var row = grid.ItemContainerGenerator.ContainerFromItem(item) as DataGridRow;
            var watches = graph.Watches;
            var enterStart = trace.Count;
            try
            {
                await WaitForSettledDetailsAsync();
                var reloadVersion = watches.SuccessfulReloadVersion;
                var previousDetails = watches.State.Details?.Source;
                Press(Key.Enter);

                step = "ui_watch_keyboard_details_focus_lost_on_reload";
                var outcome = await watches.ReloadCommand.ExecuteAsync(token).WaitAsync(token);
                Require(outcome is UiCommandOutcome.Completed or UiCommandOutcome.Busy, step);
                // A clock update reprojects the existing source. A fresh store read supplies a new source snapshot.
                await WaitForSettledDetailsAsync(() => watches.SuccessfulReloadVersion > reloadVersion
                    && watches.State.SelectedId == item.Id
                    && watches.State.Details?.Source is { } current && current.Subscription.Id == item.Id
                    && !ReferenceEquals(current, previousDetails));
                step = "ui_watch_keyboard_enter_details_failed";
                Require(details.IsVisible && !grid.IsVisible && row is { IsSelected: true }, step);
                step = "ui_watch_keyboard_enter_details_focus_failed";
                RequireDetailsFocus();
            }
            finally
            {
                evidence.Enter = trace.Capture(enterStart);
                evidence.WatchListKeyboardMilliseconds = elapsed.ElapsedMilliseconds;
            }

            async Task WaitForSettledDetailsAsync(Func<bool>? freshRead = null)
            {
                do
                {
                    await EventuallyAsync(Ready, token);
                    await PumpAsync();
                }
                while (!Ready());

                bool Ready() => !watches.ReloadCommand.IsExecuting && !watches.State.IsLoading
                    && !watches.State.SelectionPending && (freshRead?.Invoke() ?? true);
            }

            void RequireDetailsFocus()
            {
                var target = MyWatchesView.FirstDetailsTabStop(details);
                Require(target?.IsKeyboardFocused ?? (trace.UsedEmptyFallback(enterStart) &&
                    Named<Button>(window, "DetailsNavigation").IsKeyboardFocused), step);
            }

            step = "ui_watch_keyboard_tab_returned_to_hidden_list";
            Press(Key.Tab);
            await PumpAsync();
            Require(Keyboard.FocusedElement is UIElement { IsVisible: true } && !list.IsKeyboardFocusWithin, step);
        }

        async Task TabThroughCompactListAsync(DataGrid grid, object first, object second)
        {
            step = "ui_watch_keyboard_compact_tab_entry_failed";
            await TabToAsync(grid);
            var firstRow = grid.ItemContainerGenerator.ContainerFromItem(first) as DataGridRow;
            if (firstRow is { IsKeyboardFocusWithin: true, IsSelected: false })
                await MoveAsync(Key.Down, second, "ui_watch_keyboard_compact_second_row_unreachable");
            if (firstRow is not { IsSelected: true, IsKeyboardFocusWithin: true })
                await MoveAsync(Key.Up, first, "ui_watch_keyboard_compact_first_row_unreachable");

            var page = Named<Button>(window, "FirstWatchPageButton");
            for (var count = 0; count < 32 && !page.IsKeyboardFocused; count++)
            {
                step = "ui_watch_keyboard_compact_tab_opened_details";
                Press(Key.Tab);
                await PumpAsync();
                Require(list.IsVisible && !details.IsVisible, step);
            }
            step = "ui_watch_keyboard_compact_paging_unreachable";
            Require(page.IsKeyboardFocused, step);
        }

        async Task TabToAsync(UIElement target)
        {
            for (var count = 0; count < 32 && !target.IsKeyboardFocusWithin; count++)
            {
                Press(Key.Tab);
                await PumpAsync();
            }
            Require(target.IsKeyboardFocusWithin, step);
        }
    }
}
