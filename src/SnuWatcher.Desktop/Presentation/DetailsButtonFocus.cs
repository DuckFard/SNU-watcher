using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SnuWatcher.Windows.Presentation.Common;

namespace SnuWatcher.Desktop.Presentation;

internal sealed class DetailsButtonFocus
{
    private sealed record Recovery(Window Owner, Button Button, Button? Partner, UiAsyncCommand? Command);

    private readonly ScrollViewer scroll;
    private readonly Func<bool>? isReloading;
    private readonly Action? reloadFallback;
    private Recovery? pending;
    private EventHandler? actionChanged;
    private bool actionFinished;

    internal DetailsButtonFocus(ScrollViewer scroll, Func<bool>? isReloading = null, Action? reloadFallback = null)
    {
        this.scroll = scroll;
        this.isReloading = isReloading;
        this.reloadFallback = reloadFallback;
        scroll.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocus), true);
        scroll.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
        scroll.IsVisibleChanged += (_, args) => { if (args.NewValue is false) Cancel(); };
        scroll.Loaded += (_, _) => ComponentDispatcher.ThreadFilterMessage += OnThreadMessage;
        scroll.Unloaded += (_, _) =>
        {
            ComponentDispatcher.ThreadFilterMessage -= OnThreadMessage;
            Cancel();
        };
    }

    internal void Watch(Button target, Button? alternate = null) => target.Click += (_, _) =>
    {
        // Click is raised before WPF invokes the bound command.
        if (target.IsKeyboardFocused && target.Command is UiAsyncCommand command && command.CanExecute(target.CommandParameter))
            Start(target, alternate, command);
    };

    internal void ReloadChanged()
    {
        if (pending is { } run && (run.Command is null || actionFinished) && isReloading?.Invoke() == false)
            scroll.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Restore(run));
    }

    internal void Cancel()
    {
        if (pending is not { } run) return;
        if (run.Command is not null) run.Command.CanExecuteChanged -= actionChanged;
        run.Owner.RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown));
        run.Owner.RemoveHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnPreviewMouseWheel));
        run.Owner.Activated -= OnActivated;
        pending = null;
        actionChanged = null;
        actionFinished = false;
    }

    private void Start(Button target, Button? alternate = null, UiAsyncCommand? command = null)
    {
        Cancel();
        if (Window.GetWindow(scroll) is not { } owner) return;
        var run = new Recovery(owner, target, alternate, command);
        pending = run;
        owner.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown), true);
        owner.AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnPreviewMouseWheel), true);
        if (command is not null)
        {
            actionChanged = (_, _) => OnActionChanged(run);
            command.CanExecuteChanged += actionChanged;
        }
    }

    private void OnLostFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (args.OldFocus is Button { IsEnabled: false, IsVisible: true } disabled
            && ReferenceEquals(args.NewFocus, scroll))
        {
            if (pending is null && isReloading?.Invoke() == true) Start(disabled);
            return;
        }

        if (pending is { } run && (ReferenceEquals(args.OldFocus, scroll) || ReferenceEquals(args.OldFocus, run.Button))
            && args.NewFocus is DependencyObject next && ReferenceEquals(Window.GetWindow(next), run.Owner))
            Cancel();
    }

    internal static void IgnoreRepeatedButtonEnter(object sender, KeyEventArgs args)
    {
        // An Enter repeat can follow focus from the first action to another button.
        if (args is { Key: Key.Enter, IsRepeat: true, OriginalSource: Button })
            args.Handled = true;
    }

    private void OnThreadMessage(ref MSG message, ref bool handled)
    {
        const int keyDown = 0x0100;
        const int virtualKeyReturn = 0x0D;
        const int previousKeyState = 1 << 30;
        // Read the Win32 repeat bit before WPF processes the key. WPF can lose
        // its repeat state on another key-up, and we may never see Enter key-up.
        if (!handled && message.message == keyDown && message.wParam == virtualKeyReturn
            && (message.lParam.ToInt64() & previousKeyState) != 0
            && Keyboard.FocusedElement is Button button && scroll.IsAncestorOf(button)
            && PresentationSource.FromVisual(button) is HwndSource source && source.Handle == message.hwnd)
            handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (ReferenceEquals(args.OriginalSource, scroll)
            && args.Key is Key.Tab or Key.PageUp or Key.PageDown or Key.Up or Key.Down or Key.Home or Key.End)
            Cancel();
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs args) => Cancel();

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton == MouseButton.Left
            && pending is { Command.IsExecuting: true, Button.IsEnabled: false } run)
        {
            // WPF routes clicks on a disabled button to an enabled ancestor.
            var hit = VisualTreeHelper.HitTest(run.Owner, args.GetPosition(run.Owner))?.VisualHit;
            if (hit is not null && (ReferenceEquals(hit, run.Button) || run.Button.IsAncestorOf(hit))) return;
        }
        Cancel();
    }

    private void OnActionChanged(Recovery run)
    {
        if (run.Command is not { IsExecuting: false } command) return;
        scroll.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ReferenceEquals(pending, run) || command.IsExecuting) return;
            actionFinished = true;
            Restore(run);
        });
    }

    private void Restore(Recovery run)
    {
        if (!ReferenceEquals(pending, run) || run.Command is not null && (!actionFinished || run.Command.IsExecuting)
            || isReloading?.Invoke() == true) return;

        var target = Available(run.Button) ? run.Button : Available(run.Partner) ? run.Partner : null;
        if (!scroll.IsLoaded || !scroll.IsVisible)
        {
            Cancel();
            return;
        }

        if (!run.Owner.IsActive && target is not null)
        {
            run.Owner.Activated -= OnActivated;
            run.Owner.Activated += OnActivated;
            return;
        }

        Cancel();
        if (!scroll.IsKeyboardFocused) return;
        if (target?.Focus() != true && run.Command is null) reloadFallback?.Invoke();
    }

    private void OnActivated(object? sender, EventArgs args)
    {
        if (pending is not { } run || !ReferenceEquals(run.Owner, sender)) return;
        run.Owner.Activated -= OnActivated;
        // Let WPF restore the HWND's saved keyboard focus and process the activating click first.
        scroll.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => Restore(run));
    }

    private static bool Available(Button? target) => target is { IsEnabled: true, IsVisible: true, Focusable: true };
}
