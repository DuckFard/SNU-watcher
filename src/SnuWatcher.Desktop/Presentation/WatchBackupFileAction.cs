using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using SnuWatcher.Application.Watches.Backup;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Presentation.Settings;

namespace SnuWatcher.Desktop.Presentation;

/// <summary>Explicit file choices for watch backups. Each modal dialog remains owned until dismissed; cancellation never abandons its UI task.</summary>
internal sealed class WatchBackupFileAction(IUiDispatcher dispatcher) : IWatchBackupFileAction
{
    private const string Filter = "JSON (*.json)|*.json";

    public async Task<WatchBackupSaveOutcome> SaveAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        string? selected = null;
        await dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new SaveFileDialog
            {
                Title = Text("Ui.WatchBackupSave", "Save watches to a file"),
                Filter = Filter, DefaultExt = ".json", AddExtension = true,
                FileName = "snu-watcher-watches.json", OverwritePrompt = true, CheckPathExists = true,
            };
            if (dialog.ShowDialog() == true) selected = dialog.FileName;
        }, cancellationToken).ConfigureAwait(false);
        // Windows' modal dialog cannot be canceled by a token. Wait for dismissal, then decide honestly.
        if (selected is null || cancellationToken.IsCancellationRequested) return WatchBackupSaveOutcome.Canceled;
        return await WatchBackupFiles.SaveAsync(selected, content, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ReadOnlyMemory<byte>?> OpenAsync(CancellationToken cancellationToken = default)
    {
        string? selected = null;
        await dispatcher.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new OpenFileDialog
            {
                Title = Text("Ui.WatchBackupRestore", "Restore watches from a file"),
                Filter = Filter, DefaultExt = ".json", CheckFileExists = true, CheckPathExists = true, Multiselect = false,
            };
            if (dialog.ShowDialog() == true) selected = dialog.FileName;
        }, cancellationToken).ConfigureAwait(false);
        if (selected is null || cancellationToken.IsCancellationRequested) return default;
        return await WatchBackupFiles.ReadAsync(selected, cancellationToken).ConfigureAwait(false);
    }

    private static string Text(string key, string fallback) =>
        (System.Windows.Application.Current.TryFindResource(key) as string)?.TrimEnd('…') ?? fallback;
}
