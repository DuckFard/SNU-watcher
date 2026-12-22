using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation.Preferences;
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
    private static async Task VerifyWatchBackupUiAsync(RuntimeProfile profile, StudentWindow window, StudentDesktopSession graph,
        WindowsMonitoringHost host, StudentUiValidationSource source, StudentUiWatchBackupFiles files,
        Guid existingId, List<StudentUiCapture> captures, CancellationToken token)
    {
        _stage = "watch_backup";
        await NavigateAsync(window, graph, StudentPage.Settings, token);
        await ClickLanguageAsync(window, graph, UiLanguage.English, token);
        var settings = graph.Settings;
        var requests = source.Calls;
        var removed = new List<SubscriptionSnapshot>();
        for (var index = 1; index <= 8; index++)
        {
            var draft = new NewSubscription(Guid.NewGuid(), $"Removed watch {index} (Demo)", SubscriptionKind.Group,
                [StudentUiValidationSource.Key012, StudentUiValidationSource.Key013], false, null, DateTimeOffset.UtcNow);
            removed.Add(await host.WatchCommands.CreatePausedAsync(draft, token));
        }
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

        var removedEntries = removed.Select(watch => replacement.Watches.Single(entry => entry.Id == watch.Id)).ToArray();
        foreach (var watch in removed)
            await host.WatchCommands.ChangeAsync(new RemoveSubscription(watch.Id, watch.DefinitionRevision, DateTimeOffset.UtcNow), token);

        var fixture = new WatchBackupEntry(Guid.NewGuid(), "Restored watch (Demo)", SubscriptionKind.Section,
            [StudentUiValidationSource.Key012], true, null, WatchBackupStatus.Paused);
        var restore = WatchBackupJson.Serialize(new(saved.ApplicationVersion, saved.ExportedAtUtc, [original, fixture, .. removedEntries]));
        await WatchBackupFiles.SaveAsync(files.RestorePath, restore, token);
        await RequireReachableAsync(BoundButton(window, settings.OpenWatchBackupCommand), window, "ui_watch_backup_open_unreachable");
        await InvokeCommandAsync(window, settings.OpenWatchBackupCommand, token);
        Require(settings.BackupModel.State.Preview is { ToAdd: 1, AlreadyPresent: 1, Skipped: 0 } preview
            && preview.Total == 2 + removed.Count
            && preview.PreviouslyRemoved.Select(entry => entry.Id).SequenceEqual(removed.Select(watch => watch.Id)),
            "ui_watch_backup_preview_invalid");
        await InvokeCommandAsync(window, settings.CancelRestoreCommand, token);
        Require(settings.BackupModel.State.Preview is null && settings.BackupModel.State.IssueKey == "Ui.WatchRestoreCanceled"
            && (await host.WatchBackup.FindSavedAsync([fixture.Id], token)).IsEmpty, "ui_watch_backup_cancel_changed_watches");

        await InvokeCommandAsync(window, settings.OpenWatchBackupCommand, token);
        await VerifyRemovedWatchesUiAsync(window, korean: false);
        captures.Add(await CaptureAsync(profile, window, "ui-restore-preview-en.png", false, token));
        await ClickLanguageAsync(window, graph, UiLanguage.Korean, token);
        await VerifyRemovedWatchesUiAsync(window, korean: true, BoundButton(window, settings.ConfirmRestoreCommand),
            BoundButton(window, settings.CancelRestoreCommand));
        captures.Add(await CaptureAsync(profile, window, "ui-restore-preview-ko.png", false, token));

        await InvokeCommandAsync(window, settings.ConfirmRestoreCommand, token);
        var restored = (await host.WatchBackup.ListSubscriptionsAsync(token)).Single(watch => watch.Id == fixture.Id);
        var savedStatuses = await host.WatchBackup.FindSavedAsync(removed.Select(watch => watch.Id).ToArray(), token);
        Require(settings.BackupModel.State.Result is { Added: 1, Stop: WatchRestoreStop.Completed } result
            && result.PreviouslyRemoved.Select(entry => entry.Id).SequenceEqual(removed.Select(watch => watch.Id))
            && savedStatuses.Count == removed.Count && savedStatuses.Values.All(status => status == WatchStatus.Removed)
            && restored.Status == WatchStatus.Paused && restored.InitialNoticeEnabled
            && restored.Members.Single().Key == StudentUiValidationSource.Key012
            && files.SaveIntents == 2 && files.OpenIntents == 2 && source.Calls == requests, "ui_watch_backup_restore_invalid");
        await VerifyRemovedWatchesUiAsync(window, korean: true);
        captures.Add(await CaptureAsync(profile, window, "ui-restore-result-ko.png", false, token));
        await ClickLanguageAsync(window, graph, UiLanguage.English, token);
        await VerifyRemovedWatchesUiAsync(window, korean: false);
        captures.Add(await CaptureAsync(profile, window, "ui-restore-result-en.png", false, token));
        await ClickLanguageAsync(window, graph, UiLanguage.Korean, token);
    }

    private static async Task VerifyRemovedWatchesUiAsync(StudentWindow window, bool korean, params Button[] actions)
    {
        var width = window.Width;
        var height = window.Height;
        var minWidth = window.MinWidth;
        var minHeight = window.MinHeight;
        // Model the usable areas of a 1280x800 display at 200% and 150% without changing the host display settings.
        try
        {
            foreach (var (workWidth, workHeight) in new[] { (640, 352), (853, 485) })
            {
                window.MinWidth = window.Width = workWidth;
                window.MinHeight = window.Height = workHeight;
                await PumpUiAsync(window);
                var heading = Named<TextBlock>(window, "PreviouslyRemovedHeading");
                var guidance = Named<TextBlock>(window, "WatchRestoreAddAgain");
                var list = Named<ListBox>(window, "PreviouslyRemovedWatches");
                var title = korean ? "이전에 삭제함 (삭제 상태 유지)" : "Previously removed (kept removed)";
                var tip = korean ? "이 분반을 다시 지켜보려면 강좌 찾기에서 검색하여 새 관심 강좌로 추가하세요."
                    : "To watch these sections again, look them up in Find courses and add them as a new watch.";
                Require(heading.Text == title && guidance.Text == tip && new ListBoxAutomationPeer(list).GetName() == title,
                    "ui_watch_backup_removed_text_missing");
                await RequireRestoreTextAsync(window, "ui_watch_backup_guidance_unreachable",
                    "ui_watch_backup_heading_unreachable");
                await RequireReachableAsync(list, window, "ui_watch_backup_removed_list_unreachable");

                var last = list.Items.Count - 1;
                var firstText = "Removed watch 1 (Demo) — F32.102(012), F32.102(013)";
                var lastText = "Removed watch 8 (Demo) — F32.102(012), F32.102(013)";
                Require(list.Items.Count == 8 && Equals(list.Items[0], firstText) && Equals(list.Items[last], lastText),
                    "ui_watch_backup_removed_list_invalid");
                list.ScrollIntoView(list.Items[0]);
                await PumpUiAsync(window);
                var first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
                Require(first.Focus(), "ui_watch_backup_first_row_unreachable");
                var input = PresentationSource.FromVisual(window) ?? throw new InvalidOperationException("ui_input_source_missing");
                first.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, input, Environment.TickCount, Key.End)
                    { RoutedEvent = Keyboard.KeyDownEvent });
                await PumpUiAsync(window);
                Require(list.ItemContainerGenerator.ContainerFromIndex(last) is ListBoxItem item && item.IsKeyboardFocused
                    && UIElementAutomationPeer.CreatePeerForElement(item)?.GetName() == lastText
                    && Visuals<TextBlock>(item).Any(row => row.Text == lastText && IsRenderedTextVisible(row, window, allowWrap: true)),
                    "ui_watch_backup_last_row_unreachable");
                foreach (var action in actions)
                    await RequireReachableAsync(action, window, "ui_watch_backup_action_unreachable");
            }
        }
        finally
        {
            window.MinWidth = minWidth;
            window.MinHeight = minHeight;
            window.Width = width;
            window.Height = height;
            await PumpUiAsync(window);
        }
    }

    private static async Task RequireRestoreTextAsync(StudentWindow window, string guidanceCode, string headingCode)
    {
        Named<Border>(window, "WatchBackupCard").BringIntoView();
        await PumpUiAsync(window);

        var guidance = Named<TextBlock>(window, "WatchRestoreAddAgain");
        guidance.BringIntoView();
        await PumpUiAsync(window);
        Require(IsRenderedTextVisible(guidance, window, allowWrap: true), guidanceCode);

        var heading = Named<TextBlock>(window, "PreviouslyRemovedHeading");
        heading.BringIntoView();
        await PumpUiAsync(window);
        Require(IsRenderedTextVisible(heading, window, allowWrap: true), headingCode);
    }
}
