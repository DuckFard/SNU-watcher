using System.ComponentModel;
using SnuWatcher.Application.Monitoring.Scheduling;
using SnuWatcher.Windows.Presentation.Search;

namespace SnuWatcher.Windows.Presentation.Shell;

public sealed partial class StudentShellViewModel
{
    private DateTimeOffset? latestTermLookupSuccess;
    private bool pendingTermRecovery;

    private void RecoverCurrentTerm(bool reachableAgain)
    {
        if (closed || (!reachableAgain && !pendingTermRecovery)) return;
        var state = Search.Model.State;
        if (state.SelectedTerm is not null || state.CatalogState == CourseUiLoadState.Canceled)
        {
            pendingTermRecovery = false;
            return;
        }

        if (Search.LoadCurrentTermCommand.IsExecuting || Search.SearchCommand.IsExecuting)
        {
            if (reachableAgain && state.CatalogState is CourseUiLoadState.Loading or CourseUiLoadState.Failed)
                pendingTermRecovery = true;
            return;
        }

        pendingTermRecovery = false;
        if (runtime is { IsOnline: true, IsSuspended: false }) _ = Search.RetryCurrentTermAfterRecoveryAsync();
    }

    // A failed snapshot can publish before its command releases admission.
    private void TermRecoveryChanged(object? sender, PropertyChangedEventArgs args) => RecoverCurrentTerm(reachableAgain: false);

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
