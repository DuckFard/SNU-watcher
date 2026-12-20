using System.Collections.Immutable;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation.Reads;
using SnuWatcher.Application.Sources;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Search;
using SnuWatcher.Windows.Presentation.Settings;
using SnuWatcher.Windows.Presentation.Shell;
using SnuWatcher.Windows.Tests.Presentation.Shell;
using System.Windows;
using System.Windows.Controls;
using Xunit;
using System.Windows.Media;
using System.Windows.Threading;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Watches;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

public sealed class WatchListViewTests
{
    private static readonly Lazy<Task<Dispatcher>> Ui = new(StartDispatcher);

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

    private static async Task WithViewAsync(Func<MyWatchesView, WatchPresentationFixture, WatchListViewModel, Task> exercise)
    {
        var ui = await Ui.Value.WaitAsync(TimeSpan.FromSeconds(15));
        await ui.InvokeAsync(async () =>
        {
            await using var fixture = new WatchPresentationFixture();
            await using var model = new WatchListViewModel(fixture, fixture, fixture, new WpfUiDispatcher(ui),
                fixture.Clock, () => fixture.AppliedTarget, _ => "Fall");
            var view = new MyWatchesView { DataContext = model };
            await exercise(view, fixture, model);
        }).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static Task<Dispatcher> StartDispatcher()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new System.Windows.Application();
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

    private static async Task<DataGrid> LayoutAsync(MyWatchesView view)
    {
        view.Measure(new(1200, 520));
        view.Arrange(new(0, 0, 1200, 520));
        await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        view.UpdateLayout();
        return (DataGrid)view.FindName("WatchRows");
    }

    private static DataGridRow RowAt(DataGrid grid, int index) =>
        Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(index));

    private static DataGridCell CellIn(DataGridRow row) => Children<DataGridCell>(row).First();

    private static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in Children<T>(child)) yield return descendant;
        }
    }
}
