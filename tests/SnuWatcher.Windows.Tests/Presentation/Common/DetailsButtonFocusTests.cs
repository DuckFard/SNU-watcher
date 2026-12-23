using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Tests.Presentation.Watches;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Common;

[Collection(WpfResourceCollection.Name)]
public sealed class DetailsButtonFocusTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReturnsToTheActionAfterNativeActivation(bool clickAnotherControl) => WithActionAsync(async test =>
    {
        await test.StartAsync();
        var otherButton = new Button { Content = "Other window" };
        var other = OffscreenWindow(otherButton);
        try
        {
            other.Show();
            await FlushAsync(other);
            Assert.True(otherButton.Focus());
            Assert.False(test.Window.IsActive);

            await test.FinishAsync();
            Assert.False(test.Window.IsActive);
            Assert.Same(otherButton, Keyboard.FocusedElement);

            SetActiveWindow(new WindowInteropHelper(test.Window).Handle);
            Assert.True(test.Window.IsActive);
            if (clickAnotherControl)
            {
                test.Outside.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent });
                Assert.True(test.Outside.Focus());
            }
            await FlushAsync(test.Window);
            Assert.Same(clickAnotherControl ? test.Outside : test.Button, Keyboard.FocusedElement);
        }
        finally { other.Close(); }
    });

    [Fact]
    public Task WheelOverTheSiblingCancelsRecovery() => WithActionAsync(async test =>
    {
        await test.StartAsync();
        test.Outside.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
            { RoutedEvent = Mouse.PreviewMouseWheelEvent });
        Assert.Same(test.Scroller, Keyboard.FocusedElement);
        await test.FinishAsync();
        Assert.Same(test.Scroller, Keyboard.FocusedElement);
    });

    [Fact]
    public Task ClickingTheDisabledButtonAgainKeepsRecovery() => WithActionAsync(async test =>
    {
        await test.StartAsync();
        var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(test.Button));
        var root = Assert.IsAssignableFrom<UIElement>(source.RootVisual);
        var center = test.Button.TranslatePoint(new(test.Button.ActualWidth / 2, test.Button.ActualHeight / 2), root);
        var device = Mouse.PrimaryDevice;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var inputSource = typeof(MouseDevice).GetField("_inputSource", fields)!;
        var lastPosition = typeof(MouseDevice).GetField("_lastPosition", fields)!;
        var savedSource = inputSource.GetValue(device);
        var savedPosition = lastPosition.GetValue(device);
        try
        {
            // Seed WPF's mouse coordinates without moving the host's physical pointer.
            inputSource.SetValue(device, source);
            lastPosition.SetValue(device, source.CompositionTarget.TransformToDevice.Transform(center));
            var point = Mouse.GetPosition(test.Window);
            var hit = System.Windows.Media.VisualTreeHelper.HitTest(test.Window, point)?.VisualHit;
            Assert.True(ReferenceEquals(test.Button, hit) || hit is not null && test.Button.IsAncestorOf(hit),
                $"Button center was {center}, input point was {point}, visual hit was {hit}.");
            var enabledRoute = Assert.IsAssignableFrom<UIElement>(test.Window.InputHitTest(point));
            Assert.False(ReferenceEquals(test.Button, enabledRoute) || test.Button.IsAncestorOf(enabledRoute));
            enabledRoute.RaiseEvent(new MouseButtonEventArgs(device, 0, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent });
        }
        finally
        {
            lastPosition.SetValue(device, savedPosition);
            inputSource.SetValue(device, savedSource);
        }
        Assert.Equal(UiCommandOutcome.Busy, await test.Command.ExecuteAsync());
        await test.FinishAsync();
        Assert.Equal(1, test.Calls);
        Assert.Same(test.Button, Keyboard.FocusedElement);
    });

    [Fact]
    public Task OldCompletionCannotConsumeASecondRecovery() => WithActionAsync(async test =>
    {
        var second = new HeldRun();
        var pressQueued = false;
        var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Runs.Enqueue(second);
        test.Command.CanExecuteChanged += (_, _) =>
        {
            if (pressQueued || test.Command.IsExecuting || !test.First.Release.Task.IsCompleted) return;
            pressQueued = true;
            test.Window.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                test.Press();
                pressed.SetResult();
            });
        };

        await test.StartAsync();
        var firstExecution = test.Command.LatestExecution;
        test.First.Release.SetResult();
        await pressed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UiCommandOutcome.Completed, await firstExecution);
        await second.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await FlushAsync(test.Window);
        Assert.Same(test.Scroller, Keyboard.FocusedElement);

        second.Release.SetResult();
        Assert.Equal(UiCommandOutcome.Completed, await test.Command.LatestExecution);
        await FlushAsync(test.Window);
        Assert.Equal(2, test.Calls);
        Assert.Same(test.Button, Keyboard.FocusedElement);
    });

    private static async Task WithActionAsync(Func<ActionWindow, Task> perform)
    {
        var ui = await WatchListViewTests.GetDispatcherAsync();
        await ui.InvokeAsync(async () =>
        {
            await using var test = new ActionWindow();
            test.Window.Show();
            await FlushAsync(test.Window);
            await perform(test);
        }).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class ActionWindow : IAsyncDisposable
    {
        internal Button Button { get; } = new() { Content = "Run" };
        internal Button Outside { get; } = new() { Content = "Other control" };
        internal ScrollViewer Scroller { get; }
        internal Window Window { get; }
        internal UiAsyncCommand Command { get; }
        internal DetailsButtonFocus Recovery { get; }
        internal Queue<HeldRun> Runs { get; } = new();
        internal HeldRun First { get; } = new();
        internal int Calls { get; private set; }

        internal ActionWindow()
        {
            Runs.Enqueue(First);
            Command = new(async token =>
            {
                var run = Runs.Dequeue();
                Calls++;
                run.Entered.SetResult();
                await run.Release.Task.WaitAsync(token);
            }, new WpfUiDispatcher(Dispatcher.CurrentDispatcher), _ => { });
            Button.Command = Command;
            Scroller = new ScrollViewer { Focusable = true, Content = Button };
            var panel = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(Outside, Dock.Left);
            panel.Children.Add(Outside);
            panel.Children.Add(Scroller);
            Window = OffscreenWindow(panel);
            Recovery = new(Scroller);
            Recovery.Watch(Button);
        }

        internal async Task StartAsync()
        {
            Press();
            await First.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await FlushAsync(Window);
            Assert.Same(Scroller, Keyboard.FocusedElement);
            Assert.False(Button.IsEnabled);
        }

        internal void Press()
        {
            Assert.True(Button.Focus());
            var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(Button));
            foreach (var routed in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.PreviewKeyUpEvent })
                InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                    { RoutedEvent = routed, Source = Button });
        }

        internal async Task FinishAsync()
        {
            First.Release.TrySetResult();
            Assert.Equal(UiCommandOutcome.Completed, await Command.LatestExecution);
            await FlushAsync(Window);
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            await Command.DisposeAsync();
        }
    }

    private sealed class HeldRun
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static Window OffscreenWindow(UIElement content) => new()
    {
        Left = SystemParameters.VirtualScreenLeft - 1400,
        Top = SystemParameters.VirtualScreenTop - 900,
        Width = 400,
        Height = 250,
        ShowInTaskbar = false,
        ShowActivated = false,
        WindowStyle = WindowStyle.ToolWindow,
        Content = content
    };

    private static Task FlushAsync(Window window) =>
        window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle).Task;

    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr window);
}
