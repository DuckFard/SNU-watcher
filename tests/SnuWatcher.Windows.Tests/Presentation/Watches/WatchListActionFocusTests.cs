using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Presentation.Watches;
using SnuWatcher.Windows.Tests.Presentation.Shell;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

public sealed partial class WatchListViewTests
{
    [Theory]
    [InlineData(800, true, false)]
    [InlineData(800, false, false)]
    [InlineData(800, true, true)]
    [InlineData(800, false, true)]
    [InlineData(1100, true, false)]
    [InlineData(1100, false, false)]
    [InlineData(1100, true, true)]
    [InlineData(1100, false, true)]
    [InlineData(800, true, false, "list")]
    [InlineData(800, false, false, "scroll")]
    [InlineData(800, true, false, "tab")]
    [InlineData(1100, false, false, "click")]
    [InlineData(1100, true, false, "return")]
    public Task WatchActionKeepsFocus(double width, bool pause, bool fail, string? input = null) =>
        WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1, status: pause ? WatchStatus.Active : WatchStatus.Paused);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        view.ShowDetails();
        var window = FocusTestWindow(view, width);
        Button? outside = null;
        if (input == "tab")
        {
            outside = new Button { Content = "Another page" };
            var host = new Grid();
            host.RowDefinitions.Add(new());
            host.RowDefinitions.Add(new() { Height = GridLength.Auto });
            window.Content = host;
            KeyboardNavigation.SetTabNavigation(view, KeyboardNavigationMode.Once);
            Grid.SetRow(outside, 1);
            host.Children.Add(view);
            host.Children.Add(outside);
        }
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Change = async (edit, token) =>
        {
            await release.Task.WaitAsync(token);
            return fail ? throw new IOException("Scripted write failure.") : fixture.Apply(edit);
        };
        try
        {
            window.Show();
            await FlushFocusAsync(window);
            var button = (Button)view.FindName(pause ? "PauseWatchButton" : "ResumeWatchButton");
            var partner = (Button)view.FindName(pause ? "ResumeWatchButton" : "PauseWatchButton");
            var command = Assert.IsType<UiAsyncCommand>(button.Command);
            Assert.True(button.Focus());
            PressActionKey(button, Key.Space);
            await ShellFixture.EventuallyAsync(() => !fixture.Changes.IsEmpty);
            await FlushFocusAsync(window);
            Assert.False(button.IsEnabled);
            var scroller = Assert.IsType<ScrollViewer>(view.FindName("DetailsScroll"));
            Assert.Same(scroller, Keyboard.FocusedElement);
            Assert.True(model.State.IsMutating);
            var expected = await MoveDuringActionAsync(input, window, scroller,
                (Button)view.FindName("ListNavigation")) ?? (fail ? button : partner);
            if (outside is not null) Assert.Same(outside, expected);
            var offset = scroller.VerticalOffset;

            release.SetResult();
            await command.LatestExecution;
            await FlushFocusAsync(window);
            Assert.Single(fixture.Changes);
            Assert.True(expected.IsEnabled);
            Assert.True(expected.IsKeyboardFocused,
                $"Expected {expected}, final focus={Keyboard.FocusedElement}.");
            if (input == "scroll") Assert.Equal(Math.Min(offset, scroller.ScrollableHeight), scroller.VerticalOffset);
        }
        finally { release.TrySetResult(); window.Close(); }
    });

    [Theory]
    [InlineData(1100, nameof(WatchListViewModel.RenameCommand))]
    [InlineData(800, nameof(WatchListViewModel.SaveExpiryCommand))]
    [InlineData(1100, nameof(WatchListViewModel.RefreshSelectedMemberCommand))]
    public Task OtherWatchActionsReturnFocus(double width, string commandName) => WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        view.ShowDetails();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Change = async (edit, token) => { await release.Task.WaitAsync(token); return fixture.Apply(edit); };
        fixture.Refresh = async (_, token) => { await release.Task.WaitAsync(token); throw new IOException("Scripted refresh failure."); };
        var window = FocusTestWindow(view, width);
        try
        {
            window.Show();
            await FlushFocusAsync(window);
            var command = (UiAsyncCommand)typeof(WatchListViewModel).GetProperty(commandName)!.GetValue(model)!;
            var button = Children<Button>(view).Single(candidate => ReferenceEquals(candidate.Command, command));
            Assert.True(button.Focus());
            PressActionKey(button, Key.Space);
            await ShellFixture.EventuallyAsync(() => !fixture.Changes.IsEmpty || !fixture.Refreshes.IsEmpty);
            await FlushFocusAsync(window);
            Assert.False(button.IsEnabled);
            Assert.Same(view.FindName("DetailsScroll"), Keyboard.FocusedElement);
            release.SetResult();
            await command.LatestExecution;
            await FlushFocusAsync(window);
            Assert.True(button.IsEnabled);
            Assert.True(button.IsKeyboardFocused, $"After {commandName}, focus was {Keyboard.FocusedElement}.");
        }
        finally { release.TrySetResult(); window.Close(); }
    });

    private static async Task<UIElement?> MoveDuringActionAsync(string? input, Window window, ScrollViewer scroller, Button list)
    {
        switch (input)
        {
            case "list":
                Assert.True(list.Focus());
                PressActionKey(list, Key.Space);
                Assert.False(scroller.IsVisible);
                return list;
            case "scroll":
                var offset = scroller.VerticalOffset;
                PressActionKey(scroller, Key.PageDown);
                await FlushFocusAsync(window);
                Assert.True(scroller.VerticalOffset > offset);
                return scroller;
            case "tab":
                PressActionKey(scroller, Key.Tab);
                Assert.False(scroller.IsKeyboardFocused);
                return Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
            case "return":
                Assert.True(scroller.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                Assert.False(scroller.IsKeyboardFocused);
                Assert.True(scroller.Focus());
                return scroller;
            case "click":
                // A click on blank scroll content does not have to move the keyboard focus.
                scroller.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent, Source = scroller });
                return scroller;
            default:
                return null;
        }
    }

    private static void PressActionKey(UIElement element, Key key)
    {
        var source = Assert.IsAssignableFrom<PresentationSource>(PresentationSource.FromVisual(element));
        foreach (var routed in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.PreviewKeyUpEvent })
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                { RoutedEvent = routed, Source = element });
    }

    private static Task FlushFocusAsync(Window window) =>
        window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle).Task;
}
