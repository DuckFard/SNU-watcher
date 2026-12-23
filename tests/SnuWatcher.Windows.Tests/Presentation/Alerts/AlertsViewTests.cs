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
using System.Windows.Threading;
using SnuWatcher.Windows.Tests.Presentation.Common;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Alerts;

[Collection(WpfResourceCollection.Name)]
public sealed class AlertsViewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshEnterWorksAfterReleaseInAnotherWindow(bool openRegistration)
    {
        var dispatcher = await WatchListViewTests.GetDispatcherAsync();
        await dispatcher.InvokeAsync(async () =>
        {
            var actions = new GatedActions(false);
            actions.Release.SetResult();
            await using var model = new AlertHistoryViewModel(new HistoryReader(), new WpfUiDispatcher(dispatcher),
                TimeProvider.System, actions: actions);
            var view = new AlertsView { DataContext = model };
            var window = CreateWindow(view, 1200);
            try
            {
                window.Show();
                await model.LoadCommand.ExecuteAsync();
                Assert.True(await model.SelectEventAsync(AlertFixture.Id(1)));
                await LayoutAsync(view);

                var command = openRegistration ? model.OpenRegistrationCommand : model.RecipientFirstCommand;
                var button = WatchListViewTests.Children<Button>(view).Single(candidate => ReferenceEquals(candidate.Command, command));
                HeldKeyInput.NativeEnterUp(window);
                Assert.True(button.Focus());
                var before = command.LatestExecution;
                HeldKeyInput.NativeEnterDown(window);
                var first = command.LatestExecution;
                Assert.NotSame(before, first);
                Assert.Equal(UiCommandOutcome.Completed, await first);
                await LayoutAsync(view);

                HeldKeyInput.ReleaseEnterInNativeWindow(window);
                Assert.True(button.Focus());
                bool? wpfRepeat = null;
                button.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, args) =>
                {
                    if (args.Key == Key.Enter) wpfRepeat = args.IsRepeat;
                }), true);

                HeldKeyInput.NativeEnterDown(window);
                Assert.True(wpfRepeat);
                Assert.NotSame(first, command.LatestExecution);
                Assert.Equal(UiCommandOutcome.Completed, await command.LatestExecution);
                Assert.Equal(openRegistration ? 2 : 0, actions.Calls);
            }
            finally
            {
                HeldKeyInput.NativeEnterUp(window);
                window.Close();
            }
        }).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(1200)]
    [InlineData(730)]
    public async Task HeldEnterOpensRegistrationOnlyOnce(double width)
    {
        var dispatcher = await WatchListViewTests.GetDispatcherAsync();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            // Cancel the work on the shared dispatcher, then join it so a late window cannot affect the next case.
            await dispatcher.InvokeAsync(async () =>
            {
                var actions = new GatedActions(false);
                actions.Release.SetResult();
                await using var model = new AlertHistoryViewModel(new HistoryReader(), new WpfUiDispatcher(dispatcher),
                    TimeProvider.System, actions: actions);
                var view = new AlertsView { DataContext = model };
                var window = CreateWindow(view, width);
                try
                {
                    window.Show();
                    await model.LoadCommand.ExecuteAsync(token).WaitAsync(token);
                    Assert.True(await model.SelectEventAsync(AlertFixture.Id(1), token));
                    view.ShowDetails();
                    await LayoutAsync(view, token);
                    var command = model.OpenRegistrationCommand;
                    var button = WatchListViewTests.Children<Button>(view).Single(candidate => ReferenceEquals(candidate.Command, command));
                    Assert.True(button.Focus());
                    HeldKeyInput.NativeEnterUp(window);
                    HeldKeyInput.NativeEnterDown(button);
                    await actions.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(UiCommandOutcome.Completed, await command.LatestExecution.WaitAsync(token));
                    await LayoutAsync(view, token);
                    Assert.Equal(StudentDestination.Registration, actions.Opened);
                    Assert.Equal(1, actions.Calls);
                    Assert.Same(button, Keyboard.FocusedElement);

                    var beforeRepeat = command.LatestExecution;
                    HeldKeyInput.NativeEnterDown(button, repeat: true);
                    var afterRepeat = command.LatestExecution;
                    await afterRepeat.WaitAsync(token);
                    await LayoutAsync(view, token);
                    Assert.Equal(1, actions.Calls);
                    Assert.Same(beforeRepeat, afterRepeat);

                    HeldKeyInput.NativeEnterUp(window);
                    HeldKeyInput.NativeEnterDown(button);
                    Assert.Equal(UiCommandOutcome.Completed, await command.LatestExecution.WaitAsync(token));
                    Assert.Equal(2, actions.Calls);
                }
                finally
                {
                    try { HeldKeyInput.NativeEnterUp(window); }
                    finally { window.Close(); }
                }
            }, DispatcherPriority.Normal, token).Task.Unwrap();
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            throw new TimeoutException("The held Enter test exceeded its 15-second deadline.", error);
        }
    }

    [Theory]
    [InlineData("recipient", false)]
    [InlineData("attempt", false)]
    [InlineData("history", true)]
    public async Task OnlyHistoryPagingAcceptsRepeatedEnter(string pager, bool acceptsRepeat)
    {
        var dispatcher = await WatchListViewTests.GetDispatcherAsync();
        await dispatcher.InvokeAsync(async () =>
        {
            await using var model = new AlertHistoryViewModel(new HistoryReader(), new WpfUiDispatcher(dispatcher),
                TimeProvider.System);
            var view = new AlertsView { DataContext = model };
            var window = CreateWindow(view, 1200);
            try
            {
                window.Show();
                await model.LoadCommand.ExecuteAsync();
                Assert.True(await model.SelectEventAsync(AlertFixture.Id(1)));
                await LayoutAsync(view);
                var command = pager switch
                {
                    "recipient" => model.RecipientFirstCommand,
                    "attempt" => model.AttemptFirstCommand,
                    _ => model.LatestCommand
                };
                var button = WatchListViewTests.Children<Button>(view).Single(candidate => ReferenceEquals(candidate.Command, command));
                Assert.True(button.Focus());
                HeldKeyInput.NativeEnterUp(window);
                HeldKeyInput.NativeEnterDown(button);
                var first = command.LatestExecution;
                Assert.Equal(UiCommandOutcome.Completed, await first);
                await LayoutAsync(view);

                Assert.True(button.Focus());
                HeldKeyInput.NativeEnterDown(button, repeat: true);
                Assert.Equal(acceptsRepeat, !ReferenceEquals(first, command.LatestExecution));
                Assert.Equal(UiCommandOutcome.Completed, await command.LatestExecution);
            }
            finally
            {
                HeldKeyInput.NativeEnterUp(window);
                window.Close();
            }
        }).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }


    [Theory]
    [InlineData(true, 1200, false)]
    [InlineData(false, 1200, false)]
    [InlineData(true, 730, false)]
    [InlineData(false, 730, false)]
    [InlineData(true, 1200, true)]
    [InlineData(true, 730, true)]
    [InlineData(false, 1200, true)]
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
            Assert.True(await model.SelectEventAsync(item.EventId));
            var command = openRegistration ? model.OpenRegistrationCommand : model.CopyIdentifierCommand;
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
            HeldKeyInput.Press(button, Key.Enter);
            await actions.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await LayoutAsync(view);
            var scroller = Assert.IsType<ScrollViewer>(Keyboard.FocusedElement);
            Assert.False(button.IsEnabled);
            HeldKeyInput.Press(scroller, Key.Enter);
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
                Assert.Same(scroller, FocusManager.GetFocusedElement(FocusManager.GetFocusScope(button)));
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

    private static Task LayoutAsync(FrameworkElement view, CancellationToken token = default) =>
        view.Dispatcher.InvokeAsync(view.UpdateLayout, DispatcherPriority.ContextIdle, token).Task;
}
