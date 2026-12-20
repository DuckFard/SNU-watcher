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
        try
        {
            while (read().PhysicalDown)
                await pump(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            if (read().PhysicalDown) return "ui_addition_mouse_button_held";
        }
        ct.ThrowIfCancellationRequested();
        return null;
    }
}
