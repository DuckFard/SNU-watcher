using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using SnuWatcher.Desktop.Views;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    private sealed record WatchFocusElement(string Type, string Name, string AutomationId, bool InList, bool InDetails,
        bool IsVisible, bool IsEnabled, bool Focusable, bool IsTabStop);

    private sealed record WatchFocusEvent(string Event, WatchFocusElement? OldFocus, WatchFocusElement? NewFocus);

    private sealed record WatchFocusFailure(WatchFocusElement? KeyboardFocusedElement, WatchFocusElement? WindowFocusedElement,
        WatchFocusElement? FirstDetailsTabStop, int EnterEventCount, WatchFocusEvent[] EnterTrace);

    private sealed class WatchFocusException(WatchFocusFailure detail)
        : InvalidOperationException("ui_watch_keyboard_enter_details_focus_failed")
    {
        internal WatchFocusFailure Detail { get; } = detail;
    }

    private sealed class WatchFocusTrace : IDisposable
    {
        private readonly Window window;
        private readonly FrameworkElement list;
        private readonly FrameworkElement details;
        private readonly MyWatchesView view;
        private readonly KeyboardFocusChangedEventHandler focusChanged;
        private readonly List<WatchFocusEvent> events = [];

        internal WatchFocusTrace(Window window, FrameworkElement list, FrameworkElement details, MyWatchesView view)
        {
            this.window = window;
            this.list = list;
            this.details = details;
            this.view = view;
            focusChanged = OnFocusChanged;
            window.AddHandler(Keyboard.PreviewGotKeyboardFocusEvent, focusChanged, handledEventsToo: true);
            window.AddHandler(Keyboard.LostKeyboardFocusEvent, focusChanged, handledEventsToo: true);
            view.DetailsFocusAttempt += OnDetailsFocusAttempt;
        }

        internal int Count => events.Count;

        internal bool UsedEmptyFallback(int enterStart) =>
            events.Skip(enterStart).Any(entry => entry.Event == "empty-details-fallback-focused");

        internal WatchFocusFailure Capture(int enterStart) => new(Describe(Keyboard.FocusedElement),
            Describe(FocusManager.GetFocusedElement(window)), Describe(MyWatchesView.FirstDetailsTabStop(details)),
            events.Count - enterStart, events.Skip(enterStart).TakeLast(48).ToArray());

        private void OnFocusChanged(object sender, KeyboardFocusChangedEventArgs args) =>
            events.Add(new(args.RoutedEvent.Name, Describe(args.OldFocus), Describe(args.NewFocus)));

        private void OnDetailsFocusAttempt(string status, UIElement? target) =>
            events.Add(new(status, Describe(Keyboard.FocusedElement), Describe(target)));

        private WatchFocusElement? Describe(IInputElement? item)
        {
            if (item is not DependencyObject element) return null;
            var ui = element as UIElement;
            return new(Limit(element.GetType().Name), Limit((element as FrameworkElement)?.Name),
                Limit(AutomationProperties.GetAutomationId(element)),
                element is Visual visual && list.IsAncestorOf(visual),
                element is Visual detailVisual && details.IsAncestorOf(detailVisual),
                ui?.IsVisible == true, ui?.IsEnabled == true, ui?.Focusable == true,
                KeyboardNavigation.GetIsTabStop(element));
        }

        private static string Limit(string? value) => value is null ? "" : value[..Math.Min(value.Length, 48)];

        public void Dispose()
        {
            window.RemoveHandler(Keyboard.PreviewGotKeyboardFocusEvent, focusChanged);
            window.RemoveHandler(Keyboard.LostKeyboardFocusEvent, focusChanged);
            view.DetailsFocusAttempt -= OnDetailsFocusAttempt;
        }
    }
}
