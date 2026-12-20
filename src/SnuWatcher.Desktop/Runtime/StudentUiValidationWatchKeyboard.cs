using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SnuWatcher.Desktop.Presentation;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    private static async Task<long> RequireWatchListKeyboardAsync(StudentWindow window, StudentDesktopSession graph,
        StudentUiValidationClock clock, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        var compact = await ShowCompactPaneAsync(window, "ListNavigation", required: false);
        var grid = Named<DataGrid>(window, "WatchRows");
        Require(grid.Items.Count == 2, "ui_watch_keyboard_fixture_missing");
        var first = grid.Items[0];
        var second = grid.Items[1];
        grid.ScrollIntoView(first);
        await PumpUiAsync(window);
        var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(first);
        var cell = Visuals<DataGridCell>(row).First(control => control.Column.DisplayIndex == 0);
        Keyboard.Focus(cell);
        Require(ReferenceEquals(Keyboard.FocusedElement, cell), "ui_watch_keyboard_initial_focus_missing");
        row.IsSelected = true;

        for (var tick = 0; tick < 3; tick++)
        {
            clock.AdvanceUtc(TimeSpan.FromSeconds(2));
            graph.Shell.RefreshAges();
            await PumpUiAsync(window);
            Require(ReferenceEquals(Keyboard.FocusedElement, cell) && row.IsSelected && grid.IsEnabled,
                "ui_watch_keyboard_focus_lost_on_tick");
        }

        await MoveAsync(Key.Down, second);
        await MoveAsync(Key.Up, first);
        await MoveAsync(Key.Down, second);

        await TabToAsync(Named<Button>(window, "FirstWatchPageButton"), "ui_watch_keyboard_paging_unreachable");
        if (!compact)
            await TabToAsync(Named<Border>(window, "DetailsPanel"), "ui_watch_keyboard_details_unreachable");
        return elapsed.ElapsedMilliseconds;

        async Task MoveAsync(Key key, object expected)
        {
            var focused = (UIElement)Keyboard.FocusedElement;
            var source = PresentationSource.FromVisual(focused)
                ?? throw new InvalidOperationException("ui_watch_keyboard_source_missing");
            focused.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
            {
                RoutedEvent = Keyboard.KeyDownEvent
            });
            var id = ((WatchGridRow)expected).Id;
            await EventuallyAsync(() => graph.Watches.State.Details?.Source.Subscription.Id == id
                && !graph.Watches.State.SelectionPending, ct);
            await PumpUiAsync(window);
            Require(grid.ItemContainerGenerator.ContainerFromItem(expected) is DataGridRow
                { IsSelected: true, IsKeyboardFocusWithin: true }, "ui_watch_keyboard_focus_lost_on_selection");
        }

        async Task TabToAsync(UIElement target, string failure)
        {
            for (var step = 0; step < 12 && !target.IsKeyboardFocusWithin; step++)
            {
                Require(Keyboard.FocusedElement is UIElement focused
                    && focused.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)), failure);
                await PumpUiAsync(window);
            }
            Require(target.IsKeyboardFocusWithin, failure);
        }
    }
}
