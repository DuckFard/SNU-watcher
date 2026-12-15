using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Watches.Backup;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Windows.Hosting;
using SnuWatcher.Windows.Presentation.Settings;
using SnuWatcher.Windows.Presentation.Shell;

namespace SnuWatcher.Desktop.Runtime;

internal sealed class StudentUiWatchBackupFiles(RuntimeProfile profile) : IWatchBackupFileAction
{
    public string ExportPath { get; } = Path.Combine(profile.DirectoryPath, "ui-watches-export.json");
    public string RestorePath { get; } = Path.Combine(profile.DirectoryPath, "ui-watches-restore.json");
    public int SaveIntents { get; private set; }
    public int OpenIntents { get; private set; }

    public Task<WatchBackupSaveOutcome> SaveAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        profile.ValidateExisting();
        SaveIntents++;
        return WatchBackupFiles.SaveAsync(ExportPath, content, cancellationToken);
    }

    public async Task<ReadOnlyMemory<byte>?> OpenAsync(CancellationToken cancellationToken = default)
    {
        profile.ValidateExisting();
        OpenIntents++;
        return await WatchBackupFiles.ReadAsync(RestorePath, cancellationToken);
    }
}

internal static partial class StudentUiValidation
{
    private static async Task VerifyWatchBackupUiAsync(StudentWindow window, StudentDesktopSession graph,
        WindowsMonitoringHost host, StudentUiValidationSource source, StudentUiWatchBackupFiles files,
        Guid existingId, CancellationToken token)
    {
        _stage = "watch_backup";
        await NavigateAsync(window, graph, StudentPage.Settings, token);
        var settings = graph.Settings;
        var requests = source.Calls;
        await RequireReachableAsync(BoundButton(window, settings.SaveWatchBackupCommand), window, "ui_watch_backup_save_unreachable");
        await InvokeCommandAsync(window, settings.SaveWatchBackupCommand, token);
        Require(settings.BackupModel.State.IssueKey == "Ui.WatchBackupSaved", "ui_watch_backup_save_failed");
        var bytes = await WatchBackupFiles.ReadAsync(files.ExportPath, token);
        var saved = WatchBackupJson.Parse(bytes);
        var original = saved.Watches.Single(watch => watch.Id == existingId);
        Require(original.Kind == SubscriptionKind.Group && original.Sections.Contains(StudentUiValidationSource.Key012),
            "ui_watch_backup_export_invalid");

        await File.WriteAllTextAsync(files.ExportPath, "{}", token);
        await InvokeCommandAsync(window, settings.SaveWatchBackupCommand, token);
        Require(settings.BackupModel.State.IssueKey == "Ui.WatchBackupSaved", "ui_watch_backup_replace_failed");
        var replacement = WatchBackupJson.Parse(await WatchBackupFiles.ReadAsync(files.ExportPath, token));
        Require(replacement.Watches.Any(watch => watch.Id == existingId), "ui_watch_backup_replacement_invalid");

        var fixture = new WatchBackupEntry(Guid.NewGuid(), "Restored watch (Demo)", SubscriptionKind.Section,
            [StudentUiValidationSource.Key012], true, null, WatchBackupStatus.Paused);
        var restore = WatchBackupJson.Serialize(new(saved.ApplicationVersion, saved.ExportedAtUtc, [original, fixture]));
        await WatchBackupFiles.SaveAsync(files.RestorePath, restore, token);
        await RequireReachableAsync(BoundButton(window, settings.OpenWatchBackupCommand), window, "ui_watch_backup_open_unreachable");
        await InvokeCommandAsync(window, settings.OpenWatchBackupCommand, token);
        Require(settings.BackupModel.State.Preview == new WatchRestorePreview(2, 1, 1, 0), "ui_watch_backup_preview_invalid");
        await InvokeCommandAsync(window, settings.CancelRestoreCommand, token);
        Require(settings.BackupModel.State.Preview is null && settings.BackupModel.State.IssueKey == "Ui.WatchRestoreCanceled"
            && (await host.WatchBackup.FindSavedAsync([fixture.Id], token)).IsEmpty, "ui_watch_backup_cancel_changed_watches");

        await InvokeCommandAsync(window, settings.OpenWatchBackupCommand, token);
        await RequireReachableAsync(BoundButton(window, settings.ConfirmRestoreCommand), window, "ui_watch_backup_confirm_unreachable");
        await InvokeCommandAsync(window, settings.ConfirmRestoreCommand, token);
        var restored = (await host.WatchBackup.ListSubscriptionsAsync(token)).Single(watch => watch.Id == fixture.Id);
        Require(settings.BackupModel.State.Result is { Added: 1, Stop: WatchRestoreStop.Completed }
            && restored.Status == WatchStatus.Paused && restored.InitialNoticeEnabled
            && restored.Members.Single().Key == StudentUiValidationSource.Key012
            && files.SaveIntents == 2 && files.OpenIntents == 2 && source.Calls == requests, "ui_watch_backup_restore_invalid");
    }
}
