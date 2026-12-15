using SnuWatcher.Application.Monitoring.Scheduling;

namespace SnuWatcher.Windows.Presentation.Shell;

public sealed partial class StudentShellViewModel
{
    private DateTimeOffset? latestTermLookupSuccess;

    /// <summary>
    /// Whether this runtime snapshot is a sign the registration site may be reachable again: Windows reports a
    /// connection after being offline or asleep, or the monitor records a newer successful term lookup (watch checks
    /// need one first). Each sign counts once, so a repeated snapshot is not another sign. Call before
    /// <see cref="runtime"/> is replaced; nothing here requests data.
    /// </summary>
    private bool SourceMayBeReachableAgain(WatchMonitorSnapshot snapshot)
    {
        var success = snapshot.Catalogs.Select(catalog => catalog.LastSuccessfulAtUtc).Max();
        var newSuccess = success is { } at && (latestTermLookupSuccess is not { } seen || at > seen);
        if (newSuccess) latestTermLookupSuccess = success;
        if (!snapshot.IsOnline || snapshot.IsSuspended) return false;
        return newSuccess || runtime is { IsOnline: false } or { IsSuspended: true };
    }
}
