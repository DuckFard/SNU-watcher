using System.Collections.Immutable;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation.Reads;
using SnuWatcher.Application.Sources;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Search;
using SnuWatcher.Windows.Presentation.Settings;
using SnuWatcher.Windows.Presentation.Shell;
using SnuWatcher.Windows.Tests.Presentation.Shell;
using SnuWatcher.Windows.Tests.Presentation.Common;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using Xunit;
using System.Windows.Media;
using System.Windows.Threading;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Watches;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

[Collection(WpfResourceCollection.Name)]
public sealed partial class WatchListViewTests
{
    private static readonly Lazy<Task<Dispatcher>> Ui = new(StartDispatcher);

    internal static Task<Dispatcher> GetDispatcherAsync() => Ui.Value.WaitAsync(TimeSpan.FromSeconds(15));

    [Theory]
    [InlineData(800)]
    [InlineData(1100)]
    public Task RenameFollowsTheNameField(double width) => WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        view.ShowDetails();
        var window = FocusTestWindow(view, width);
        try
        {
            window.Show();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            var field = (TextBox)view.FindName("RenameField");
            var button = Children<Button>(view).Single(candidate => ReferenceEquals(candidate.Command, model.RenameCommand));
            Assert.True(field.Focus());
            Assert.True(field.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            var forward = Keyboard.FocusedElement;
            Assert.True(button.Focus());
            Assert.True(button.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)));
            Assert.Multiple(() => Assert.Same(button, forward), () => Assert.Same(field, Keyboard.FocusedElement));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task AgeTicksKeepTheRowAndCellConnected() => WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1);
        fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        var grid = await LayoutAsync(view);
        var row = RowAt(grid, 0);
        var cell = CellIn(row);

        for (var tick = 0; tick < 3; tick++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(2));
            model.RefreshAges();
            await LayoutAsync(view);
            Assert.True(grid.IsEnabled, $"Age tick {tick + 1} disables the watch grid.");
            Assert.True(ReferenceEquals(row, RowAt(grid, 0)) && Children<DataGridCell>(row).Contains(cell)
                && ReferenceEquals(row.Item, grid.Items[0]),
                $"Age tick {tick + 1} disconnected the first watch row or its cell.");
        }

        Assert.Equal(watch.Subscription.Id, model.State.Rows[0].Id);
    });

    [Fact]
    public Task SelectingTheNextRowKeepsItsCurrentCellConnected() => WithViewAsync(async (view, fixture, model) =>
    {
        fixture.Add(1);
        var second = fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        var grid = await LayoutAsync(view);
        grid.CurrentCell = new(grid.Items[0], grid.Columns[0]);
        var nextItem = grid.Items[1];
        var nextRow = RowAt(grid, 1);
        var nextCell = CellIn(nextRow);

        // Down moves the current cell and selects that row. Actual key input is covered by the UI journey.
        grid.CurrentCell = new(nextItem, grid.Columns[0]);
        nextRow.IsSelected = true;
        await LayoutAsync(view);

        Assert.Equal(second.Subscription.Id, model.State.SelectedId);
        Assert.True(grid.IsEnabled);
        Assert.True(ReferenceEquals(nextRow, RowAt(grid, 1)) && ReferenceEquals(nextItem, grid.CurrentCell.Item)
            && Children<DataGridCell>(nextRow).Contains(nextCell),
            "Selecting the next watch disconnected its row or cleared the current cell.");
        Assert.True(nextRow.IsSelected, "Selecting the next watch did not highlight its row.");
    });

    [Fact]
    public Task SingleSectionStaysHighlightedAcrossAnAgeTick() => WithViewAsync(async (view, fixture, model) =>
    {
        fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        var grid = await LayoutAsync(view);
        grid.SetCurrentValue(DataGrid.SelectedItemProperty, grid.Items[0]);
        await ShellFixture.EventuallyAsync(() => !model.State.SelectionPending && model.State.Details is not null);
        await LayoutAsync(view);

        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        model.RefreshAges();
        await LayoutAsync(view);

        Assert.NotNull(model.State.Details);
        Assert.True(RowAt(grid, 0).IsSelected, "The single-section watch lost its highlight after RefreshAges.");
    });

    [Fact]
    public Task NewlyCreatedWatchIsHighlightedWhenDirectlyOpened() => WithViewAsync(async (view, fixture, model) =>
    {
        fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        await LayoutAsync(view);

        var watch = fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        var grid = await LayoutAsync(view);

        Assert.Equal(watch.Subscription.Id, model.State.Details?.Source.Subscription.Id);
        Assert.True(RowAt(grid, 1).IsSelected, "SelectWatchAsync opened the new watch without highlighting its row.");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NewlyCreatedWatchStaysHighlightedAfterItsFirstCheckAndAgeTicks(bool group) =>
        WithViewAsync(async (view, fixture, model) =>
        {
            var ports = new ShellPorts();
            var ui = new WpfUiDispatcher(view.Dispatcher);
            await using var search = new CourseSearchViewModel(fixture, fixture, ui, fixture.Clock);
            await using var settings = new SettingsViewModel(ports, ports, ui, fixture.Clock);
            await using var shell = new StudentShellViewModel(search, model, settings, fixture, ports, ui, fixture.Clock);
            fixture.Add(1);
            await model.ReloadCommand.ExecuteAsync();
            await LayoutAsync(view);

            var keys = group
                ? new[] { WatchPresentationFixture.Key("002"), WatchPresentationFixture.Key("003") }
                : new[] { WatchPresentationFixture.Key("002") };
            fixture.Create = command =>
            {
                var watch = new SubscriptionSnapshot(command.Id, 1, 1, command.Kind, command.Label, WatchStatus.Active,
                    command.InitialNoticeEnabled, command.Expiry, command.CreatedAtUtc,
                    command.Sections.Select(key => new MemberSnapshot(key, 0, null)));
                fixture.Put(new(new(fixture.Epoch, 1, fixture.Clock.GetUtcNow()), watch,
                    command.Sections.Select(SectionSnapshot.Unchecked)));
                return watch;
            };
            search.WatchSelection.ReplaceSelection(keys.Select(key =>
                new CourseSearchRow(key, "New watch", null, null, null, 39, 40, null, null, fixture.Clock.GetUtcNow()))
                .ToImmutableArray(), "Fall");
            await search.WatchSelection.SaveCommand.ExecuteAsync();

            var created = Assert.IsType<SubscriptionSnapshot>(search.WatchSelection.Model.State.Created);
            Assert.Equal(group ? SubscriptionKind.Group : SubscriptionKind.Section, created.Kind);
            await ShellFixture.EventuallyAsync(() => shell.SelectedPage == StudentPage.MyWatches
                && model.State.Details?.Source.Subscription.Id == created.Id && !model.State.SelectionPending);
            var grid = await LayoutAsync(view);
            Assert.True(RowAt(grid, 1).IsSelected, "The new watch was not highlighted when its details first opened.");
            Assert.False(RowAt(grid, 0).IsSelected);

            await TickAsync(3);
            var selectedBeforeFirstCheck = RowAt(grid, 1).IsSelected;
            var reloadBefore = model.SuccessfulReloadVersion;
            fixture.Put(new(new(fixture.Epoch, 1, fixture.Clock.GetUtcNow()), created,
                keys.Select(key => fixture.Current(key))));
            shell.UpdateRuntime(null, null, committedGeneration: 1);
            await ShellFixture.EventuallyAsync(() => model.SuccessfulReloadVersion > reloadBefore
                && !model.ReloadCommand.IsExecuting && !model.State.SelectionPending);
            await LayoutAsync(view);
            Assert.All(model.State.Details!.Members, member => Assert.NotNull(member.Health.LastSuccessfulAtUtc));
            var selectedAfterFirstCheck = RowAt(grid, 1).IsSelected;
            await TickAsync(4);

            Assert.True(RowAt(grid, 1).IsSelected,
                $"The new watch lost its highlight after 14 seconds (before first-check reload: {selectedBeforeFirstCheck}, after: {selectedAfterFirstCheck}).");
            Assert.False(RowAt(grid, 0).IsSelected);

            async Task TickAsync(int count)
            {
                for (var index = 0; index < count; index++)
                {
                    fixture.Clock.Advance(TimeSpan.FromSeconds(2));
                    shell.RefreshAges();
                    await LayoutAsync(view);
                }
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HighlightFollowsSelectionReloadAndPaging(bool group) => WithViewAsync(async (view, fixture, model) =>
    {
        fixture.RowsPerPage = 2;
        fixture.Add(1);
        var watch = fixture.Add(2, sections: group
            ? [fixture.Current(WatchPresentationFixture.Key("002")), fixture.Current(WatchPresentationFixture.Key("003"))]
            : [fixture.Current(WatchPresentationFixture.Key("002"))]);
        fixture.Add(3);
        await model.ReloadCommand.ExecuteAsync();
        var grid = await LayoutAsync(view);
        RowAt(grid, 1).IsSelected = true;
        await LayoutAsync(view);
        Assert.True(RowAt(grid, 1).IsSelected, "The clicked watch was not highlighted.");
        Assert.False(RowAt(grid, 0).IsSelected);

        grid.CurrentCell = new(grid.Items[0], grid.Columns[0]);
        RowAt(grid, 0).IsSelected = true;
        await LayoutAsync(view);
        Assert.True(RowAt(grid, 0).IsSelected, "The prior row was not highlighted.");
        grid.CurrentCell = new(grid.Items[1], grid.Columns[0]);
        RowAt(grid, 1).IsSelected = true;
        await LayoutAsync(view);
        Assert.True(RowAt(grid, 1).IsSelected, "The next row was not highlighted.");

        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        model.RefreshAges();
        await LayoutAsync(view);
        var afterTick = RowAt(grid, 1).IsSelected;

        fixture.Put(new(watch.Stamp, watch.Subscription, watch.Sections.Select(section => fixture.Current(section.Key, enrolled: 40))));
        await model.ReloadCommand.ExecuteAsync();
        await LayoutAsync(view);
        var afterReload = RowAt(grid, 1).IsSelected;
        Assert.All(model.State.Details!.Members, member => Assert.Equal("40/40", member.CountsText));
        await model.NextCommand.ExecuteAsync();
        await LayoutAsync(view);
        Assert.False(RowAt(grid, 0).IsSelected);
        await model.PreviousCommand.ExecuteAsync();
        await LayoutAsync(view);
        var afterPaging = RowAt(grid, 1).IsSelected;

        Assert.True(afterTick && afterReload && afterPaging,
            $"The watch was not highlighted throughout (tick: {afterTick}, reload: {afterReload}, paging: {afterPaging}).");
    });

    [Fact]
    public Task TabTargetsFollowListPagingAndDetailsOrder() => WithViewAsync(async (view, fixture, model) =>
    {
        fixture.RowsPerPage = 1;
        var first = fixture.Add(1);
        fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(first.Subscription.Id);
        var grid = await LayoutAsync(view);
        Assert.True(RowAt(grid, 0).IsSelected);

        var next = Children<Button>(view).Single(button => ReferenceEquals(button.Command, model.NextCommand));
        var pause = Children<Button>(view).Single(button => ReferenceEquals(button.Command, model.PauseCommand));
        Assert.True(next.IsEnabled && next.IsTabStop && pause.IsEnabled && pause.IsTabStop);
        var tree = Children<FrameworkElement>(view).ToList();
        Assert.True(tree.IndexOf(grid) < tree.IndexOf(next) && tree.IndexOf(next) < tree.IndexOf(pause));
    });

    [Fact]
    public Task AgeTickUpdatesRenderedStatusAndDetailsAge() => WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1, sections: [fixture.Current(WatchPresentationFixture.Key(), age: TimeSpan.FromSeconds(118))]);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        var grid = await LayoutAsync(view);
        var details = (Border)view.FindName("DetailsPanel");
        string Resource(string key) => (string)view.FindResource(key);
        Assert.DoesNotContain(Children<TextBlock>(RowAt(grid, 0)), text => text.Text == Resource("Ui.Delayed"));
        Assert.Contains(Children<TextBlock>(details), text => text.Text == string.Format(Resource("Ui.AgeMinute"), 1));

        fixture.Clock.Advance(TimeSpan.FromSeconds(4));
        model.RefreshAges();
        await LayoutAsync(view);
        Assert.Contains(Children<TextBlock>(RowAt(grid, 0)), text => text.Text == Resource("Ui.Delayed"));
        Assert.Contains(Children<TextBlock>(details), text => text.Text == string.Format(Resource("Ui.AgeMinutes"), 2));
    });

    [Fact]
    public Task AgeTickKeepsGroupsMarkedActionAndScrollOnAFullPage() => WithViewAsync(async (view, fixture, model) =>
    {
        for (var index = 1; index <= 25; index++)
        {
            var key = new SectionKey(index <= 13 ? 2025 : 2026, "2", "1", "F32.102", index.ToString("D3"), "000");
            fixture.Add(index, sections: [fixture.Current(key)]);
        }
        await model.ReloadCommand.ExecuteAsync();
        var grid = await LayoutAsync(view);
        Assert.Equal(2, grid.Items.Groups!.Count);

        model.SetMarked(WatchPresentationFixture.Id(1), true);
        await model.PauseMarkedCommand.ExecuteAsync();
        Assert.IsType<PauseSubscription>(Assert.Single(fixture.Changes));
        model.SetMarked(WatchPresentationFixture.Id(2), true);
        await LayoutAsync(view);
        var scroll = Children<ScrollViewer>(grid).First();
        scroll.ScrollToEnd();
        await LayoutAsync(view);
        var offset = scroll.VerticalOffset;
        Assert.True(offset > 0);
        var summary = model.State.BulkSummary;
        Assert.NotNull(summary);

        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        model.RefreshAges();
        await LayoutAsync(view);
        Assert.Equal(25, grid.Items.Count);
        Assert.Equal(2, grid.Items.Groups!.Count);
        Assert.Equal(WatchPresentationFixture.Id(2), Assert.Single(model.State.MarkedIds));
        Assert.Same(summary, model.State.BulkSummary);
        Assert.InRange(scroll.VerticalOffset, offset - 0.01, offset + 0.01);
        grid.ScrollIntoView(grid.Items[1]);
        await LayoutAsync(view);
        var mark = Children<CheckBox>(RowAt(grid, 1)).Single(box => box.Name == "MarkField");
        Assert.True(mark.IsChecked);
    });

    [Fact]
    public Task BackgroundReloadLeavesTheGridAvailableForSelection() => WithViewAsync(async (view, fixture, model) =>
    {
        fixture.Add(1);
        var second = fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        var grid = await LayoutAsync(view);
        var row = RowAt(grid, 1);
        var pageReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.ReadPage = async (cursor, token) =>
        {
            await pageReady.Task.WaitAsync(token);
            fixture.ReadPage = null;
            return await fixture.ReadWatchPageAsync(cursor, cancellationToken: token);
        };

        var reload = model.ReloadCommand.ExecuteAsync();
        try
        {
            await ShellFixture.EventuallyAsync(() => model.State.IsLoading);
            await LayoutAsync(view);
            Assert.True(grid.IsEnabled);
            row.IsSelected = true;
            Assert.Equal(second.Subscription.Id, model.State.SelectedId);
        }
        finally { pageReady.TrySetResult(); }
        await reload;
        await LayoutAsync(view);
        Assert.Same(row, RowAt(grid, 1));
        Assert.True(row.IsSelected);
    });

    [Fact]
    public Task RemovingSelectionKeepsTheModelsRowHighlighted() => WithViewAsync(async (view, fixture, model) =>
    {
        var first = fixture.Add(1);
        fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(first.Subscription.Id);
        var grid = await LayoutAsync(view);

        RowAt(grid, 0).IsSelected = false;
        await LayoutAsync(view);

        Assert.Equal(first.Subscription.Id, model.State.SelectedId);
        Assert.True(RowAt(grid, 0).IsSelected, "Removing selection cleared the model's selected row highlight.");
        Assert.False(RowAt(grid, 1).IsSelected);
    });

    [Fact]
    public Task RejectedSelectionKeepsTheModelsRowHighlighted() => WithViewAsync(async (view, fixture, model) =>
    {
        var first = fixture.Add(1);
        fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(first.Subscription.Id);
        var grid = await LayoutAsync(view);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Change = async (change, token) =>
        {
            await release.Task.WaitAsync(token);
            return fixture.Apply(change);
        };

        var mutation = model.PauseCommand.ExecuteAsync();
        try
        {
            await ShellFixture.EventuallyAsync(() => model.State.IsMutating);
            grid.SetCurrentValue(DataGrid.SelectedItemProperty, grid.Items[1]);
            await LayoutAsync(view);

            Assert.Equal(first.Subscription.Id, model.State.SelectedId);
            Assert.True(RowAt(grid, 0).IsSelected, "A rejected selection cleared the model's selected row highlight.");
            Assert.False(RowAt(grid, 1).IsSelected);
        }
        finally
        {
            release.TrySetResult();
            await mutation;
        }
    });

    [Fact]
    public Task SelectionAfterDisposalIsIgnored() => WithViewAsync(async (view, fixture, model) =>
    {
        var first = fixture.Add(1);
        fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(first.Subscription.Id);
        var grid = await LayoutAsync(view);
        await model.DisposeAsync();

        Assert.Null(Record.Exception(() => grid.SetCurrentValue(DataGrid.SelectedItemProperty, grid.Items[1])));
        await LayoutAsync(view);
        Assert.Equal(first.Subscription.Id, model.State.SelectedId);
        Assert.True(RowAt(grid, 0).IsSelected);
        Assert.False(RowAt(grid, 1).IsSelected);
    });

    [Fact]
    public Task CompactArrowKeyKeepsTheListOpen() => WithCompactSelectionAsync(async (view, grid, model) =>
    {
        var cell = CellIn(RowAt(grid, 0));
        SendKey(view, cell, Key.Down, Keyboard.PreviewKeyDownEvent);
        // WPF cannot move keyboard focus offscreen. Commit the selection Down makes between its routed events.
        grid.CurrentCell = new(grid.Items[1], grid.Columns[0]);
        RowAt(grid, 1).IsSelected = true;
        SendKey(view, cell, Key.Down, Keyboard.KeyDownEvent);
        await LayoutAsync(view, width: 720);

        Assert.Equal(WatchPresentationFixture.Id(2), model.State.SelectedId);
        Assert.True(RowAt(grid, 1).IsSelected);
        AssertCompactDetails(view, shown: false);
    });

    [Fact]
    public Task CompactAutomationSelectionOpensDetails() => WithCompactSelectionAsync(async (view, grid, model) =>
    {
        FocusManager.SetFocusedElement(view, CellIn(RowAt(grid, 0)));
        var peer = new DataGridItemAutomationPeer(grid.Items[1], new DataGridAutomationPeer(grid));
        ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)).Select();
        Assert.True(RowAt(grid, 1).IsSelected);
        await LayoutAsync(view, width: 720);
        Assert.Equal(WatchPresentationFixture.Id(2), model.State.SelectedId);
        AssertCompactDetails(view, shown: true);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CompactTabAcrossRowsKeepsTheListOpen(bool reverse) => WithCompactSelectionAsync(async (view, grid, model) =>
    {
        if (reverse)
        {
            await model.SelectWatchAsync(WatchPresentationFixture.Id(2));
            view.ShowList();
            await LayoutAsync(view, width: 720);
        }

        var from = RowAt(grid, reverse ? 1 : 0);
        var to = reverse ? 0 : 1;
        var cell = reverse ? CellIn(from) : Children<DataGridCell>(from).Last();
        SendKey(view, cell, Key.Tab, Keyboard.PreviewKeyDownEvent);
        // A detached DataGrid cannot move native focus. Commit the selection from the forward or reverse Tab move.
        grid.CurrentCell = new(grid.Items[to], grid.Columns[reverse ? grid.Columns.Count - 1 : 0]);
        RowAt(grid, to).IsSelected = true;
        SendKey(view, cell, Key.Tab, Keyboard.KeyDownEvent);
        await LayoutAsync(view, width: 720);

        Assert.Equal(WatchPresentationFixture.Id(to + 1), model.State.SelectedId);
        Assert.True(RowAt(grid, to).IsSelected);
        AssertCompactDetails(view, shown: false);
    });

    [Fact]
    public Task CompactTabOutDoesNotSuppressLaterAutomationSelection() => WithCompactSelectionAsync(async (view, grid, _) =>
    {
        var cell = Children<DataGridCell>(RowAt(grid, 0)).Last();
        SendKey(view, cell, Key.Tab, Keyboard.PreviewKeyDownEvent);
        SendKey(view, cell, Key.Tab, Keyboard.KeyDownEvent);
        FocusManager.SetFocusedElement(view, (Button)view.FindName("FirstWatchPageButton"));
        var peer = new DataGridItemAutomationPeer(grid.Items[1], new DataGridAutomationPeer(grid));
        ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)).Select();
        await LayoutAsync(view, width: 720);

        Assert.True(RowAt(grid, 1).IsSelected);
        AssertCompactDetails(view, shown: true);
    });

    [Fact]
    public Task CompactClickOnSelectedRowOpensDetails() => WithCompactSelectionAsync((view, grid, _) =>
    {
        var row = RowAt(grid, 0);
        SendMouse(CellIn(row), Mouse.PreviewMouseDownEvent);
        SendMouse(CellIn(row), Mouse.MouseUpEvent);
        Assert.True(row.IsSelected);
        AssertCompactDetails(view, shown: true);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CompactCrossRowMouseReleaseDoesNotOpenDetails(bool startOnMark) =>
        WithCompactSelectionAsync(async (view, grid, _) =>
        {
            var first = RowAt(grid, 0);
            UIElement press = startOnMark ? Children<WatchSelectionCheckBox>(first).Single() : CellIn(first);
            SendMouse(press, Mouse.PreviewMouseDownEvent);
            SendMouse(CellIn(RowAt(grid, 1)), Mouse.MouseUpEvent);
            await LayoutAsync(view, width: 720);

            Assert.True(first.IsSelected);
            AssertCompactDetails(view, shown: false);
        });

    [Fact]
    public Task CompactClickOnAnotherRowWaitsForMatchingRelease() => WithCompactSelectionAsync(async (view, grid, model) =>
    {
        var row = RowAt(grid, 1);
        var cell = CellIn(row);
        SendMouse(cell, Mouse.PreviewMouseDownEvent);
        // DataGrid ordinarily selects on the bubbling press after this preview.
        row.IsSelected = true;
        Assert.Equal(WatchPresentationFixture.Id(2), model.State.SelectedId);
        AssertCompactDetails(view, shown: false);

        SendMouse(cell, Mouse.MouseUpEvent);
        await LayoutAsync(view, width: 720);
        Assert.True(row.IsSelected);
        AssertCompactDetails(view, shown: true);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CompactHandoffRespectsFocusAtDispatch(bool useAncestorFallback) =>
        WithCompactSelectionAsync(async (view, grid, model) =>
        {
            var list = (Border)view.FindName("ListPanel");
            var details = (Border)view.FindName("DetailsPanel");
            var pause = Children<Button>(details).Single(button => ReferenceEquals(button.Command, model.PauseCommand));
            var outside = (Button)view.FindName("ListNavigation");
            var attempts = new List<(string Status, UIElement? Target)>();
            view.DetailsFocusAttempt += (status, target) => attempts.Add((status, target));
            FocusManager.SetIsFocusScope(view, true);
            // WPF cannot own native focus without an active window. Supply its focus observations in the
            // test thread, then let the real visibility change and Input-priority callback run.
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var writeFlag = typeof(UIElement).GetMethod("WriteFlag", flags)!;
            var focusWithin = Enum.Parse(writeFlag.GetParameters()[0].ParameterType, "IsKeyboardFocusWithinCache");
            var visible = Enum.Parse(writeFlag.GetParameters()[0].ParameterType, "IsVisibleCache");
            var keyboard = Keyboard.PrimaryDevice;
            var focus = typeof(KeyboardDevice).GetField("_focus", flags)!;
            var previous = focus.GetValue(keyboard);
            try
            {
                writeFlag.Invoke(list, [focusWithin, true]);
                SendKey(view, CellIn(RowAt(grid, 0)), Key.Enter, Keyboard.PreviewKeyDownEvent);
                Assert.Contains(attempts, attempt => attempt.Status == "handoff-queued");
                writeFlag.Invoke(list, [focusWithin, false]);
                writeFlag.Invoke(details, [visible, true]);
                writeFlag.Invoke(pause, [visible, true]);
                UIElement owner = useAncestorFallback ? view : outside;
                FocusManager.SetFocusedElement(view, owner);
                focus.SetValue(keyboard, owner);
                await LayoutAsync(view, width: 720);

                if (useAncestorFallback)
                    Assert.Contains(attempts, attempt => ReferenceEquals(attempt.Target, pause));
                else
                {
                    Assert.Contains(attempts, attempt => attempt.Status == "handoff-focus-moved" && ReferenceEquals(attempt.Target, outside));
                    Assert.DoesNotContain(attempts, attempt => ReferenceEquals(attempt.Target, pause));
                    Assert.Same(outside, FocusManager.GetFocusedElement(view));
                }
            }
            finally
            {
                focus.SetValue(keyboard, previous);
                writeFlag.Invoke(list, [focusWithin, false]);
                writeFlag.Invoke(details, [visible, false]);
                writeFlag.Invoke(pause, [visible, false]);
            }
        });

    [Fact]
    public Task CompactEnterOnSelectedRowOpensDetails() => WithCompactSelectionAsync((view, grid, _) =>
    {
        var row = RowAt(grid, 0);
        SendKey(view, CellIn(row), Key.Enter, Keyboard.PreviewKeyDownEvent);
        Assert.True(row.IsSelected);
        AssertCompactDetails(view, shown: true);
        return Task.CompletedTask;
    });

    [Fact]
    public Task CompactMarkClickKeepsTheListAndSelection() => WithCompactSelectionAsync(async (view, grid, model) =>
    {
        var row = RowAt(grid, 1);
        var mark = Children<WatchSelectionCheckBox>(row).Single();
        SendMouse(mark, Mouse.PreviewMouseDownEvent);
        SendMouse(mark, Mouse.MouseUpEvent);
        await LayoutAsync(view, width: 720);

        Assert.Equal(WatchPresentationFixture.Id(2), Assert.Single(model.State.MarkedIds));
        Assert.True(RowAt(grid, 0).IsSelected);
        Assert.False(RowAt(grid, 1).IsSelected);
        AssertCompactDetails(view, shown: false);
    });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public Task CompactEnterKeepsFocusOnPauseThroughAWatchReload(bool reloadBeforeEnter, bool moveFocus, bool returnFocus) => WithViewAsync(async (view, fixture, model) =>
    {
        var first = fixture.Add(1);
        fixture.Add(2);
        await model.ReloadCommand.ExecuteAsync();
        var grid = await LayoutAsync(view, width: 720);
        await model.SelectWatchAsync(first.Subscription.Id);
        view.ShowList();
        var window = new Window
        {
            Left = SystemParameters.VirtualScreenLeft - 1400,
            Top = SystemParameters.VirtualScreenTop - 900,
            Width = 800,
            Height = 430,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.ToolWindow,
            Content = new ContentControl { Name = "PageContent", Content = view }
        };

        var reread = new TaskCompletionSource<WatchDetailsSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = ActionGate();
        fixture.ReadDetails = (_, token) =>
        {
            readStarted.TrySetResult();
            return reread.Task.WaitAsync(token);
        };
        try
        {
            window.Show();
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            var cell = Children<DataGridCell>(RowAt(grid, 0)).Last();
            grid.CurrentCell = new DataGridCellInfo(cell);
            Keyboard.Focus(cell);
            Assert.True(cell.IsKeyboardFocused);

            var attempts = new List<string>();
            view.DetailsFocusAttempt += (status, target) => attempts.Add($"{status}: {target?.GetType().Name}");
            window.AddHandler(Keyboard.PreviewGotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, args) =>
                attempts.Add($"focus: {args.OldFocus?.GetType().Name} -> {args.NewFocus?.GetType().Name}")), true);
            var reload = reloadBeforeEnter ? model.ReloadCommand.ExecuteAsync() : null;
            if (reloadBeforeEnter)
                await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var enterReleased = false;
            window.AddHandler(Keyboard.PreviewKeyUpEvent, new KeyEventHandler((_, args) =>
                enterReleased |= args.Key == Key.Enter), true);
            HeldKeyInput.Press(cell, Key.Enter);
            Assert.True(enterReleased, "A synthetic Enter press must release the key before the next press.");
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);

            AssertCompactDetails(view, shown: true);
            var details = (Border)view.FindName("DetailsPanel");
            var scroller = Assert.IsType<ScrollViewer>(details.Child);
            Assert.True(scroller.ScrollableHeight > 0);
            var pause = (Button)view.FindName("PauseWatchButton");
            UIElement expected = moveFocus ? (Button)view.FindName("DetailsNavigation") : pause;
            if (!reloadBeforeEnter)
                Assert.True(pause.IsKeyboardFocused, $"Initial focus: {Keyboard.FocusedElement}; attempts={string.Join(", ", attempts)}.");
            reload ??= model.ReloadCommand.ExecuteAsync();
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            if (moveFocus)
            {
                var interim = Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
                Assert.Same(reloadBeforeEnter ? view.FindName("RenameField") : scroller, interim);
                Assert.True(expected.Focus());
                if (returnFocus)
                {
                    Assert.True(interim.Focus());
                    expected = interim;
                }
            }
            reread.SetResult(first);
            await reload;
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.True(expected.IsKeyboardFocused,
                $"Focus={Keyboard.FocusedElement}; first={MyWatchesView.FirstDetailsTabStop(details)}; " +
                $"scroller Focusable={scroller.Focusable}, IsTabStop={scroller.IsTabStop}; attempts={string.Join(", ", attempts)}.");

            if (moveFocus) return;
            for (var reloadNumber = 2; reloadNumber <= 3; reloadNumber++)
            {
                reread = new(TaskCreationOptions.RunContinuationsAsynchronously);
                readStarted = ActionGate();
                var nextReload = model.ReloadCommand.ExecuteAsync();
                await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                Assert.Same(scroller, Keyboard.FocusedElement);

                reread.SetResult(first);
                await nextReload;
                await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                Assert.True(pause.IsKeyboardFocused, $"After reload {reloadNumber}: {Keyboard.FocusedElement}.");
            }

            HeldKeyInput.Press(pause, Key.Tab);
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.True(((Button)view.FindName("RemoveWatchButton")).IsKeyboardFocused,
                $"After Tab: {Keyboard.FocusedElement}; modifiers={Keyboard.Modifiers}; attempts={string.Join(", ", attempts)}.");
            Assert.True(((Button)view.FindName("RemoveWatchButton")).MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)));
            Assert.True(pause.IsKeyboardFocused);
            Assert.True(scroller.Focus());
            HeldKeyInput.Press(scroller, Key.PageDown);
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.True(scroller.VerticalOffset > 0);
        }
        finally
        {
            reread.TrySetResult(first);
            window.Close();
        }
    });


    [Theory]
    [InlineData(800, nameof(WatchListViewModel.RemoveCommand))]
    [InlineData(800, nameof(WatchListViewModel.RenameCommand))]
    [InlineData(800, nameof(WatchListViewModel.PauseCommand))]
    [InlineData(1100, nameof(WatchListViewModel.RemoveCommand))]
    [InlineData(1100, nameof(WatchListViewModel.RenameCommand))]
    [InlineData(1100, nameof(WatchListViewModel.PauseCommand))]
    [InlineData(800, nameof(WatchListViewModel.RemoveCommand), Key.PageDown)]
    [InlineData(1100, nameof(WatchListViewModel.RemoveCommand), Key.PageDown)]
    [InlineData(800, nameof(WatchListViewModel.RemoveCommand), Key.Left)]
    [InlineData(1100, nameof(WatchListViewModel.RemoveCommand), Key.Right)]
    public Task DetailsButtonKeepsFocusThroughAWatchReload(double width, string commandName, Key keyDuringReload = Key.None) => WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        view.ShowDetails();
        var window = new Window
        {
            Left = SystemParameters.VirtualScreenLeft - 1400,
            Top = SystemParameters.VirtualScreenTop - 900,
            Width = width,
            Height = 430,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.ToolWindow,
            Content = view
        };

        var reread = new TaskCompletionSource<WatchDetailsSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = ActionGate();
        fixture.ReadDetails = (_, token) =>
        {
            readStarted.TrySetResult();
            return reread.Task.WaitAsync(token);
        };
        try
        {
            window.Show();
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.Equal(width < MyWatchesView.CompactWidth, ((Button)view.FindName("DetailsNavigation")).IsVisible);
            var command = typeof(WatchListViewModel).GetProperty(commandName)!.GetValue(model);
            var details = (Border)view.FindName("DetailsPanel");
            var button = Children<Button>(details).Single(candidate => ReferenceEquals(candidate.Command, command));
            Assert.True(button.Focus());

            var reload = model.ReloadCommand.ExecuteAsync();
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.False(button.IsEnabled);
            var scroller = (ScrollViewer)view.FindName("DetailsScroll");
            Assert.Same(scroller, Keyboard.FocusedElement);

            var scrollOffset = scroller.VerticalOffset;
            var expectScroll = keyDuringReload == Key.PageDown;
            if (keyDuringReload != Key.None)
            {
                HeldKeyInput.Press(scroller, keyDuringReload);
                await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                if (expectScroll) Assert.True(scroller.VerticalOffset > scrollOffset);
                else Assert.Equal(scrollOffset, scroller.VerticalOffset);
                scrollOffset = scroller.VerticalOffset;
            }

            reread.SetResult(watch);
            await reload;
            await view.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert.True(button.IsEnabled);
            Assert.Same(expectScroll ? (UIElement)scroller : button, Keyboard.FocusedElement);
            // The loading row disappears at the end of the read, so the scrollable extent can shrink.
            if (expectScroll) Assert.Equal(Math.Min(scrollOffset, scroller.ScrollableHeight), scroller.VerticalOffset);
        }
        finally
        {
            reread.TrySetResult(watch);
            window.Close();
        }
    });


    [Fact]
    public Task CompactEnterFindsTheFirstDetailsTabStop() => WithCompactSelectionAsync(async (view, grid, model) =>
    {
        SendKey(view, CellIn(RowAt(grid, 0)), Key.Enter, Keyboard.PreviewKeyDownEvent);
        await LayoutAsync(view, width: 720);

        AssertCompactDetails(view, shown: true);
        var details = (Border)view.FindName("DetailsPanel");
        var pause = Children<Button>(details).Single(button => ReferenceEquals(button.Command, model.PauseCommand));
        Assert.Same(pause, MyWatchesView.FirstDetailsTabStop(details));
        Assert.Same(pause, view.DetailsFocusTarget(static _ => true));
    });

    [Fact]
    public Task CompactEnterFindsDetailsNavigationWhenThePaneHasNoTabStops() => WithCompactSelectionAsync(async (view, grid, _) =>
    {
        var details = (Border)view.FindName("DetailsPanel");
        details.IsEnabled = false;

        SendKey(view, CellIn(RowAt(grid, 0)), Key.Enter, Keyboard.PreviewKeyDownEvent);
        await LayoutAsync(view, width: 720);

        AssertCompactDetails(view, shown: true);
        Assert.Null(MyWatchesView.FirstDetailsTabStop(details));
        Assert.Same(view.FindName("DetailsNavigation"), view.DetailsFocusTarget(static _ => true));
    });

    [Fact]
    public Task CompactAppSelectionKeepsLogicalFocusOutsideTheList() => WithCompactSelectionAsync(async (view, _, model) =>
    {
        FocusManager.SetIsFocusScope(view, true);
        var navigation = (Button)view.FindName("ListNavigation");
        FocusManager.SetFocusedElement(view, navigation);

        await model.SelectWatchAsync(WatchPresentationFixture.Id(2));
        await LayoutAsync(view, width: 720);

        AssertCompactDetails(view, shown: true);
        Assert.Same(navigation, FocusManager.GetFocusedElement(view));
    });

    [Theory]
    [InlineData(false, "Ui.WatchRemoved")]
    [InlineData(true, "Ui.WatchRemovedReloadFailed")]
    public Task CompactDetailsDisplaysConfirmedRemoval(bool failReload, string expectedKey) =>
        WithViewAsync(async (view, fixture, model) =>
        {
            var watch = fixture.Add(1);
            await LayoutAsync(view, width: 720);
            await model.SelectWatchAsync(watch.Subscription.Id);
            await LayoutAsync(view, width: 720);
            var message = (TextBlock)view.FindName("CompactRemovalMessage");
            Assert.Equal(Visibility.Collapsed, message.Visibility);
            fixture.Change = (change, _) =>
            {
                var receipt = fixture.Apply(change);
                fixture.FailReads = failReload;
                return Task.FromResult(receipt);
            };

            await model.RemoveCommand.ExecuteAsync();
            await LayoutAsync(view, width: 720);

            AssertCompactDetails(view, shown: true);
            Assert.Equal(expectedKey, model.State.MessageKey);
            Assert.Equal(Visibility.Visible, message.Visibility);
            Assert.True(message.ActualHeight > 0);
            Assert.Equal((string)view.FindResource(expectedKey), message.Text);

            view.Resources.MergedDictionaries.Add(new()
            {
                Source = new("/SnuWatcher.Windows.Tests;component/Resources/Strings.ko.xaml", UriKind.Relative)
            });
            await LayoutAsync(view, width: 720);
            Assert.Equal((string)view.FindResource(expectedKey), message.Text);

            await LayoutAsync(view);
            Assert.Equal(Visibility.Collapsed, message.Visibility);
        });

    private static Task WithCompactSelectionAsync(Func<MyWatchesView, DataGrid, WatchListViewModel, Task> exercise) =>
        WithViewAsync(async (view, fixture, model) =>
        {
            var first = fixture.Add(1);
            fixture.Add(2);
            await model.ReloadCommand.ExecuteAsync();
            await LayoutAsync(view, width: 720);
            await model.SelectWatchAsync(first.Subscription.Id);
            AssertCompactDetails(view, shown: true);
            view.ShowList();
            var grid = await LayoutAsync(view, width: 720);
            Assert.True(RowAt(grid, 0).IsSelected);
            await exercise(view, grid, model);
        });

    private static void AssertCompactDetails(MyWatchesView view, bool shown)
    {
        var list = (Border)view.FindName("ListPanel");
        var details = (Border)view.FindName("DetailsPanel");
        Assert.Equal(shown ? Visibility.Collapsed : Visibility.Visible, list.Visibility);
        Assert.Equal(shown ? Visibility.Visible : Visibility.Collapsed, details.Visibility);
    }

    private static void SendMouse(UIElement target, RoutedEvent routedEvent) =>
        target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = routedEvent });

    private static void SendKey(MyWatchesView view, UIElement target, Key key, RoutedEvent routedEvent)
    {
        var source = new OffscreenInputSource(view);
        try { Raise(routedEvent); }
        finally { Raise(routedEvent == Keyboard.PreviewKeyDownEvent ? Keyboard.PreviewKeyUpEvent : Keyboard.KeyUpEvent); }

        void Raise(RoutedEvent route) =>
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                { RoutedEvent = route });
    }

    private sealed class OffscreenInputSource(Visual root) : PresentationSource
    {
        public override Visual RootVisual { get; set; } = root;
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;
    }

    private static Window FocusTestWindow(UIElement content, double width) => new()
    {
        Left = SystemParameters.VirtualScreenLeft - 1400,
        Top = SystemParameters.VirtualScreenTop - 900,
        Width = width,
        Height = 430,
        ShowInTaskbar = false,
        ShowActivated = false,
        WindowStyle = WindowStyle.ToolWindow,
        Content = content
    };

    private static async Task WithViewAsync(Func<MyWatchesView, WatchPresentationFixture, WatchListViewModel, Task> exercise)
    {
        var ui = await GetDispatcherAsync();
        await ui.InvokeAsync(async () =>
        {
            await using var fixture = new WatchPresentationFixture();
            await using var model = new WatchListViewModel(fixture, fixture, fixture, new WpfUiDispatcher(ui),
                fixture.Clock, () => fixture.AppliedTarget, _ => "Fall");
            var view = new MyWatchesView { DataContext = model };
            Keyboard.ClearFocus();
            try { await exercise(view, fixture, model); }
            finally { Keyboard.ClearFocus(); }
        }).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static Task<Dispatcher> StartDispatcher()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                foreach (var name in new[] { "StudentPalette", "StudentTheme", "Strings.en" })
                    application.Resources.MergedDictionaries.Add(new()
                    {
                        Source = new($"/SnuWatcher.Windows.Tests;component/Resources/{name}.xaml", UriKind.Relative)
                    });
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    private static async Task<DataGrid> LayoutAsync(MyWatchesView view, double width = 1200)
    {
        view.Measure(new(width, 520));
        view.Arrange(new(0, 0, width, 520));
        await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        view.UpdateLayout();
        return (DataGrid)view.FindName("WatchRows");
    }

    private static DataGridRow RowAt(DataGrid grid, int index) =>
        Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(index));

    private static DataGridCell CellIn(DataGridRow row) => Children<DataGridCell>(row).First();

    internal static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in Children<T>(child)) yield return descendant;
        }
    }
}
