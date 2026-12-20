using SnuWatcher.Application.Sources;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Search;
using SnuWatcher.Windows.Tests.Presentation.Watches;
using System.Windows;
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
    public async Task TickingASectionWithSpaceKeepsTheSelectedRowAndKeyboardFocus()
    {
        var dispatcher = await WatchListViewTests.GetDispatcherAsync();
        await dispatcher.InvokeAsync(ExerciseAsync).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private async Task ExerciseAsync()
    {
        var queries = new SearchQueries
        {
            SearchHandler = (query, _) =>
            {
                var first = SearchQueries.Result(query).Data!.Rows.Single();
                return Task.FromResult(new SourceRead<CourseSearchData>(SourceReadStatus.Complete,
                    new(query, [first, SearchQueries.Row(new(query.Year, first.Key.SemesterCode,
                        first.Key.DetailSemesterCode, first.Key.CourseCode, "013", first.Key.SubsubjectCode))], pagesFetched: 1, totalCount: 2),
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
            Width = 1200,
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

            var grid = Assert.IsType<DataGrid>(view.FindName("ResultsGrid"));
            Assert.Equal(2, grid.Items.Count);
            var item = Assert.IsType<CourseSearchItem>(grid.Items[0]);
            var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(item));
            row.IsSelected = true;
            await LayoutAsync(view);
            var check = Assert.Single(WatchListViewTests.Children<CheckBox>(row));
            Assert.False(item.IsSelected);
            Assert.Empty(model.WatchSelection.Model.State.Rows);
            Keyboard.Focus(check);
            Assert.True(check.IsKeyboardFocused,
                $"Initial keyboard focus expected on the section checkbox. Actual: {DescribeFocus()}.");
            output.WriteLine($"Initial keyboard focus: {DescribeFocus()}, IsKeyboardFocused={check.IsKeyboardFocused}.");

            var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(check));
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

            var updatedRow = grid.ItemContainerGenerator.ContainerFromItem(updatedItem) as DataGridRow;
            var sameRow = ReferenceEquals(row, updatedRow);
            var rowResult = $"Row: exists={updatedRow is not null}, IsSelected={updatedRow?.IsSelected}, same instance={sameRow}.";
            var focusResult = $"Focus: {DescribeFocus()}, inside result row={updatedRow?.IsKeyboardFocusWithin == true}.";
            output.WriteLine(rowResult);
            output.WriteLine(focusResult);
            Assert.Multiple(
                () => Assert.True(updatedRow is { IsSelected: true } && sameRow, rowResult),
                () => Assert.True(updatedRow?.IsKeyboardFocusWithin == true, focusResult));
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
