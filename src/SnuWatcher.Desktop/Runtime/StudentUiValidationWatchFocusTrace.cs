using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SnuWatcher.Desktop.Views;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    private sealed record WatchFocusElement(string Type, string Name, string AutomationId, bool InList, bool InDetails,
        bool IsVisible, bool IsEnabled, bool Focusable, bool IsTabStop);

    private sealed record WatchFocusEvent(string Event, WatchFocusElement? OldFocus, WatchFocusElement? NewFocus);

    private sealed record WatchEnterEvidence(WatchFocusElement? KeyboardFocusedElement, WatchFocusElement? WindowFocusedElement,
        WatchFocusElement? FirstDetailsTabStop, int EnterEventCount, WatchFocusEvent[] EnterTrace);

    private sealed record WatchKeyboardExit(WatchFocusElement? KeyboardFocusedElement, WatchFocusElement? MouseCaptured,
        string LeftButton, string Modifiers, bool? IsCompact, bool? DetailsFocusHandoffPending);

    private sealed class WatchKeyboardEvidence
    {
        public long WatchListKeyboardMilliseconds { get; set; }
        public WatchEnterEvidence? Enter { get; set; }
        public WatchKeyboardExit? Exit { get; set; }
        internal List<JourneyMouseSample> MouseState { get; } = [];

        internal JourneyMouseSample SampleMouse(Window window, string step)
        {
            var sample = JourneyMouseState.Capture(window, step);
            MouseState.Add(sample);
            return sample;
        }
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

        internal WatchEnterEvidence Capture(int enterStart) => new(Describe(Keyboard.FocusedElement),
            Describe(FocusManager.GetFocusedElement(window)), Describe(MyWatchesView.FirstDetailsTabStop(details)),
            events.Count - enterStart, events.Skip(enterStart).TakeLast(24).ToArray());

        internal WatchKeyboardExit CaptureExit()
        {
            // Inspect the real view fields from the private journey without adding app-side diagnostics.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var compact = typeof(MyWatchesView).GetField("compact", flags);
            var handoff = typeof(MyWatchesView).GetField("detailsFocusHandoff", flags);
            return new(Describe(Keyboard.FocusedElement), Describe(Mouse.Captured),
                InputManager.Current.PrimaryMouseDevice.LeftButton.ToString(), Keyboard.Modifiers.ToString(),
                compact?.GetValue(view) as bool?,
                handoff is null ? null : handoff.GetValue(view) is DispatcherOperation { Status: DispatcherOperationStatus.Pending });
        }

        private void OnFocusChanged(object sender, KeyboardFocusChangedEventArgs args) =>
            events.Add(new(args.RoutedEvent.Name, Describe(args.OldFocus), Describe(args.NewFocus)));

        private void OnDetailsFocusAttempt(string status, UIElement? target) =>
            events.Add(new(status, Describe(Keyboard.FocusedElement), Describe(target)));

        private WatchFocusElement? Describe(IInputElement? item) => DescribeInputElement(item, list, details);

        public void Dispose()
        {
            window.RemoveHandler(Keyboard.PreviewGotKeyboardFocusEvent, focusChanged);
            window.RemoveHandler(Keyboard.LostKeyboardFocusEvent, focusChanged);
            view.DetailsFocusAttempt -= OnDetailsFocusAttempt;
        }
    }

    private static WatchFocusElement? DescribeInputElement(IInputElement? item, FrameworkElement? list, FrameworkElement? details)
    {
        if (item is not DependencyObject element) return null;
        var ui = element as UIElement;
        return new(Limit(element.GetType().Name), Limit((element as FrameworkElement)?.Name),
            Limit(AutomationProperties.GetAutomationId(element)),
            element is Visual visual && (ReferenceEquals(list, visual) || list?.IsAncestorOf(visual) == true),
            element is Visual detailVisual && (ReferenceEquals(details, detailVisual) || details?.IsAncestorOf(detailVisual) == true),
            ui?.IsVisible == true, ui?.IsEnabled == true, ui?.Focusable == true,
            KeyboardNavigation.GetIsTabStop(element));

        static string Limit(string? value) => value is null ? "" : value[..Math.Min(value.Length, 48)];
    }
}
