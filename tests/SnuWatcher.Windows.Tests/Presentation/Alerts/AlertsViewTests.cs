using SnuWatcher.Core;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Alerts;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Presentation.Navigation;
using SnuWatcher.Windows.Tests.Presentation.Watches;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Alerts;

[Collection(WpfResourceCollection.Name)]
public sealed class AlertsViewTests
{
    [Theory]
    [InlineData(true, 1200, false)]
    [InlineData(false, 1200, false)]
    [InlineData(true, 730, false)]
    [InlineData(false, 730, false)]
    [InlineData(true, 1200, true)]
    [InlineData(false, 730, true)]
    [InlineData(true, 1200, false, true)]
    public async Task AlertActionKeepsTheSelectedRowAndKeyboardFocus(bool openRegistration, double width, bool failure, bool inactive = false)
    {
        var dispatcher = await WatchListViewTests.GetDispatcherAsync();
        await dispatcher.InvokeAsync(() => ExerciseAsync(openRegistration, width, failure, inactive)).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static async Task ExerciseAsync(bool openRegistration, double width, bool failure, bool inactive)
    {
        var actions = new GatedActions(failure);
        await using var model = new AlertHistoryViewModel(new HistoryReader(), new WpfUiDispatcher(Dispatcher.CurrentDispatcher),
            TimeProvider.System, actions: actions);
        var view = new AlertsView { DataContext = model };
        var window = CreateWindow(view, width);
        Window? otherWindow = null;
        try
        {
            window.Show();
            await model.LoadCommand.ExecuteAsync();
            await LayoutAsync(view);
            var grid = Assert.IsType<DataGrid>(view.FindName("HistoryRows"));
            var item = Assert.IsType<AlertHistoryRow>(Assert.Single(grid.Items));
            grid.SelectedItem = item;
            var command = openRegistration ? model.OpenRegistrationCommand : model.CopyIdentifierCommand;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!command.CanExecute(null)) await Task.Delay(15, timeout.Token);
            grid.CurrentCell = new(item, grid.Columns[0]);
            grid.ScrollIntoView(item);
            await LayoutAsync(view);
            var row = grid.ItemContainerGenerator.ContainerFromItem(item) as DataGridRow;
            if (width >= 780)
            {
                Assert.True(row?.IsSelected);
                var cell = WatchListViewTests.Children<DataGridCell>(row!).First(candidate => candidate.IsVisible);
                Keyboard.Focus(cell);
                Assert.True(row!.IsKeyboardFocusWithin);
            }
            else view.ShowDetails();
            await LayoutAsync(view);

            var button = WatchListViewTests.Children<Button>(view).Single(candidate => ReferenceEquals(candidate.Command, command));
            Assert.True(button.Focus());
            PressSpace(button);
            await actions.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await LayoutAsync(view);
            var scroller = Assert.IsType<ScrollViewer>(Keyboard.FocusedElement);
            Assert.False(button.IsEnabled);
            PressSpace(scroller);
            Assert.Equal(UiCommandOutcome.Busy, await command.ExecuteAsync());

            var activations = 0;
            if (inactive)
            {
                var otherButton = new Button { Content = "Other window" };
                otherWindow = CreateWindow(otherButton, 250);
                otherWindow.Show();
                await LayoutAsync(otherWindow);
                Assert.True(otherButton.Focus());
                Assert.False(window.IsActive);
                Keyboard.ClearFocus();
                Assert.Null(Keyboard.FocusedElement);
                Assert.Same(scroller, FocusManager.GetFocusedElement(FocusManager.GetFocusScope(button)));
                window.Activated += (_, _) => activations++;
            }

            actions.Release.TrySetResult();
            Assert.Equal(failure ? UiCommandOutcome.Failed : UiCommandOutcome.Completed, await command.LatestExecution);
            await LayoutAsync(view);
            Assert.True(openRegistration ? actions.Opened == StudentDestination.Registration : actions.Copied == AlertFixture.Key);
            Assert.Equal(1, actions.Calls);
            Assert.Same(item, grid.SelectedItem);
            if (width >= 780)
            {
                var updatedRow = grid.ItemContainerGenerator.ContainerFromIndex(0) as DataGridRow;
                if (!failure) Assert.Same(row, updatedRow);
                Assert.True(updatedRow?.IsSelected);
            }
            if (inactive)
            {
                Assert.False(window.IsActive);
                Assert.Equal(0, activations);
                Assert.Null(Keyboard.FocusedElement);
                Assert.Same(button, FocusManager.GetFocusedElement(FocusManager.GetFocusScope(button)));
            }
            else Assert.True(button.IsKeyboardFocused, $"After {button.Content}, focus was {Keyboard.FocusedElement}.");
        }
        finally
        {
            actions.Release.TrySetResult();
            otherWindow?.Close();
            window.Close();
        }
    }

    private static Window CreateWindow(UIElement content, double width) => new()
    {
        Left = SystemParameters.VirtualScreenLeft - 1400,
        Top = SystemParameters.VirtualScreenTop - 900,
        Width = width,
        Height = 720,
        ShowInTaskbar = false,
        ShowActivated = false,
        WindowStyle = WindowStyle.ToolWindow,
        Content = content
    };

    private static void PressSpace(UIElement element)
    {
        var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(element));
        foreach (var routed in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.PreviewKeyUpEvent })
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                { RoutedEvent = routed, Source = element });
    }

    private sealed class GatedActions(bool failure) : IStudentActions
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls { get; private set; }
        internal StudentDestination? Opened { get; private set; }
        internal SectionKey? Copied { get; private set; }

        public Task OpenDestinationAsync(StudentDestination destination, CancellationToken token)
        {
            Opened = destination;
            return CompleteAsync(token);
        }

        public Task CopySectionIdentifierAsync(SectionKey key, CancellationToken token)
        {
            Copied = key;
            return CompleteAsync(token);
        }

        private async Task CompleteAsync(CancellationToken token)
        {
            Calls++;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            if (failure) throw new IOException("Scripted action failure.");
        }
    }

    private static Task LayoutAsync(FrameworkElement view) =>
        view.Dispatcher.InvokeAsync(view.UpdateLayout, DispatcherPriority.ContextIdle).Task;
}
