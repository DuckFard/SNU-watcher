using System.Reflection;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Monitoring.Scheduling;
using SnuWatcher.Application.Presentation.Reads;
using SnuWatcher.Core;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Presentation.Watches;
using SnuWatcher.Windows.Tests.Presentation.Shell;
using SnuWatcher.Windows.Tests.Presentation.Common;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

public sealed partial class WatchListViewTests
{
    [Fact]
    public Task HeldEnterOnCompactRowOpensDetailsWithoutPausing() => WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        var grid = await LayoutAsync(view, width: 720);
        await model.SelectWatchAsync(watch.Subscription.Id);
        view.ShowList();
        var window = FocusTestWindow(new ContentControl { Name = "PageContent", Content = view }, 800);
        try
        {
            window.Show();
            await FlushFocusAsync(window);
            var cell = Children<DataGridCell>(RowAt(grid, 0)).Last();
            grid.CurrentCell = new DataGridCellInfo(cell);
            Assert.True(cell.Focus());
            HeldKeyInput.Up(Key.Enter);
            HeldKeyInput.Down(Key.Enter);
            await FlushFocusAsync(window);
            AssertCompactDetails(view, shown: true);
            Assert.Same(view.FindName("PauseWatchButton"), Keyboard.FocusedElement);
            var before = model.PauseCommand.LatestExecution;

            HeldKeyInput.Down(Key.Enter, repeat: true);
            var after = model.PauseCommand.LatestExecution;
            await after;
            Assert.Empty(fixture.Changes);
            Assert.Equal(WatchStatus.Active, model.State.Details!.Source.Subscription.Status);
            Assert.Same(before, after);
        }
        finally
        {
            if (Keyboard.FocusedElement is UIElement) HeldKeyInput.Up(Key.Enter);
            window.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HeldEnterDoesNotUndoPauseAndFreshEnterAndSpaceStillWork(bool tapShift) => WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        var window = FocusTestWindow(view, 1100);
        try
        {
            window.Show();
            await FlushFocusAsync(window);
            var pause = Assert.IsType<Button>(view.FindName("PauseWatchButton"));
            var resume = Assert.IsType<Button>(view.FindName("ResumeWatchButton"));
            Assert.True(pause.Focus());
            HeldKeyInput.Up(Key.Enter);
            HeldKeyInput.Down(Key.Enter);
            Assert.Equal(UiCommandOutcome.Completed, await model.PauseCommand.LatestExecution);
            await FlushFocusAsync(window);
            Assert.Equal(WatchStatus.Paused, model.State.Details!.Source.Subscription.Status);
            Assert.Same(resume, Keyboard.FocusedElement);
            var beforeRepeat = model.ResumeCommand.LatestExecution;

            if (tapShift)
            {
                try { HeldKeyInput.Down(Key.LeftShift); }
                finally { HeldKeyInput.Up(Key.LeftShift); }
                HeldKeyInput.NativeEnterRepeat(resume);
            }
            else HeldKeyInput.Down(Key.Enter, repeat: true);
            var afterRepeat = model.ResumeCommand.LatestExecution;
            await afterRepeat;
            await FlushFocusAsync(window);
            Assert.Single(fixture.Changes);
            Assert.Equal(WatchStatus.Paused, model.State.Details!.Source.Subscription.Status);
            Assert.Same(beforeRepeat, afterRepeat);

            HeldKeyInput.Up(Key.Enter);
            HeldKeyInput.Down(Key.Enter);
            HeldKeyInput.Up(Key.Enter);
            Assert.Equal(UiCommandOutcome.Completed, await model.ResumeCommand.LatestExecution);
            await FlushFocusAsync(window);
            Assert.Equal(2, fixture.Changes.Count);
            Assert.Equal(WatchStatus.Active, model.State.Details!.Source.Subscription.Status);
            Assert.Same(pause, Keyboard.FocusedElement);

            beforeRepeat = model.PauseCommand.LatestExecution;
            HeldKeyInput.Down(Key.Space);
            Assert.Same(beforeRepeat, model.PauseCommand.LatestExecution);
            HeldKeyInput.Up(Key.Space);
            Assert.Equal(UiCommandOutcome.Completed, await model.PauseCommand.LatestExecution);
            Assert.Equal(3, fixture.Changes.Count);
            Assert.Equal(WatchStatus.Paused, model.State.Details!.Source.Subscription.Status);
        }
        finally
        {
            if (Keyboard.FocusedElement is UIElement) HeldKeyInput.Up(Key.Enter);
            window.Close();
        }
    });

    [Fact]
    public Task EnterInRenameFieldKeepsItsExistingKeyboardRoute() => WithViewAsync(async (view, fixture, model) =>
    {
        var watch = fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(watch.Subscription.Id);
        var window = FocusTestWindow(view, 1100);
        try
        {
            window.Show();
            await FlushFocusAsync(window);
            var field = Assert.IsType<TextBox>(view.FindName("RenameField"));
            var repeats = new List<bool>();
            field.AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler((_, args) =>
            {
                if (args.Key == Key.Enter) repeats.Add(args.IsRepeat);
            }), true);
            Assert.True(field.Focus());
            HeldKeyInput.Up(Key.Enter);
            HeldKeyInput.Down(Key.Enter);
            HeldKeyInput.Down(Key.Enter, repeat: true);
            Assert.Equal([false, true], repeats);
            Assert.Same(field, Keyboard.FocusedElement);
            Assert.Equal(watch.Subscription.Label, field.Text);
            Assert.Empty(fixture.Changes);
        }
        finally
        {
            if (Keyboard.FocusedElement is UIElement) HeldKeyInput.Up(Key.Enter);
            window.Close();
        }
    });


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
            Assert.Equal(UiCommandOutcome.Completed, await command.LatestExecution);
            await FlushFocusAsync(window);
            Assert.Single(fixture.Changes);
            Assert.Equal(pause == fail ? WatchStatus.Active : WatchStatus.Paused,
                model.State.Details!.Source.Subscription.Status);
            Assert.Equal(fail ? "Ui.CommandFailed" : "Ui.WatchSaved", model.State.MessageKey);
            Assert.True(expected.IsEnabled);
            Assert.True(expected.IsKeyboardFocused,
                $"Expected {expected}, final focus={Keyboard.FocusedElement}.");
            if (input == "scroll") Assert.Equal(Math.Min(offset, scroller.ScrollableHeight), scroller.VerticalOffset);
        }
        finally { release.TrySetResult(); window.Close(); }
    });

    [Theory]
    [InlineData(800, nameof(WatchListViewModel.RenameCommand), false)]
    [InlineData(800, nameof(WatchListViewModel.RenameCommand), true)]
    [InlineData(1100, nameof(WatchListViewModel.RenameCommand), false)]
    [InlineData(1100, nameof(WatchListViewModel.RenameCommand), true)]
    [InlineData(800, nameof(WatchListViewModel.SaveExpiryCommand), false)]
    [InlineData(800, nameof(WatchListViewModel.SaveExpiryCommand), true)]
    [InlineData(1100, nameof(WatchListViewModel.SaveExpiryCommand), false)]
    [InlineData(1100, nameof(WatchListViewModel.SaveExpiryCommand), true)]
    [InlineData(800, nameof(WatchListViewModel.RefreshSelectedMemberCommand), false)]
    [InlineData(800, nameof(WatchListViewModel.RefreshSelectedMemberCommand), true)]
    [InlineData(1100, nameof(WatchListViewModel.RefreshSelectedMemberCommand), false)]
    [InlineData(1100, nameof(WatchListViewModel.RefreshSelectedMemberCommand), true)]
    public Task OtherWatchActionsReturnFocus(double width, string commandName, bool fail) =>
        WithViewAsync(async (view, fixture, model) =>
    {
        var original = fixture.Add(1);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(original.Subscription.Id);
        view.ShowDetails();
        var entered = ActionGate();
        var release = ActionGate();
        var expiry = new DateTime(2026, 11, 3);
        model.RenameText = "Renamed watch";
        model.NoExpiry = false;
        model.ExpiryDate = expiry;
        fixture.Change = async (edit, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return fail ? throw new IOException("Scripted write failure.") : fixture.Apply(edit);
        };
        var refreshed = new WatchDetailsSnapshot(original.Stamp, original.Subscription,
            [fixture.Current(original.Sections[0].Key, enrolled: 38)]);
        fixture.Refresh = async (key, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            if (fail) throw new IOException("Scripted refresh failure.");
            fixture.Put(refreshed);
            return CompletedRefresh(key);
        };
        var window = FocusTestWindow(view, width);
        try
        {
            window.Show();
            await FlushFocusAsync(window);
            var command = (UiAsyncCommand)typeof(WatchListViewModel).GetProperty(commandName)!.GetValue(model)!;
            var button = Children<Button>(view).Single(candidate => ReferenceEquals(candidate.Command, command));
            Assert.True(button.Focus());
            PressActionKey(button, Key.Space);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await FlushFocusAsync(window);
            Assert.False(button.IsEnabled);
            Assert.Same(view.FindName("DetailsScroll"), Keyboard.FocusedElement);
            release.SetResult();
            Assert.Equal(UiCommandOutcome.Completed, await command.LatestExecution);
            await FlushFocusAsync(window);

            var saved = model.State.Details!.Source;
            switch (commandName)
            {
                case nameof(WatchListViewModel.RenameCommand):
                    Assert.IsType<RenameSubscription>(Assert.Single(fixture.Changes));
                    Assert.Equal(fail ? original.Subscription.Label : "Renamed watch", saved.Subscription.Label);
                    Assert.Equal(fail ? "Ui.CommandFailed" : "Ui.WatchSaved", model.State.MessageKey);
                    break;
                case nameof(WatchListViewModel.SaveExpiryCommand):
                    Assert.IsType<SetSubscriptionExpiry>(Assert.Single(fixture.Changes));
                    Assert.Equal(fail ? null : DateOnly.FromDateTime(expiry), saved.Subscription.Expiry?.LocalDate);
                    Assert.Equal(fail ? "Ui.CommandFailed" : "Ui.WatchSaved", model.State.MessageKey);
                    break;
                default:
                    Assert.Equal(original.Sections[0].Key, Assert.Single(fixture.Refreshes));
                    Assert.Same(fail ? original : refreshed, saved);
                    Assert.Equal(fail ? "Ui.RefreshDeferred" : null, model.State.MessageKey);
                    break;
            }

            Assert.True(button.IsEnabled);
            Assert.True(button.IsKeyboardFocused, $"After {commandName}, focus was {Keyboard.FocusedElement}.");
        }
        finally { release.TrySetResult(); window.Close(); }
    });

    [Theory]
    [InlineData("unload")]
    [InlineData("selection")]
    [InlineData("reload")]
    [InlineData("wheel")]
    public Task HeldWatchActionRespectsTheViewLifecycle(string change) => WithViewAsync(async (view, fixture, model) =>
    {
        var first = fixture.Add(1);
        var second = fixture.Add(2);
        if (change == "wheel")
            for (var id = 3; id < 21; id++) fixture.Add(id);
        await model.ReloadCommand.ExecuteAsync();
        await model.SelectWatchAsync(first.Subscription.Id);
        view.ShowDetails();
        var entered = ActionGate();
        var release = ActionGate();
        var reading = ActionGate();
        var readRelease = ActionGate();
        fixture.Refresh = async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            throw new IOException("Scripted refresh failure.");
        };
        var window = FocusTestWindow(view, 1100);
        try
        {
            window.Show();
            await FlushFocusAsync(window);
            var button = Children<Button>(view).Single(item => ReferenceEquals(item.Command, model.RefreshSelectedMemberCommand));
            var scroller = Assert.IsType<ScrollViewer>(view.FindName("DetailsScroll"));
            Assert.True(button.Focus());
            PressActionKey(button, Key.Space);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await FlushFocusAsync(window);
            Assert.Same(scroller, Keyboard.FocusedElement);

            Task<UiCommandOutcome>? reload = null;
            var reloadVersion = model.SuccessfulReloadVersion;
            switch (change)
            {
                case "unload":
                    window.Content = new Button();
                    await FlushFocusAsync(window);
                    Assert.False(view.IsLoaded);
                    window.Content = view;
                    await FlushFocusAsync(window);
                    Assert.True(view.IsLoaded);
                    Assert.True(scroller.Focus());
                    break;
                case "selection":
                    await model.SelectWatchAsync(second.Subscription.Id);
                    await FlushFocusAsync(window);
                    Assert.True(scroller.Focus());
                    break;
                case "wheel":
                    var list = Assert.IsType<DataGrid>(view.FindName("WatchRows"));
                    var listScroll = Children<ScrollViewer>(list).First(element => element.ScrollableHeight > 0);
                    listScroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                        { RoutedEvent = Mouse.PreviewMouseWheelEvent });
                    listScroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                        { RoutedEvent = Mouse.MouseWheelEvent });
                    await FlushFocusAsync(window);
                    Assert.True(listScroll.VerticalOffset > 0);
                    break;
                default:
                    fixture.ReadDetails = async (id, token) =>
                    {
                        reading.TrySetResult();
                        await readRelease.Task.WaitAsync(token);
                        return fixture.Find(id);
                    };
                    reload = model.ReloadCommand.ExecuteAsync();
                    await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    break;
            }

            release.SetResult();
            Assert.Equal(UiCommandOutcome.Completed, await model.RefreshSelectedMemberCommand.LatestExecution);
            await FlushFocusAsync(window);
            Assert.Equal(first.Sections[0].Key, Assert.Single(fixture.Refreshes));
            Assert.Equal("Ui.RefreshDeferred", model.State.MessageKey);
            Assert.Same(scroller, Keyboard.FocusedElement);
            Assert.Same(change == "selection" ? second : first, model.State.Details!.Source);
            if (reload is not null)
            {
                Assert.True(model.State.SelectionPending);
                readRelease.SetResult();
                Assert.Equal(UiCommandOutcome.Completed, await reload);
                await FlushFocusAsync(window);
                Assert.False(model.State.SelectionPending);
                Assert.Equal(reloadVersion + 1, model.SuccessfulReloadVersion);
                Assert.Same(first, model.State.Details!.Source);
                Assert.Same(button, Keyboard.FocusedElement);
            }
        }
        finally { release.TrySetResult(); readRelease.TrySetResult(); window.Close(); }
    });

    private static TaskCompletionSource ActionGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static OwnedRefreshResult CompletedRefresh(SectionKey key)
    {
        const BindingFlags constructor = BindingFlags.Instance | BindingFlags.NonPublic;
        var result = (WatchRefreshResult)Activator.CreateInstance(typeof(WatchRefreshResult), constructor,
            null, [WatchRefreshDisposition.Completed, null, null], null)!;
        return (OwnedRefreshResult)Activator.CreateInstance(typeof(OwnedRefreshResult), constructor,
            null, [key, OwnedRefreshDisposition.Completed, result, "completed"], null)!;
    }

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
