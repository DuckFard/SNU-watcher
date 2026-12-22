using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SnuWatcher.Application.Sources;
using SnuWatcher.Desktop.Presentation;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    private static async Task VerifyGroupAdditionAsync(StudentWindow window, StudentDesktopSession graph,
        WatchKeyboardEvidence evidence, CancellationToken ct)
    {
        var additions = graph.Watches.Additions;
        var open = Named<Button>(window, "AddSectionsButton");
        await EventuallyAsync(() => open.IsVisible && open.IsEnabled, ct);
        await ObserveCommandAsync(additions.SearchCommand, () => InvokeButton(open), ct);
        await PumpUiAsync(window);

        var rows = Named<ListBox>(window, "AdditionalSections");
        var confirm = Named<Button>(window, "ConfirmAddSectionsButton");
        Require(rows.IsVisible && rows.Items.Count == 1 && !confirm.IsEnabled
            && graph.Watches.State.Details?.Members.Length == 2, "ui_addition_auto_added_or_missing");
        rows.BringIntoView(); rows.UpdateLayout();
        var check = Visuals<CheckBox>(rows).SingleOrDefault(box => box.DataContext is CourseSearchRow row
            && row.Key == StudentUiValidationSource.Key014)
            ?? throw new InvalidOperationException("ui_addition_checkbox_missing");
        check.BringIntoView();
        Keyboard.Focus(check);
        Require(ReferenceEquals(Keyboard.FocusedElement, check), "ui_addition_checkbox_focus_unavailable");
        var source = PresentationSource.FromVisual(window) ?? throw new InvalidOperationException("ui_input_source_missing");
        using (var trace = new GroupAdditionSpaceTrace(window, rows, check, graph.Watches))
        {
            trace.Capture("before-space");
            var down = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                { RoutedEvent = Keyboard.KeyDownEvent };
            evidence.SampleMouse(window, "group-space-before-key-down");
            check.RaiseEvent(down);
            var mouse = evidence.SampleMouse(window, "group-space-after-key-down");
            trace.Capture("after-key-down", down.Handled);
            if (mouse.WpfLeftButton == nameof(MouseButtonState.Pressed))
            {
                if (!mouse.PhysicalLeftDown)
                    throw new GroupAdditionSpaceException("ui_addition_stale_mouse_state", trace.Complete());
                await WaitForPhysicalReleaseAsync(window, evidence, trace, ct);
            }
            var up = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Space)
                { RoutedEvent = Keyboard.KeyUpEvent };
            check.RaiseEvent(up);
            evidence.SampleMouse(window, "group-space-after-key-up");
            trace.Capture("after-key-up", up.Handled);
            await PumpUiAsync(window);
            trace.Capture("after-dispatcher-pump");
            if (check.IsChecked != true || !additions.Model.State.SelectedKeys.Contains(StudentUiValidationSource.Key014))
                throw new GroupAdditionSpaceException("ui_addition_space_did_not_select", trace.Complete());
        }
        Require(ReferenceEquals(Keyboard.FocusedElement, check), "ui_addition_checkbox_lost_focus");
        await EventuallyAsync(() => confirm.IsEnabled, ct);
        await ObserveCommandAsync(additions.SaveCommand, () => InvokeButton(confirm), ct);
        await PumpUiAsync(window);
        Require(!additions.Model.State.IsOpen && graph.Watches.State.Details is { Members.Length: 3 } details
            && details.Members.Any(member => member.Key == StudentUiValidationSource.Key014),
            "ui_addition_not_saved");
    }

    private static async Task WaitForPhysicalReleaseAsync(Window window, WatchKeyboardEvidence evidence,
        GroupAdditionSpaceTrace trace, CancellationToken ct)
    {
        JourneyMouseSample? endpoint = null;
        var failure = await StudentUiSpaceRelease.WaitWhileHeldAsync(
            () =>
            {
                endpoint = JourneyMouseState.Capture(window, "group-space-physical-release");
                return (endpoint.PhysicalLeftDown, endpoint.WpfLeftButton == nameof(MouseButtonState.Pressed));
            },
            async token =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), token);
                await PumpUiAsync(window).WaitAsync(token);
            }, TimeSpan.FromSeconds(3), ct);
        if (endpoint is not null) evidence.MouseState.Add(endpoint);
        if (failure is null) return;
        throw new GroupAdditionSpaceException(failure, trace.Complete());
    }
}
