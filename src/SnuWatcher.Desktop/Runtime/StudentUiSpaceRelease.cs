using System;
using System.Threading;
using System.Threading.Tasks;

namespace SnuWatcher.Desktop.Runtime;

internal static class StudentUiSpaceRelease
{
    internal static async Task<string?> WaitWhileHeldAsync(Func<(bool PhysicalDown, bool WpfPressed)> read,
        Func<CancellationToken, Task> pump, TimeSpan budget, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        var state = read();
        try
        {
            while (state.PhysicalDown)
            {
                await pump(deadline.Token);
                state = read();
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            state = read();
        }
        ct.ThrowIfCancellationRequested();
        if (state.PhysicalDown) return "ui_addition_mouse_button_held";
        return state.WpfPressed ? "ui_addition_stale_mouse_state" : null;
    }
}
