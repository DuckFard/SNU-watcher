using System.ComponentModel;
using SnuWatcher.Application.Monitoring.Scheduling;
using SnuWatcher.Application.Sources;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Presentation.Search;

namespace SnuWatcher.Windows.Presentation.Shell;

public sealed partial class StudentShellViewModel
{
    private static readonly TimeSpan[] TermFollowUpOffsets =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45)];

    private DateTimeOffset? latestTermLookupSuccess;
    private bool pendingTermRecovery;
    private Task<UiCommandOutcome>? recoveryRead;
    private ITimer? termFollowUp;
    private long termFollowUpRevision;
    private long? firstRecoveryFailure;
    private int nextTermFollowUp;

    private void RecoverCurrentTerm(bool reachableAgain)
    {
        if (closed || (!reachableAgain && !pendingTermRecovery)) return;
        if (reachableAgain) DropTermFollowUps();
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
        if (runtime is { IsOnline: true, IsSuspended: false }) StartTermRecoveryRead();
    }

    private void StartTermRecoveryRead()
    {
        var read = Search.RetryCurrentTermAfterRecoveryAsync();
        if (!read.IsCompleted) recoveryRead = read;
    }

    private void TermRecoveryChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (closed) return;
        var state = Search.Model.State;
        var termCommand = Search.LoadCurrentTermCommand;
        if (state.SelectedTerm is not null || state.CatalogState == CourseUiLoadState.Canceled
            || recoveryRead is not null && recoveryRead != termCommand.LatestExecution
            || sender is UiAsyncCommand { IsExecuting: true } command
                && (command != termCommand || recoveryRead is null))
            DropTermFollowUps();

        // A failed snapshot can publish before its command releases admission.
        if (recoveryRead is not null && sender == termCommand
            && args.PropertyName == nameof(UiAsyncCommand.IsExecuting) && !termCommand.IsExecuting)
        {
            recoveryRead = null;
            if (termCommand.IsCancellationRequested || state.CatalogState != CourseUiLoadState.Failed
                || state.CatalogRead?.Problems.Any(problem =>
                    problem.Kind is SourceProblemKind.RateLimited or SourceProblemKind.AccessRestricted) == true)
                DropTermFollowUps();
            else if (firstRecoveryFailure is null)
                ScheduleTermFollowUp();
        }
        RecoverCurrentTerm(reachableAgain: false);
    }

    private void ScheduleTermFollowUp()
    {
        if (nextTermFollowUp == TermFollowUpOffsets.Length) return;
        firstRecoveryFailure ??= clock.GetTimestamp();
        var remaining = TermFollowUpOffsets[nextTermFollowUp++] - clock.GetElapsedTime(firstRecoveryFailure.Value);
        var revision = ++termFollowUpRevision;
        termFollowUp = clock.CreateTimer(_ => PostTermFollowUp(revision), null,
            remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void PostTermFollowUp(long revision)
    {
        if (closed) return;
        try
        {
            dispatcher.Post(() =>
            {
                if (closed || revision != termFollowUpRevision) return;
                termFollowUp?.Dispose();
                termFollowUp = null;
                if (runtime is not { IsOnline: true, IsSuspended: false }) return;
                ScheduleTermFollowUp();
                StartTermRecoveryRead();
            });
        }
        catch (Exception) { Report("ui_term_follow_up_failed"); }
    }

    private void DropTermFollowUps()
    {
        termFollowUpRevision++;
        termFollowUp?.Dispose();
        termFollowUp = null;
        recoveryRead = null;
        firstRecoveryFailure = null;
        nextTermFollowUp = 0;
    }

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
