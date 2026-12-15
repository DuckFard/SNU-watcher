using System.Collections.Immutable;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation.Reads;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Common;

namespace SnuWatcher.Windows.Presentation.Watches;

public sealed partial class WatchListViewModel
{
    /// <summary>Pauses every marked effective-active watch, one at a time.</summary>
    public UiAsyncCommand PauseMarkedCommand { get; }
    /// <summary>Resumes every marked paused or expired watch whose expiry has not passed, one at a time.</summary>
    public UiAsyncCommand ResumeMarkedCommand { get; }
    /// <summary>Asks to confirm removing the marked watches; nothing changes until it is confirmed.</summary>
    public UiAsyncCommand RemoveMarkedCommand { get; }
    /// <summary>Removes confirmed watches that are still marked on the current page.</summary>
    public UiAsyncCommand ConfirmRemoveMarkedCommand { get; }
    /// <summary>Withdraws the pending confirmation and keeps the marks.</summary>
    public UiAsyncCommand CancelRemoveMarkedCommand { get; }

    /// <summary>Marks or unmarks one watch on the current page. Marks are separate from the selection.</summary>
    public void SetMarked(Guid id, bool marked)
    {
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("Watch marks require their dispatcher.");
        if (stopping || !State.CanMark || !State.Rows.Any(row => row.Id == id)) return;
        var marks = marked ? State.MarkedIds.Add(id) : State.MarkedIds.Remove(id);
        if (ReferenceEquals(marks, State.MarkedIds)) return;
        Model.Replace(State.WithMarks(marks));
        NotifyCommands();
    }

    /// <summary>Marks every watch on the current page, or clears the page's marks.</summary>
    public void SetAllMarked(bool marked)
    {
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("Watch marks require their dispatcher.");
        if (stopping || !State.CanMark) return;
        Model.Replace(State.WithMarks(marked ? State.Rows.Select(row => row.Id).ToImmutableHashSet() : []));
        NotifyCommands();
    }

    /// <summary>Whether a watch with this summary is one the matching single-watch command would accept.</summary>
    internal static bool IsEligible(WatchBulkAction action, WatchDefinitionSummary watch, DateTimeOffset now) => action switch
    {
        // As PauseCommand: only an effective-active watch, so one whose expiry has passed is not paused.
        WatchBulkAction.Pause => watch.StoredStatus == WatchStatus.Active && watch.Expiry?.IsExpiredAt(now) != true,
        // As ResumeCommand: a paused or expired watch, after its expiry has been extended if necessary.
        WatchBulkAction.Resume => watch.StoredStatus is WatchStatus.Paused or WatchStatus.Expired && watch.Expiry?.IsExpiredAt(now) != true,
        _ => true,
    };

    private bool CanStartBulk() => !stopping && !State.IsLoading && !State.IsMutating && !State.SelectionPending;

    private bool HasEligibleMark(WatchBulkAction action)
    {
        var now = clock.GetUtcNow();
        var state = State;
        return state.Rows.Any(row => state.MarkedIds.Contains(row.Id) && IsEligible(action, row.Definition, now));
    }

    private UiAsyncCommand BulkCommand(WatchBulkAction action) => new(token => BulkCoreAsync(action, token), dispatcher,
        CommandFailure, () => CanStartBulk() && (action == WatchBulkAction.Remove
            ? State.IsRemovalPending : !State.IsRemovalPending && HasEligibleMark(action)));

    private UiAsyncCommand RemovalPromptCommand(bool open) => new(_ => dispatcher.InvokeAsync(() =>
        {
            if (stopping) return;
            if (!open) { Model.Replace(State with { PendingRemoval = [] }); NotifyCommands(); return; }
            if (!CanStartBulk() || State.IsRemovalPending) return;
            var marked = State.Rows.Where(row => State.MarkedIds.Contains(row.Id)).ToImmutableArray();
            if (marked.IsEmpty) return;
            Model.Replace(State with { PendingRemoval = marked, BulkSummary = null, MessageKey = null });
            NotifyCommands();
        }), dispatcher, CommandFailure,
        () => open ? CanStartBulk() && !State.IsRemovalPending && !State.MarkedIds.IsEmpty
            : !stopping && !State.IsMutating && State.IsRemovalPending);

    /// <summary>
    /// Applies one action to each marked watch through the same runtime command path as the single-watch commands, with
    /// each watch's own shown revision, strictly one after another. A conflict or failure on one watch never stops or
    /// undoes the others. A watch that leaves the marked page is skipped.
    /// </summary>
    private async Task BulkCoreAsync(WatchBulkAction action, CancellationToken token)
    {
        if (!await mutationGate.WaitAsync(0, token).ConfigureAwait(false)) return;
        var targets = ImmutableArray<WatchDefinitionSummary>.Empty;
        int marked = 0, applied = 0, conflicts = 0, failed = 0, limitRefusals = 0, uncertain = 0, attempted = 0, selectionSkipped = 0;
        var removed = ImmutableHashSet<Guid>.Empty;
        var reloadFailed = false;
        try
        {
            var captured = false;
            await dispatcher.InvokeAsync(() =>
            {
                if (stopping) return;
                var now = clock.GetUtcNow();
                var rows = action == WatchBulkAction.Remove ? State.PendingRemoval
                    : State.Rows.Where(row => State.MarkedIds.Contains(row.Id)).ToImmutableArray();
                if (rows.IsDefaultOrEmpty) return;
                marked = rows.Length;
                targets = rows.Select(row => row.Definition).Where(watch => IsEligible(action, watch, now)).ToImmutableArray();
                Model.Replace(State with { PendingRemoval = [], BulkSummary = null, MessageKey = null });
                captured = true;
            }).ConfigureAwait(false);
            if (!captured) return;
            foreach (var watch in targets)
            {
                token.ThrowIfCancellationRequested();
                if (stopping) break;
                var now = clock.GetUtcNow();
                SubscriptionChange command = action switch
                {
                    WatchBulkAction.Pause => new PauseSubscription(watch.Id, watch.DefinitionRevision, now),
                    WatchBulkAction.Resume => new ResumeSubscription(watch.Id, watch.DefinitionRevision, now),
                    _ => new RemoveSubscription(watch.Id, watch.DefinitionRevision, now),
                };
                var attemptedBefore = attempted;
                try
                {
                    Task<SubscriptionSnapshot>? change = null;
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (stopping) return;
                        token.ThrowIfCancellationRequested();
                        var state = State;
                        if (!state.MarkedIds.Contains(watch.Id) || !state.Rows.Any(row => row.Id == watch.Id))
                        {
                            selectionSkipped++;
                            return;
                        }
                        // Serialize admission with page publication. The runtime executes the change off the dispatcher.
                        attempted++;
                        change = commands.ChangeAsync(command, token);
                    }).ConfigureAwait(false);
                    if (change is null) continue;
                    await change.ConfigureAwait(false);
                    applied++;
                    if (action == WatchBulkAction.Remove) removed = removed.Add(watch.Id);
                }
                catch (StoreVersionConflictException) { conflicts++; }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // The commit may still finish after this caller stops waiting, as with Ui.SavePending.
                    if (attempted != attemptedBefore) uncertain++;
                    throw;
                }
                catch (ActiveSectionLimitException) when (attempted != attemptedBefore) { limitRefusals++; }
                catch (Exception) when (attempted != attemptedBefore) { failed++; }
            }
            token.ThrowIfCancellationRequested();
            Guid? selected = null;
            await dispatcher.InvokeAsync(() =>
            {
                if (State.SelectedId is { } id && removed.Contains(id)) ClearSelection();
                selected = State.SelectedId;
            }).ConfigureAwait(false);
            var pageLoaded = await ReadPageCoreAsync(PageMove.Reload, token, reloadDetails: false).ConfigureAwait(false);
            var detailsLoaded = selected is not { } shown || await ReloadSelectionAsync(shown, token).ConfigureAwait(false);
            reloadFailed = !pageLoaded || !detailsLoaded;
            await PublishBulkAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A canceled action never reloads, so the list may not show what it did.
            reloadFailed = true;
            if (marked > 0) await PublishBulkAsync().ConfigureAwait(false);
            throw;
        }
        finally { mutationGate.Release(); }

        Task PublishBulkAsync()
        {
            var summary = new WatchBulkSummary(action, marked, applied, marked - targets.Length, selectionSkipped,
                conflicts, failed, limitRefusals, uncertain, targets.Length - attempted - selectionSkipped, reloadFailed);
            return dispatcher.InvokeAsync(() =>
            {
                if (stopping) return;
                Model.Replace(State.WithMarks([]) with { BulkSummary = summary, PendingRemoval = [], MessageKey = null });
                NotifyCommands();
            });
        }
    }

    /// <summary>Marks survive only a reload of the same page, and only for rows it still shows.</summary>
    private static (ImmutableHashSet<Guid> Marks, ImmutableArray<WatchRow> Pending) RetainMarks(WatchListState state,
        WatchPageSnapshot page, bool samePage)
    {
        if (!samePage || state.MarkedIds.IsEmpty) return ([], []);
        var shown = page.Items.Select(item => item.Id).ToImmutableHashSet();
        var marks = state.MarkedIds.Intersect(shown);
        // A confirmation names an exact set; once any of it leaves the page, it has to be asked again.
        var pending = marks.Count == state.MarkedIds.Count ? state.PendingRemoval : [];
        return (marks, pending);
    }
}
