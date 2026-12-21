using System.Collections.Immutable;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Sources;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Search;
using SnuWatcher.Windows.Tests.Presentation.Shell;
using SnuWatcher.Windows.Tests.Presentation.Watches;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;
using Xunit.Abstractions;

namespace SnuWatcher.Windows.Tests.Presentation.Search;

[Collection(WpfResourceCollection.Name)]
public sealed class FindCoursesViewTests(ITestOutputHelper output)
{
    [Fact]
    public Task TickingASectionWithSpaceKeepsTheSelectedRowAndKeyboardFocus() => WithViewAsync(1200, async (view, model) =>
    {
        var grid = Assert.IsType<DataGrid>(view.FindName("ResultsGrid"));
        Assert.Equal(2, grid.Items.Count);
        var item = model.Model.State.Rows[0];
        var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
        row.IsSelected = true;
        await ShellFixture.EventuallyAsync(() => model.Details.Model.State.Key is not null);
        await LayoutAsync(view);
        var check = Assert.Single(WatchListViewTests.Children<CheckBox>(row));
        Assert.False(item.IsSelected);
        Assert.Empty(model.WatchSelection.Model.State.Rows);
        Keyboard.Focus(check);
        Assert.True(check.IsKeyboardFocused,
            $"Initial keyboard focus expected on the section checkbox. Actual: {DescribeFocus()}.");
        output.WriteLine($"Initial keyboard focus: {DescribeFocus()}, IsKeyboardFocused={check.IsKeyboardFocused}.");

        var gridItem = grid.Items[0];
        var itemsSource = grid.ItemsSource;
        var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(check));
        var publications = 0;
        model.WatchSelection.Model.PropertyChanged += (_, _) => publications++;
        var clicked = false;
        check.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => clicked = true), true);
        SendSpace(check, source, Keyboard.PreviewKeyDownEvent);
        var leftButtonAtKeyUp = Mouse.LeftButton;
        SendSpace(check, source, Keyboard.PreviewKeyUpEvent);
        await LayoutAsync(view);

        var updatedItem = model.Model.State.Rows.Single(result => result.Row.Key == item.Row.Key);
        var watchContainsSection = model.WatchSelection.Model.State.Rows.Any(section => section.Key == item.Row.Key);
        var tick = $"Model tick: Click={clicked}, IsSelected={updatedItem.IsSelected}, WatchSelection={watchContainsSection}, Mouse.LeftButton before KeyUp={leftButtonAtKeyUp}.";
        output.WriteLine(tick);
        Assert.True(clicked && updatedItem.IsSelected && watchContainsSection, tick);
        Assert.Equal(1, publications);

        var updatedIndex = model.Model.State.Rows.IndexOf(updatedItem);
        var updatedRow = grid.ItemContainerGenerator.ContainerFromIndex(updatedIndex) as DataGridRow;
        var sameRow = ReferenceEquals(row, updatedRow);
        var rowResult = $"Row: exists={updatedRow is not null}, IsSelected={updatedRow?.IsSelected}, same instance={sameRow}.";
        var focusResult = $"Focus: {DescribeFocus()}, original checkbox focused={check.IsKeyboardFocused}.";
        output.WriteLine(rowResult);
        output.WriteLine(focusResult);
        Assert.Multiple(
            () => Assert.True(updatedRow is { IsSelected: true } && sameRow, rowResult),
            () => Assert.Same(itemsSource, grid.ItemsSource),
            () => Assert.Same(gridItem, grid.Items[updatedIndex]),
            () => Assert.True(check.IsKeyboardFocused, focusResult));
    });

    [Fact]
    public Task AutomationToggleUpdatesTheBoxAndWatchSelectionInBothDirections() => WithViewAsync(1200, async (view, model) =>
    {
        var grid = GridIn(view);
        var item = grid.Items[0];
        var row = RowAt(grid, 0);
        var check = Assert.Single(WatchListViewTests.Children<CheckBox>(row));
        var key = model.Model.State.Rows[0].Row.Key;
        var side = Assert.IsType<TabControl>(view.FindName("SidePanel"));
        var toggle = AutomationToggleFor(check);
        Keyboard.Focus(check);
        Assert.True(check.IsKeyboardFocused, DescribeFocus());

        Assert.False(check.IsChecked);
        Assert.Empty(model.WatchSelection.Model.State.Rows);
        foreach (var selected in new[] { true, false })
        {
            toggle.Toggle();
            await LayoutAsync(view);
            Assert.Equal(selected, check.IsChecked);
            Assert.Equal(selected, model.Model.State.Rows[0].IsSelected);
            Assert.Equal(selected, model.WatchSelection.Model.State.Rows.Any(section => section.Key == key));
            Assert.Equal(1, side.SelectedIndex);
            Assert.Same(item, grid.Items[0]);
            Assert.Same(row, RowAt(grid, 0));
            Assert.True(check.IsKeyboardFocused, DescribeFocus());
        }
    });

    [Fact]
    public Task AutomationToggleKeepsTheBoxUntickedWhenSelectionCannotBeEdited() => WithViewAsync(1200, async (view, model) =>
    {
        var check = Assert.Single(WatchListViewTests.Children<CheckBox>(RowAt(GridIn(view), 0)));
        var selection = model.WatchSelection.Model;
        selection.Replace(selection.State with { CanEdit = false });
        await LayoutAsync(view);

        Assert.Throws<System.Windows.Automation.ElementNotEnabledException>(AutomationToggleFor(check).Toggle);
        await LayoutAsync(view);

        Assert.False(check.IsChecked);
        Assert.False(model.Model.State.Rows[0].IsSelected);
        Assert.Empty(selection.State.Rows);
    });

    [Fact]
    public Task AutomationToggleKeepsTheBoxUntickedWhenTheSectionLimitRefusesIt() => WithViewAsync(1200, async (view, model) =>
    {
        var state = model.Model.State;
        var key = state.Rows[0].Row.Key;
        var selected = Enumerable.Range(1, PersistenceLimits.MaxSections)
            .Select(index => SearchQueries.Row(new(key.Year, key.SemesterCode, key.DetailSemesterCode,
                $"TEST{index}", key.Section, key.SubsubjectCode)))
            .ToImmutableArray();
        model.WatchSelection.ReplaceSelection(selected);
        model.Model.Replace(state with
        {
            Rows = state.Rows.AddRange(selected.Select(section => state.Rows[0] with { Row = section, IsSelected = true }))
        });
        await LayoutAsync(view);
        var check = Assert.Single(WatchListViewTests.Children<CheckBox>(RowAt(GridIn(view), 0)));

        AutomationToggleFor(check).Toggle();
        await LayoutAsync(view);

        Assert.False(check.IsChecked);
        Assert.False(model.Model.State.Rows[0].IsSelected);
        Assert.Equal("Ui.SelectionLimit", model.Model.State.IssueKey);
        Assert.Equal(PersistenceLimits.MaxSections, model.WatchSelection.Model.State.Rows.Length);
    });

    private static IToggleProvider AutomationToggleFor(CheckBox check) =>
        Assert.IsAssignableFrom<IToggleProvider>(UIElementAutomationPeer.CreatePeerForElement(check).GetPattern(PatternInterface.Toggle));

    [Theory]
    [InlineData(1200)]
    [InlineData(760)]
    public Task CheckboxClicksKeepDetailsAndUpdateTheWatchPanel(int width) => WithViewAsync(width, async (view, model) =>
    {
        var grid = GridIn(view);
        var row = RowAt(grid, 0);
        var key = model.Model.State.Rows[0].Row.Key;
        row.IsSelected = true;
        await ShellFixture.EventuallyAsync(() => model.Details.Model.State.Key is not null);
        await LayoutAsync(view);
        Assert.Equal(key, model.Details.Model.State.Key);
        var check = Assert.Single(WatchListViewTests.Children<CheckBox>(row));
        var side = Assert.IsType<TabControl>(view.FindName("SidePanel"));
        var compactPane = Assert.IsType<TabControl>(view.FindName("CompactPaneSelector"));
        Assert.Equal(0, side.SelectedIndex);

        var publications = 0;
        model.WatchSelection.Model.PropertyChanged += (_, _) => publications++;
        ClickCheckBox(check);
        await LayoutAsync(view);
        Assert.Equal(1, publications);
        Assert.True(RowAt(grid, 0).IsSelected);
        Assert.Equal(key, model.Details.Model.State.Key);
        Assert.Equal(key, Assert.Single(model.WatchSelection.Model.State.Rows).Key);

        if (width < 900)
        {
            Assert.Equal(0, compactPane.SelectedIndex);
            Assert.Equal(0, side.SelectedIndex);
            Assert.True(grid.IsVisible);
            Click(Assert.IsType<Button>(view.FindName("CompactWatchButton")));
            await LayoutAsync(view);
            Assert.Equal(1, compactPane.SelectedIndex);
            Assert.False(grid.IsVisible);
        }
        Assert.Equal(1, side.SelectedIndex);
        Assert.Contains(WatchListViewTests.Children<ListBox>(side),
            list => list.IsVisible && list.Items.OfType<CourseSearchRow>().Any(section => section.Key == key));

        if (width < 900)
        {
            compactPane.SelectedIndex = 0;
            await LayoutAsync(view);
        }
        ClickCheckBox(Assert.Single(WatchListViewTests.Children<CheckBox>(RowAt(grid, 0))));
        await LayoutAsync(view);
        Assert.False(model.Model.State.Rows[0].IsSelected);
        Assert.Empty(model.WatchSelection.Model.State.Rows);
        Assert.False(Assert.Single(WatchListViewTests.Children<CheckBox>(RowAt(grid, 0))).IsChecked);
        Assert.True(RowAt(grid, 0).IsSelected);
        Assert.Equal(key, model.Details.Model.State.Key);
    });

    [Fact]
    public Task SameKeysUpdateAllCellsAndKeepFocusThroughALanguageSwitch() => WithViewAsync(1200, async (view, model) =>
    {
        var grid = GridIn(view);
        var key = model.Model.State.Rows[0].Row.Key;
        ClickCheckBox(Assert.Single(WatchListViewTests.Children<CheckBox>(RowAt(grid, 0))));
        await LayoutAsync(view);
        var row = RowAt(grid, 0);
        var check = Assert.Single(WatchListViewTests.Children<CheckBox>(row));
        Keyboard.Focus(check);
        Assert.True(check.IsKeyboardFocused, DescribeFocus());

        var state = model.Model.State;
        var latest = new CourseSearchRow(key, "Updated name", "Updated instructor", "Updated department",
            "Updated schedule", 17, 120, 27, "수강신청인원/정원(재학생)", SearchQueries.Now)
            { Classification = "[학사] [전선]", Credits = 3 };
        model.Model.Replace(state with { Rows = state.Rows.SetItem(0, state.Rows[0] with { Row = latest }) });
        await LayoutAsync(view);

        var updatedRow = RowAt(grid, 0);
        Assert.Contains((string)view.FindResource("Ui.Enrollment"), RowText(updatedRow));
        foreach (var expected in new[] { "[학사] [전선]", "Updated name", "Updated instructor", "Updated department",
            key.CourseCode, $"({key.Section})", $"({latest.QuotaLabel})", "17 / 120", "27", "3", "103", "Updated schedule" })
            Assert.Contains(expected, RowText(updatedRow));

        var english = (string)view.FindResource("Ui.Enrollment");
        view.Resources.MergedDictionaries.Add(new()
        {
            Source = new("/SnuWatcher.Windows.Tests;component/Resources/Strings.ko.xaml", UriKind.Relative)
        });
        await LayoutAsync(view);
        var korean = (string)view.FindResource("Ui.Enrollment");
        Assert.NotEqual(english, korean);
        Assert.Contains(korean, RowText(RowAt(grid, 0)));
        Assert.DoesNotContain(english, RowText(RowAt(grid, 0)));
        Assert.True(Assert.Single(WatchListViewTests.Children<CheckBox>(RowAt(grid, 0))).IsChecked);
        Assert.Equal(key, Assert.Single(model.WatchSelection.Model.State.Rows).Key);
        Assert.Multiple(
            () => Assert.Same(row, RowAt(grid, 0)),
            () => Assert.True(check.IsKeyboardFocused, DescribeFocus()));
    });

    [Fact]
    public Task PagingAndSearchingReplaceTheRowsAndClearThePreviousSelection() => WithViewAsync(1200, async (view, model) =>
    {
        var grid = GridIn(view);
        var firstItem = grid.Items[0];
        var first = RowAt(grid, 0);
        first.IsSelected = true;
        await LayoutAsync(view);
        ClickCheckBox(Assert.Single(WatchListViewTests.Children<CheckBox>(first)));
        await LayoutAsync(view);
        Assert.Single(model.WatchSelection.Model.State.Rows);

        Click(Assert.IsType<Button>(view.FindName("NextPageButton")));
        await model.PageCommand.LatestExecution;
        await LayoutAsync(view);
        Assert.Equal(2, model.Model.State.CurrentPage);
        Assert.Equal(-1, grid.SelectedIndex);
        Assert.Null(model.Details.Model.State.Key);
        Assert.Empty(model.WatchSelection.Model.State.Rows);
        Assert.NotSame(firstItem, grid.Items[0]);
        var pageTwoItem = grid.Items[0];
        var pageTwoRow = RowAt(grid, 0);
        Assert.False(Assert.Single(WatchListViewTests.Children<CheckBox>(pageTwoRow)).IsChecked);
        pageTwoRow.IsSelected = true;
        await ShellFixture.EventuallyAsync(() => model.Details.Model.State.Key is not null);
        await LayoutAsync(view);
        Assert.True(pageTwoRow.IsSelected);
        Assert.Equal(model.Model.State.Rows[0].Row.Key, model.Details.Model.State.Key);

        ClickCheckBox(Assert.Single(WatchListViewTests.Children<CheckBox>(pageTwoRow)));
        await model.SearchCommand.ExecuteAsync();
        await LayoutAsync(view);
        Assert.Equal(1, model.Model.State.CurrentPage);
        Assert.NotSame(pageTwoItem, grid.Items[0]);
        Assert.Equal(-1, grid.SelectedIndex);
        Assert.Null(model.Details.Model.State.Key);
        Assert.Empty(model.WatchSelection.Model.State.Rows);
        Assert.False(Assert.Single(WatchListViewTests.Children<CheckBox>(RowAt(grid, 0))).IsChecked);
    });

    [Fact]
    public Task ReorderingTheSameKeysRebuildsItemsAndReselectsByKey() => WithViewAsync(1200, async (view, model) =>
    {
        var grid = GridIn(view);
        var state = model.Model.State;
        var key = state.Rows[0].Row.Key;
        var firstItem = grid.Items[0];
        RowAt(grid, 0).IsSelected = true;
        await ShellFixture.EventuallyAsync(() => model.Details.Model.State.Key == key);

        model.Model.Replace(state with { Rows = [state.Rows[1], state.Rows[0]] });
        await LayoutAsync(view);

        Assert.NotSame(firstItem, grid.Items[1]);
        Assert.Equal(1, grid.SelectedIndex);
        Assert.True(RowAt(grid, 1).IsSelected);
        Assert.Equal(key, model.Details.Model.State.Key);
    });

    private static DataGrid GridIn(FindCoursesView view) => Assert.IsType<DataGrid>(view.FindName("ResultsGrid"));

    private static DataGridRow RowAt(DataGrid grid, int index) =>
        Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(index));

    private static string[] RowText(DataGridRow row) =>
        WatchListViewTests.Children<TextBlock>(row).Where(text => text.IsVisible).Select(text => text.Text).ToArray();

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void ClickCheckBox(CheckBox check) =>
        typeof(ToggleButton).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(check, null);

    private static async Task WithViewAsync(int width, Func<FindCoursesView, CourseSearchViewModel, Task> exercise)
    {
        var dispatcher = await WatchListViewTests.GetDispatcherAsync();
        await dispatcher.InvokeAsync(() => ExerciseAsync(width, exercise)).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task ExerciseAsync(int width, Func<FindCoursesView, CourseSearchViewModel, Task> exercise)
    {
        var queries = new SearchQueries
        {
            SearchHandler = (query, _) =>
            {
                var first = SearchQueries.Result(query).Data!.Rows.Single();
                if (query.Page == 2)
                    first = SearchQueries.Row(new(query.Year, first.Key.SemesterCode, first.Key.DetailSemesterCode,
                        first.Key.CourseCode, "014", first.Key.SubsubjectCode));
                return Task.FromResult(new SourceRead<CourseSearchData>(SourceReadStatus.Complete,
                    new(query, [first, SearchQueries.Row(new(query.Year, first.Key.SemesterCode,
                        first.Key.DetailSemesterCode, first.Key.CourseCode, "013", first.Key.SubsubjectCode))], pagesFetched: 1, totalCount: 4, lastPage: 2),
                    [], SearchQueries.Now));
            }
        };
        await using var model = new CourseSearchViewModel(queries, new SearchWatches(),
            new WpfUiDispatcher(Dispatcher.CurrentDispatcher), new SearchClock());
        var view = new FindCoursesView { DataContext = model };
        var window = new Window
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = SystemParameters.VirtualScreenLeft - 1400,
            Top = SystemParameters.VirtualScreenTop - 900,
            Width = width,
            Height = 720,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.ToolWindow,
            Content = view
        };

        try
        {
            window.Show();
            model.SelectedYear = 2026;
            await model.LoadCatalogCommand.ExecuteAsync();
            model.SelectedTerm = Assert.Single(model.Model.State.Terms);
            model.CourseCode = "F32.102";
            await model.SearchCommand.ExecuteAsync();
            await LayoutAsync(view);

            await exercise(view, model);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task LayoutAsync(FrameworkElement view)
    {
        await view.Dispatcher.InvokeAsync(view.UpdateLayout, DispatcherPriority.ContextIdle);
    }

    private static void SendSpace(UIElement target, PresentationSource source, RoutedEvent routedEvent) =>
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
        {
            RoutedEvent = routedEvent,
            Source = target
        });

    private static string DescribeFocus() => Keyboard.FocusedElement switch
    {
        FrameworkElement element => $"{element.GetType().FullName}, Name='{element.Name}'",
        { } element => $"{element.GetType().FullName}, no FrameworkElement name",
        null => "<null>"
    };
}
