using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SnuWatcher.Application.Sources;
using SnuWatcher.Core;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Watches;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    private sealed record GroupSpaceSample(string Step, bool? Handled, bool? IsChecked, bool IsPressed,
        bool IsMouseCaptured, WatchFocusElement? MouseCaptured, string LeftButton, string Modifiers,
        WatchFocusElement? KeyboardFocusedElement, SectionKey[] SelectedKeys, int SelectedCount);

    private sealed record GroupSpaceModel(bool IsOpen, bool IsLoading, bool SearchExecuting, bool SaveExecuting,
        bool CancelExecuting, bool WatchListLoading, bool WatchListMutating, bool WatchSelectionPending,
        bool ExceedsSectionLimit, int MemberCount, int CandidateCount, bool HasCandidate, bool CandidateSelected,
        bool IsCheckboxEnabled);

    private sealed record GroupSpaceEvidence(GroupSpaceModel Before, GroupSpaceModel After, GroupSpaceSample[] Samples,
        string? KeyDownFirstHandledAt, string? KeyUpFirstHandledAt, int CheckedEvents, int ClickEvents,
        bool XamlClickHandlerRan, bool ToggleSectionRequested, int ModelPublications);

    private sealed class GroupAdditionSpaceException(GroupSpaceEvidence detail)
        : InvalidOperationException("ui_addition_space_did_not_select")
    {
        internal GroupSpaceEvidence Detail { get; } = detail;
    }

    private sealed class GroupAdditionSpaceTrace : IDisposable
    {
        private readonly CheckBox check;
        private readonly MyWatchesView view;
        private readonly Border list;
        private readonly Border details;
        private readonly WatchListViewModel watches;
        private readonly GroupAdditionViewModel additions;
        private readonly GroupSpaceModel before;
        private readonly List<GroupSpaceSample> samples = [];
        private readonly List<(UIElement Element, KeyEventHandler Handler)> keyProbes = [];
        private readonly RoutedEventHandler checkedProbe;
        private readonly RoutedEventHandler clickProbe;
        private readonly PropertyChangedEventHandler modelProbe;
        private string? keyDownFirstHandledAt;
        private string? keyUpFirstHandledAt;
        private int checkedEvents;
        private int clickEvents;
        private bool xamlClickHandlerRan;
        private bool toggleSectionRequested;
        private int modelPublications;

        internal GroupAdditionSpaceTrace(Window window, ListBox rows, CheckBox check, WatchListViewModel watches)
        {
            this.check = check;
            this.watches = watches;
            additions = watches.Additions;
            view = Visuals<MyWatchesView>(window).Single(element => element.IsVisible);
            list = (Border)view.FindName("ListPanel");
            details = (Border)view.FindName("DetailsPanel");
            before = CaptureModel();

            ObserveKeys(check, "checkbox (after class handlers)");
            if (rows.ContainerFromElement(check) is ListBoxItem item) ObserveKeys(item, "list item");
            ObserveKeys(rows, "additional sections list");
            ObserveKeys(view, "my watches view");
            ObserveKeys(window, "window");

            checkedProbe = (_, args) => { checkedEvents++; Capture("checked", args.Handled); };
            // XAML attaches OnAdditionalSectionClicked before this observer. It runs for unhandled Click
            // and calls ToggleSection when these contexts match. Successful toggles publish synchronously.
            clickProbe = (_, args) =>
            {
                clickEvents++;
                xamlClickHandlerRan |= !args.Handled;
                toggleSectionRequested |= !args.Handled && check.DataContext is CourseSearchRow && view.DataContext is WatchListViewModel;
                Capture("click-after-xaml-handler", args.Handled);
            };
            modelProbe = (_, _) => { modelPublications++; Capture("model-state-published"); };
            check.AddHandler(ToggleButton.CheckedEvent, checkedProbe, handledEventsToo: true);
            check.AddHandler(ButtonBase.ClickEvent, clickProbe, handledEventsToo: true);
            additions.Model.PropertyChanged += modelProbe;
        }

        internal void Capture(string step, bool? handled = null)
        {
            if (samples.Count >= 15 && step != "after-dispatcher-pump") return;
            var keys = additions.Model.State.SelectedKeys;
            samples.Add(new(step, handled, check.IsChecked, check.IsPressed, check.IsMouseCaptured,
                DescribeInputElement(Mouse.Captured, list, details), InputManager.Current.PrimaryMouseDevice.LeftButton.ToString(),
                Keyboard.Modifiers.ToString(), DescribeInputElement(Keyboard.FocusedElement, list, details),
                keys.OrderBy(key => key.Section, StringComparer.Ordinal).Take(2).ToArray(), keys.Count));
        }

        internal GroupSpaceEvidence Complete()
        {
            Capture("after-dispatcher-pump");
            return new(before, CaptureModel(), samples.ToArray(), keyDownFirstHandledAt, keyUpFirstHandledAt,
                checkedEvents, clickEvents, xamlClickHandlerRan, toggleSectionRequested, modelPublications);
        }

        private void ObserveKeys(UIElement element, string point)
        {
            KeyEventHandler probe = (_, args) =>
            {
                if (args.Key != Key.Space || !ReferenceEquals(args.OriginalSource, check)) return;
                // WPF exposes Handled at observer points, without identifying the delegate that set it.
                if (!args.Handled) return;
                if (args.RoutedEvent == Keyboard.KeyDownEvent) keyDownFirstHandledAt ??= point;
                else keyUpFirstHandledAt ??= point;
            };
            element.AddHandler(Keyboard.KeyDownEvent, probe, handledEventsToo: true);
            element.AddHandler(Keyboard.KeyUpEvent, probe, handledEventsToo: true);
            keyProbes.Add((element, probe));
        }

        private GroupSpaceModel CaptureModel()
        {
            var state = additions.Model.State;
            var watch = watches.State;
            return new(state.IsOpen, state.IsLoading, additions.SearchCommand.IsExecuting, additions.SaveCommand.IsExecuting,
                additions.CancelCommand.IsExecuting, watch.IsLoading, watch.IsMutating, watch.SelectionPending,
                state.ExceedsSectionLimit, state.Group?.Members.Length ?? 0, state.Rows.Count,
                state.Rows.Any(row => row.Key == StudentUiValidationSource.Key014),
                state.SelectedKeys.Contains(StudentUiValidationSource.Key014), check.IsEnabled);
        }

        public void Dispose()
        {
            additions.Model.PropertyChanged -= modelProbe;
            check.RemoveHandler(ToggleButton.CheckedEvent, checkedProbe);
            check.RemoveHandler(ButtonBase.ClickEvent, clickProbe);
            foreach (var (element, handler) in keyProbes)
            {
                element.RemoveHandler(Keyboard.KeyDownEvent, handler);
                element.RemoveHandler(Keyboard.KeyUpEvent, handler);
            }
        }
    }
}
