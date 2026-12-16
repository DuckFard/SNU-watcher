using System.Collections.Immutable;
using System.ComponentModel;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Watches.Backup;
using SnuWatcher.Windows.Presentation.Common;

namespace SnuWatcher.Windows.Presentation.Settings;

/// <summary>Counts and removed matches shown before a restore changes anything.</summary>
public sealed record WatchRestorePreview(int Total, int ToAdd, int AlreadyPresent, int Skipped)
{
    /// <summary>Backup entries matching removed watches at preview time.</summary>
    public ImmutableArray<WatchBackupEntry> PreviouslyRemoved { get; init; } = [];
}

/// <summary>The watch backup card: a fixed status key, an optional restore preview and the last restore's known result.</summary>
public sealed record SettingsBackupState(bool IsBusy, string? IssueKey, WatchRestorePreview? Preview, WatchRestoreResult? Result)
{
    /// <summary>The same limit message shown when adding or resuming a watch.</summary>
    public string? RefusalMessageKey => Result is { Refused: > 0 } ? "Ui.ActiveSectionLimit" : null;

    private ImmutableArray<WatchBackupEntry> RemovedEntries => Preview?.PreviouslyRemoved ?? Result?.PreviouslyRemoved ?? [];
    /// <summary>How many backup entries matched removed watches.</summary>
    public int RemovedCount => RemovedEntries.Length;
    /// <summary>The preview always shows the count. The result shows it when there are removed matches.</summary>
    public bool ShowRemovedSummary => Preview is not null || RemovedCount > 0;
    /// <summary>Each removed match's backup label and section identifiers, in file order.</summary>
    public ImmutableArray<string> RemovedRows => RemovedEntries.Select(entry =>
        $"{entry.Label} — {string.Join(", ", entry.Sections)}").ToImmutableArray();
}

public sealed partial class SettingsViewModel
{
    private readonly IRuntimeWatchBackup? watchBackup;
    private readonly IRuntimeWatchCommands? watchCommands;
    private readonly IWatchBackupFileAction? backupFiles;
    private readonly Version backupVersion = new(0, 0);
    private readonly SemaphoreSlim backupLane = new(1, 1);
    private WatchBackupDocument? pendingRestore; // Guarded by backupLane.

    /// <summary>Independent immutable backup panel; it never changes preference drafts.</summary>
    public UiSnapshotModel<SettingsBackupState> BackupModel { get; private set; } = null!;
    /// <summary>Reads saved watches through the runtime, then owns the student-selected save through its actual completion.</summary>
    public UiAsyncCommand SaveWatchBackupCommand { get; private set; } = null!;
    /// <summary>Reads a chosen file and shows what a restore would do; nothing is changed.</summary>
    public UiAsyncCommand OpenWatchBackupCommand { get; private set; } = null!;
    /// <summary>Restores the previewed file against the watches saved at that moment.</summary>
    public UiAsyncCommand ConfirmRestoreCommand { get; private set; } = null!;
    /// <summary>Discards the preview; nothing is changed.</summary>
    public UiAsyncCommand CancelRestoreCommand { get; private set; } = null!;

    private void CreateBackupCommands()
    {
        BackupModel = new(new(false, null, null, null), dispatcher, reportError);
        bool Available() => !closed && watchBackup is not null && watchCommands is not null && backupFiles is not null && !BackupModel.State.IsBusy;
        SaveWatchBackupCommand = new(token => RunBackupAsync(SaveBackupCoreAsync, token, "Ui.WatchBackupSaving"), dispatcher, reportError,
            () => Available() && BackupModel.State.Preview is null);
        OpenWatchBackupCommand = new(token => RunBackupAsync(OpenBackupCoreAsync, token, "Ui.WatchBackupReading"), dispatcher, reportError,
            () => Available() && BackupModel.State.Preview is null);
        ConfirmRestoreCommand = new(token => RunBackupAsync(ConfirmRestoreCoreAsync, token, "Ui.WatchRestoreApplying"), dispatcher, reportError,
            () => Available() && BackupModel.State.Preview is not null);
        CancelRestoreCommand = new(token => RunBackupAsync(CancelRestoreCoreAsync, token), dispatcher, reportError,
            () => Available() && BackupModel.State.Preview is not null);
        BackupModel.PropertyChanged += BackupChanged;
    }

    private async Task SaveBackupCoreAsync(CancellationToken token)
    {
        if (pendingRestore is not null) return;
        try
        {
            var watches = await watchBackup!.ListSubscriptionsAsync(token).ConfigureAwait(false);
            var bytes = WatchBackupJson.Serialize(WatchBackupDocument.FromSubscriptions(watches, backupVersion, clock.GetUtcNow()));
            ThrowIfClosed(); token.ThrowIfCancellationRequested();
            var outcome = await backupFiles!.SaveAsync(bytes, token).ConfigureAwait(false);
            // The action owns any open dialog and the actual write. A completed save survives late cancellation.
            await BackupUpdateAsync(state => state with { IssueKey = outcome switch
            {
                WatchBackupSaveOutcome.Saved => "Ui.WatchBackupSaved",
                WatchBackupSaveOutcome.Canceled => "Ui.WatchBackupSaveCanceled",
                _ => "Ui.WatchBackupSaveFailed",
            } }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await BackupUpdateAsync(state => state with { IssueKey = "Ui.WatchBackupSaveCanceled" }).ConfigureAwait(false);
            throw;
        }
        catch (Exception error) when (error is not ObjectDisposedException)
        {
            // A destination, access or runtime refusal is local to this card; the runtime reports its own storage failures.
            await BackupUpdateAsync(state => state with { IssueKey = "Ui.WatchBackupSaveFailed" }).ConfigureAwait(false);
        }
    }

    private async Task OpenBackupCoreAsync(CancellationToken token)
    {
        if (pendingRestore is not null) return;
        try
        {
            var content = await backupFiles!.OpenAsync(token).ConfigureAwait(false);
            if (content is not { } bytes)
            {
                await BackupUpdateAsync(state => state with { IssueKey = "Ui.WatchRestoreCanceled" }).ConfigureAwait(false);
                return;
            }
            var document = WatchBackupJson.Parse(bytes);
            ThrowIfClosed(); token.ThrowIfCancellationRequested();
            var saved = await watchBackup!.FindSavedAsync(document.Watches.Select(watch => watch.Id).ToArray(), token).ConfigureAwait(false);
            var plan = WatchRestorePlan.Create(document, saved, clock.GetUtcNow());
            pendingRestore = document;
            await BackupUpdateAsync(state => state with { IssueKey = null, Result = null,
                Preview = new(plan.Total, plan.ToAdd.Length, plan.AlreadyPresent, plan.Skipped)
                    { PreviouslyRemoved = plan.PreviouslyRemoved } }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            pendingRestore = null;
            await BackupUpdateAsync(state => state with { IssueKey = "Ui.WatchRestoreCanceled", Preview = null }).ConfigureAwait(false);
            throw;
        }
        catch (WatchBackupFormatException)
        {
            await BackupUpdateAsync(state => state with { IssueKey = "Ui.WatchBackupInvalid" }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not ObjectDisposedException)
        {
            pendingRestore = null;
            await BackupUpdateAsync(state => state with { IssueKey = "Ui.WatchBackupReadFailed", Preview = null }).ConfigureAwait(false);
        }
    }

    private async Task ConfirmRestoreCoreAsync(CancellationToken token)
    {
        var document = pendingRestore;
        if (document is null) return;
        WatchRestorePlan plan;
        try
        {
            // Plan again against the watches saved now; something may have changed since the preview.
            var saved = await watchBackup!.FindSavedAsync(document.Watches.Select(watch => watch.Id).ToArray(), token).ConfigureAwait(false);
            plan = WatchRestorePlan.Create(document, saved, clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            pendingRestore = null;
            await BackupUpdateAsync(state => state with { IssueKey = "Ui.WatchRestoreCanceled", Preview = null }).ConfigureAwait(false);
            throw;
        }
        catch (Exception error) when (error is not ObjectDisposedException)
        {
            await BackupUpdateAsync(state => state with { IssueKey = "Ui.WatchRestoreFailed" }).ConfigureAwait(false);
            return;
        }
        ThrowIfClosed();
        // The runner reports cancellation and refusals as a result; what is known to be added is always shown.
        var result = await WatchRestoreRunner.RestoreAsync(plan, watchCommands!, clock, token).ConfigureAwait(false);
        pendingRestore = null;
        await BackupUpdateAsync(state => state with
        {
            Preview = null, Result = result,
            IssueKey = result.Stop switch
            {
                WatchRestoreStop.Completed => result.Planned == 0 ? "Ui.WatchRestoreNothingToAdd" : "Ui.WatchRestoreDone",
                WatchRestoreStop.Canceled => "Ui.WatchRestoreStopped",
                _ => "Ui.WatchRestorePartial",
            },
        }).ConfigureAwait(false);
    }

    private Task CancelRestoreCoreAsync(CancellationToken token)
    {
        pendingRestore = null;
        return BackupUpdateAsync(state => state with { Preview = null, IssueKey = "Ui.WatchRestoreCanceled" });
    }

    private async Task RunBackupAsync(Func<CancellationToken, Task> operation, CancellationToken token, string? busyKey = null)
    {
        await backupLane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested(); ThrowIfClosed();
            await BackupUpdateAsync(state => state with { IsBusy = true, IssueKey = busyKey, Result = null }).ConfigureAwait(false);
            ThrowIfClosed(); token.ThrowIfCancellationRequested();
            await operation(token).ConfigureAwait(false);
        }
        finally
        {
            try { await BackupUpdateAsync(state => state with { IsBusy = false }).ConfigureAwait(false); }
            finally { backupLane.Release(); }
        }
    }

    private Task BackupUpdateAsync(Func<SettingsBackupState, SettingsBackupState> update) =>
        dispatcher.InvokeAsync(() => BackupModel.Replace(update(BackupModel.State)));

    private void BackupChanged(object? sender, PropertyChangedEventArgs args)
    {
        SaveWatchBackupCommand.NotifyCanExecuteChanged(); OpenWatchBackupCommand.NotifyCanExecuteChanged();
        ConfirmRestoreCommand.NotifyCanExecuteChanged(); CancelRestoreCommand.NotifyCanExecuteChanged();
    }

    private async Task DisposeBackupLaneAsync()
    {
        try
        {
            await Task.WhenAll(SaveWatchBackupCommand.DisposeAsync().AsTask(), OpenWatchBackupCommand.DisposeAsync().AsTask(),
                ConfirmRestoreCommand.DisposeAsync().AsTask(), CancelRestoreCommand.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
        finally { BackupModel.PropertyChanged -= BackupChanged; backupLane.Dispose(); }
    }
}
