using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Alerts;
using SnuWatcher.Windows.Presentation.Navigation;
using SnuWatcher.Windows.Tests.Presentation.Watches;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;
using Xunit.Abstractions;

namespace SnuWatcher.Windows.Tests.Presentation.Alerts;

[Collection(WpfResourceCollection.Name)]
public sealed class AlertsViewTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlertActionKeepsTheSelectedRowAndKeyboardFocus(bool openRegistration)
    {
        var dispatcher = await WatchListViewTests.GetDispatcherAsync();
        await dispatcher.InvokeAsync(() => ExerciseAsync(openRegistration)).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private async Task ExerciseAsync(bool openRegistration)
    {
        var actions = new RecordingActions();
        var reader = new HistoryReader();
        await using var model = new AlertHistoryViewModel(reader, new WpfUiDispatcher(Dispatcher.CurrentDispatcher),
            TimeProvider.System, actions: actions);
        var view = new AlertsView { DataContext = model };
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
            await model.LoadCommand.ExecuteAsync();
            await LayoutAsync(view);
            var grid = Assert.IsType<DataGrid>(view.FindName("HistoryRows"));
            var item = Assert.IsType<AlertHistoryRow>(Assert.Single(grid.Items));
            grid.SelectedItem = item;
            var command = openRegistration ? model.OpenRegistrationCommand : model.CopyIdentifierCommand;
            await WaitUntilAsync(view, () => command.CanExecute(null));
            grid.CurrentCell = new(item, grid.Columns[0]);
            grid.ScrollIntoView(item);
            await LayoutAsync(view);
            var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromItem(item));
            Assert.True(row.IsSelected);
            var cell = WatchListViewTests.Children<DataGridCell>(row).First(candidate => candidate.IsVisible);
            Keyboard.Focus(cell);
            Assert.True(row.IsKeyboardFocusWithin, DescribeFocus());
            var button = WatchListViewTests.Children<Button>(view).Single(candidate => ReferenceEquals(candidate.Command, command));
            Keyboard.Focus(button);
            Assert.True(button.IsKeyboardFocused, DescribeFocus());

            var disabledDuringAction = false;
            button.IsEnabledChanged += (_, args) => disabledDuringAction |= args.NewValue is false;
            var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(button));
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = button });
            var mouse = Mouse.LeftButton;
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                { RoutedEvent = Keyboard.PreviewKeyUpEvent, Source = button });
            await command.LatestExecution;
            await LayoutAsync(view);
            Assert.True(openRegistration ? actions.Opened == StudentDestination.Registration : actions.Copied == AlertFixture.Key,
                $"The fake alert action was not called. Mouse.LeftButton before KeyUp={mouse}.");
            var updatedRow = grid.ItemContainerGenerator.ContainerFromIndex(0) as DataGridRow;
            var result = $"Action={button.Content}, row exists={updatedRow is not null}, selected={updatedRow?.IsSelected}, "
                + $"same container={ReferenceEquals(row, updatedRow)}, focus={DescribeFocus()}, same button={button.IsKeyboardFocused}, disabled during action={disabledDuringAction}, mouse={mouse}.";
            output.WriteLine(result);
            Assert.Multiple(
                () => Assert.Same(row, updatedRow),
                () => Assert.True(updatedRow?.IsSelected == true, result),
                () => Assert.True(button.IsKeyboardFocused, result));
        }
        finally
        {
            window.Close();
        }
    }

    private static Task LayoutAsync(FrameworkElement view) =>
        view.Dispatcher.InvokeAsync(view.UpdateLayout, DispatcherPriority.ContextIdle).Task;

    private static async Task WaitUntilAsync(FrameworkElement view, Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready())
            await Task.Delay(15, timeout.Token);
        await LayoutAsync(view);
    }

    private static string DescribeFocus() => Keyboard.FocusedElement is FrameworkElement element
        ? $"{element.GetType().FullName}, Name='{element.Name}', Content='{(element as ContentControl)?.Content}'"
        : Keyboard.FocusedElement?.GetType().FullName ?? "<null>";
}
