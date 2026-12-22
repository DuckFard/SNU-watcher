using SnuWatcher.Application.Persistence;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Common;

namespace SnuWatcher.Windows.Presentation.Watches;

public sealed partial class WatchListViewModel
{
    private enum WatchEdit { Pause, Resume, Remove, Rename, Expiry }

    private UiAsyncCommand MutationCommand(WatchEdit edit) => new(token => ChangeCoreAsync(() => Change(edit, State), token,
        edit == WatchEdit.Expiry ? "Ui.ExpiryInvalid" : "Ui.WatchLabelInvalid"), dispatcher, CommandFailure, () =>
    {
        if (stopping || State.IsLoading || State.IsMutating || State.SelectionPending || State.Details is not { } details) return false;
        if (edit == WatchEdit.Pause) return details.Health.EffectiveWatchStatus == WatchStatus.Active;
        return edit != WatchEdit.Resume || details.Source.Subscription.Status is WatchStatus.Paused or WatchStatus.Expired
            && details.Source.Subscription.Expiry?.IsExpiredAt(clock.GetUtcNow()) != true;
    });

    private async Task ChangeCoreAsync(Func<SubscriptionChange?> build, CancellationToken token, string invalidKey = "Ui.CommandFailed")
    {
        if (!await mutationGate.WaitAsync(0, token).ConfigureAwait(false)) return;
        var receiptKnown = false;
        SubscriptionChange? command = null;
        try
        {
            try { await dispatcher.InvokeAsync(() => command = build(), token).ConfigureAwait(false); }
            catch (ArgumentException)
            {
                await dispatcher.InvokeAsync(() => SetMessage(invalidKey)).ConfigureAwait(false);
                return;
            }
            if (command is null) return;
            await commands.ChangeAsync(command, token).ConfigureAwait(false);
            receiptKnown = true;
            if (command is RemoveSubscription) await dispatcher.InvokeAsync(ClearSelection).ConfigureAwait(false);
            if (command is AddSubscriptionSections) await dispatcher.InvokeAsync(Additions.Clear).ConfigureAwait(false);
            var pageLoaded = await ReadPageCoreAsync(PageMove.Reload, token, reloadDetails: false).ConfigureAwait(false);
            var detailsLoaded = command is RemoveSubscription || await ReloadSelectionAsync(command.Id, token).ConfigureAwait(false);
            var savedMessage = command is RemoveSubscription ? "Ui.WatchRemoved" : "Ui.WatchSaved";
            await dispatcher.InvokeAsync(() => SetMessage(pageLoaded && detailsLoaded
                ? savedMessage : ReloadFailedMessage(command))).ConfigureAwait(false);
        }
        catch (ActiveSectionLimitException)
        {
            await dispatcher.InvokeAsync(() =>
            {
                if (command is AddSubscriptionSections) Additions.ShowActiveSectionLimit();
                else SetMessage("Ui.ActiveSectionLimit");
            }).ConfigureAwait(false);
        }
        catch (StoreVersionConflictException)
        {
            await dispatcher.InvokeAsync(Additions.Clear).ConfigureAwait(false);
            var selected = State.SelectedId;
            await ReadPageCoreAsync(PageMove.Reload, token, reloadDetails: false).ConfigureAwait(false);
            if (selected is { } id) await ReloadSelectionAsync(id, token).ConfigureAwait(false);
            await dispatcher.InvokeAsync(() => SetMessage("Ui.WatchConflict")).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await dispatcher.InvokeAsync(() => SetMessage(receiptKnown ? ReloadFailedMessage(command) : "Ui.SavePending")).ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        { await dispatcher.InvokeAsync(() => SetMessage(receiptKnown ? ReloadFailedMessage(command) : "Ui.CommandFailed")).ConfigureAwait(false); }
        finally { mutationGate.Release(); }
    }

    private static string ReloadFailedMessage(SubscriptionChange? command) =>
        command is RemoveSubscription ? "Ui.WatchRemovedReloadFailed" : "Ui.WatchSavedReloadFailed";

    private SubscriptionChange? Change(WatchEdit edit, WatchListState captured)
    {
        if (captured.Details is not { } details) return null;
        var definition = details.Source.Subscription;
        var now = clock.GetUtcNow();
        return edit switch
        {
            WatchEdit.Pause => new PauseSubscription(definition.Id, definition.DefinitionRevision, now),
            WatchEdit.Resume => new ResumeSubscription(definition.Id, definition.DefinitionRevision, now),
            WatchEdit.Remove => new RemoveSubscription(definition.Id, definition.DefinitionRevision, now),
            WatchEdit.Rename => new RenameSubscription(definition.Id, definition.DefinitionRevision, now, captured.RenameText),
            _ => new SetSubscriptionExpiry(definition.Id, definition.DefinitionRevision, now,
                captured.NoExpiry ? null : WatchExpiry.FromLocalDate(DateOnly.FromDateTime(captured.ExpiryDate
                    ?? throw new ArgumentException("An expiry date is required.")))),
        };
    }

    private bool CanRefresh() => !stopping && !State.IsLoading && !State.IsMutating && !State.SelectionPending
        && State.Details is not null && State.SelectedMemberKey is not null;

    private async Task RefreshMemberCoreAsync(CancellationToken token)
    {
        var captured = State;
        if (captured.SelectedId is not { } id || captured.SelectedMemberKey is not { } key) return;
        try
        {
            var result = await commands.RefreshAsync(key, token).ConfigureAwait(false);
            await ReloadSelectionAsync(id, token).ConfigureAwait(false);
            if (result?.Disposition != Application.Monitoring.Hosting.OwnedRefreshDisposition.Completed
                || result.MonitorResult?.Disposition != Application.Monitoring.Scheduling.WatchRefreshDisposition.Completed)
                await dispatcher.InvokeAsync(() => SetMessage("Ui.RefreshDeferred")).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { await dispatcher.InvokeAsync(() => SetMessage("Ui.RefreshDeferred")).ConfigureAwait(false); }
    }
}
