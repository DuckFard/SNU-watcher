using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SnuWatcher.Windows.Presentation.Common;

namespace SnuWatcher.Desktop.Presentation;

internal sealed class DetailsButtonFocus
{
    private readonly ScrollViewer scroll;
    private readonly Func<bool>? isReloading;
    private readonly Action? reloadFallback;
    private Window? window;
    private Button? button;
    private Button? partner;
    private UiAsyncCommand? action;
    private bool actionFinished;

    internal DetailsButtonFocus(ScrollViewer scroll, Func<bool>? isReloading = null, Action? reloadFallback = null)
    {
        this.scroll = scroll;
        this.isReloading = isReloading;
        this.reloadFallback = reloadFallback;
        scroll.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocus), true);
        scroll.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
        scroll.AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler((_, _) => Cancel()), true);
        scroll.IsVisibleChanged += (_, args) => { if (args.NewValue is false) Cancel(); };
        scroll.Unloaded += (_, _) => Cancel();
    }

    internal void Watch(Button target, Button? alternate = null) => target.Click += (_, _) =>
    {
        // Click is raised before WPF invokes the bound command.
        if (!target.IsKeyboardFocused || target.Command is not UiAsyncCommand command || !command.CanExecute(target.CommandParameter))
            return;
        if (!Start(target)) return;
        partner = alternate;
        action = command;
        command.CanExecuteChanged += OnActionChanged;
    };

    internal void ReloadChanged()
    {
        if (button is not null && (action is null || actionFinished) && isReloading?.Invoke() == false)
            scroll.Dispatcher.BeginInvoke(DispatcherPriority.Input, Restore);
    }

    internal void Cancel()
    {
        if (action is not null) action.CanExecuteChanged -= OnActionChanged;
        if (window is not null) window.RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown));
        window = null;
        action = null;
        actionFinished = false;
        button = null;
        partner = null;
    }

    private bool Start(Button target)
    {
        Cancel();
        if (Window.GetWindow(scroll) is not { } owner) return false;
        window = owner;
        button = target;
        owner.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown), true);
        return true;
    }

    private void OnLostFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (args.OldFocus is Button { IsEnabled: false, IsVisible: true } disabled
            && ReferenceEquals(args.NewFocus, scroll))
        {
            if (button is null && isReloading?.Invoke() == true) Start(disabled);
            return;
        }

        if (button is not null && (ReferenceEquals(args.OldFocus, scroll) || ReferenceEquals(args.OldFocus, button))
            && args.NewFocus is DependencyObject next && ReferenceEquals(Window.GetWindow(next), window))
            Cancel();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (ReferenceEquals(args.OriginalSource, scroll)
            && args.Key is Key.Tab or Key.PageUp or Key.PageDown or Key.Up or Key.Down or Key.Home or Key.End)
            Cancel();
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs args) => Cancel();

    private void OnActionChanged(object? sender, EventArgs args)
    {
        if (sender is not UiAsyncCommand { IsExecuting: false } command) return;
        scroll.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ReferenceEquals(command, action)) return;
            actionFinished = true;
            Restore();
        });
    }

    private void Restore()
    {
        if (button is not { } previous || window is not { } owner
            || action is not null && !actionFinished || isReloading?.Invoke() == true) return;

        var fromReload = action is null;
        var target = Available(previous) ? previous : Available(partner) ? partner : null;
        Cancel();
        if (!scroll.IsVisible) return;

        var scope = FocusManager.GetFocusScope(previous);
        if (owner.IsActive)
        {
            if (!scroll.IsKeyboardFocused) return;
            if (target?.Focus() != true && fromReload) reloadFallback?.Invoke();
        }
        else if (target is not null && (ReferenceEquals(FocusManager.GetFocusedElement(scope), scroll)
                 || !fromReload && ReferenceEquals(FocusManager.GetFocusedElement(scope), previous)))
        {
            SetLogicalFocus(scope, target);
        }
    }

    private static bool Available(Button? target) => target is { IsEnabled: true, IsVisible: true, Focusable: true };

    private static void SetLogicalFocus(DependencyObject scope, Button target)
    {
        // WPF 10.0.16 FocusManager.cs:193-205 also tries keyboard focus, which can activate an inactive window.
        KeyboardFocusChangedEventHandler block = (_, args) => args.Handled = true;
        target.PreviewGotKeyboardFocus += block;
        try { FocusManager.SetFocusedElement(scope, target); }
        finally { target.PreviewGotKeyboardFocus -= block; }
    }
}
