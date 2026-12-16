using System.Collections.Immutable;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Watches.Backup;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Presentation.Settings;
using SnuWatcher.Windows.Tests.Presentation.Common;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Settings;

public sealed class SettingsBackupTests
{
    [Theory]
    [InlineData(WatchBackupSaveOutcome.Saved, "Ui.WatchBackupSaved")]
    [InlineData(WatchBackupSaveOutcome.Canceled, "Ui.WatchBackupSaveCanceled")]
    [InlineData(null, "Ui.WatchBackupSaveFailed")]
    public async Task SaveStaysBusyThroughTheFileActionAndReportsItsResult(WatchBackupSaveOutcome? outcome, string status)
    {
        await using var dispatcher = new DedicatedUiDispatcher();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<WatchBackupSaveOutcome> SaveAsync(ReadOnlyMemory<byte> bytes, CancellationToken _)
        {
            Assert.Equal(new Version(1, 2), WatchBackupJson.Parse(bytes).ApplicationVersion);
            entered.SetResult();
            await release.Task;
            return outcome ?? throw new IOException("private path");
        }
        await using var model = CreateModel(dispatcher, new BackupPorts { Save = SaveAsync });
        var saving = model.SaveWatchBackupCommand.ExecuteAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(model.BackupModel.State.IsBusy);
            Assert.Equal("Ui.WatchBackupSaving", model.BackupModel.State.IssueKey);
            Assert.False(model.OpenWatchBackupCommand.CanExecute(null));
        }
        finally { release.SetResult(); }
        Assert.Equal(UiCommandOutcome.Completed, await saving);
        Assert.False(model.BackupModel.State.IsBusy);
        Assert.Equal(status, model.BackupModel.State.IssueKey);
    }

    [Fact]
    public async Task OpeningPreviewsAllCategoriesAndCancelDoesNotWrite()
    {
        await using var dispatcher = new DedicatedUiDispatcher();
        var existing = Entry();
        var removed = Entry(label: "Old course");
        var ports = new BackupPorts
        {
            Known = ImmutableDictionary<Guid, WatchStatus>.Empty.Add(existing.Id, WatchStatus.Active).Add(removed.Id, WatchStatus.Removed),
            Content = File(existing, Entry(), Entry(expired: true), removed),
        };
        await using var model = CreateModel(dispatcher, ports);
        await model.OpenWatchBackupCommand.ExecuteAsync();
        var preview = Assert.IsType<WatchRestorePreview>(model.BackupModel.State.Preview);
        Assert.Equal((4, 1, 1, 1), (preview.Total, preview.ToAdd, preview.AlreadyPresent, preview.Skipped));
        AssertRemovedEntry(removed, Assert.Single(preview.PreviouslyRemoved));
        Assert.Empty(ports.Created);
        Assert.False(model.SaveWatchBackupCommand.CanExecute(null));
        await model.CancelRestoreCommand.ExecuteAsync();
        Assert.Null(model.BackupModel.State.Preview);
        Assert.False(model.ConfirmRestoreCommand.CanExecute(null));
        Assert.Equal("Ui.WatchRestoreCanceled", model.BackupModel.State.IssueKey);
        Assert.Empty(ports.Created);
    }

    [Theory]
    [InlineData(null, "Ui.WatchRestoreCanceled")]
    [InlineData("{}", "Ui.WatchBackupInvalid")]
    public async Task CancelingThePickerOrOpeningInvalidContentLeavesNoPreview(string? json, string status)
    {
        await using var dispatcher = new DedicatedUiDispatcher();
        var ports = new BackupPorts { Content = json is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(System.Text.Encoding.UTF8.GetBytes(json)) };
        await using var model = CreateModel(dispatcher, ports);
        await model.OpenWatchBackupCommand.ExecuteAsync();
        Assert.Equal(status, model.BackupModel.State.IssueKey);
        Assert.Null(model.BackupModel.State.Preview);
        Assert.Empty(ports.Created);
    }

    [Fact]
    public async Task ConfirmNamesWatchesRemovedSinceThePreview()
    {
        await using var dispatcher = new DedicatedUiDispatcher();
        var nowRemoved = Entry(label: "Just removed");
        var alreadyRemoved = Entry(label: "Removed before preview");
        var added = Entry();
        var ports = new BackupPorts
        {
            Content = File(nowRemoved, alreadyRemoved, added),
            Known = ImmutableDictionary<Guid, WatchStatus>.Empty
                .Add(nowRemoved.Id, WatchStatus.Active).Add(alreadyRemoved.Id, WatchStatus.Removed),
        };
        await using var model = CreateModel(dispatcher, ports);
        await model.OpenWatchBackupCommand.ExecuteAsync();
        var preview = Assert.IsType<WatchRestorePreview>(model.BackupModel.State.Preview);
        Assert.Equal(1, preview.AlreadyPresent);
        AssertRemovedEntry(alreadyRemoved, Assert.Single(preview.PreviouslyRemoved));

        ports.Known = ports.Known.SetItem(nowRemoved.Id, WatchStatus.Removed);
        await model.ConfirmRestoreCommand.ExecuteAsync();

        Assert.Equal(added.Id, Assert.Single(ports.Created).Id);
        var result = Assert.IsType<WatchRestoreResult>(model.BackupModel.State.Result);
        Assert.Equal((1, 1, WatchRestoreStop.Completed), (result.Planned, result.Added, result.Stop));
        Assert.Collection(result.PreviouslyRemoved, entry => AssertRemovedEntry(nowRemoved, entry),
            entry => AssertRemovedEntry(alreadyRemoved, entry));
        Assert.Equal("Ui.WatchRestoreDone", model.BackupModel.State.IssueKey);
        Assert.Null(model.BackupModel.State.Preview);
    }

    [Fact]
    public async Task UnexpectedRestoreFailureClearsThePreviewAndShowsConfirmedAdditions()
    {
        await using var dispatcher = new DedicatedUiDispatcher();
        var added = Entry();
        var failed = Entry();
        var ports = new BackupPorts { Content = File(added, failed), Failed = failed.Id };
        await using var model = CreateModel(dispatcher, ports);
        await model.OpenWatchBackupCommand.ExecuteAsync();
        Assert.Equal(new WatchRestorePreview(2, 2, 0, 0), model.BackupModel.State.Preview);

        await model.ConfirmRestoreCommand.ExecuteAsync();

        Assert.Equal(added.Id, Assert.Single(ports.Created).Id);
        Assert.Null(model.BackupModel.State.Preview);
        Assert.Equal("Ui.WatchRestorePartial", model.BackupModel.State.IssueKey);
        Assert.Equal(new WatchRestoreResult(2, 1, 0, WatchRestoreStop.Failed), model.BackupModel.State.Result);
    }

    [Fact]
    public async Task RestoreShowsTheLimitMessageAndCountAndAddsTheRemainingWatch()
    {
        await using var dispatcher = new DedicatedUiDispatcher();
        var refused = Entry();
        var added = Entry();
        var ports = new BackupPorts { Content = File(refused, added), AtSectionLimit = refused.Id };
        await using var model = CreateModel(dispatcher, ports);
        await model.OpenWatchBackupCommand.ExecuteAsync();
        await model.ConfirmRestoreCommand.ExecuteAsync();

        Assert.Equal(added.Id, Assert.Single(ports.Created).Id);
        Assert.Equal(new WatchRestoreResult(2, 1, 1, WatchRestoreStop.Completed), model.BackupModel.State.Result);
        Assert.Equal("Ui.ActiveSectionLimit", model.BackupModel.State.RefusalMessageKey);
    }

    [Fact]
    public async Task StopClosesAdmissionAndRetainsAnOwnedWriteUntilItCompletes()
    {
        await using var dispatcher = new DedicatedUiDispatcher();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ports = new BackupPorts { Save = async (_, _) => { entered.SetResult(); await release.Task; return WatchBackupSaveOutcome.Saved; } };
        await using var model = CreateModel(dispatcher, ports);
        var saving = model.SaveWatchBackupCommand.ExecuteAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = model.DisposeAsync().AsTask();
        try
        {
            foreach (var command in new[] { model.SaveWatchBackupCommand, model.OpenWatchBackupCommand,
                model.ConfirmRestoreCommand, model.CancelRestoreCommand })
                Assert.False(command.CanExecute(null));
            Assert.False(stopping.IsCompleted);
        }
        finally { release.SetResult(); }
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        await saving;
        Assert.Equal("Ui.WatchBackupSaved", model.BackupModel.State.IssueKey);
    }

    private static SettingsViewModel CreateModel(IUiDispatcher dispatcher, BackupPorts ports) =>
        new(new SettingsStore(), new SettingsProfile(), dispatcher, new SettingsClock(),
            watchBackup: ports, watchCommands: ports, backupFiles: ports, applicationVersion: new Version(1, 2));

    private static WatchBackupEntry Entry(bool expired = false, string label = "Fixture") =>
        new(Guid.NewGuid(), label, SubscriptionKind.Section, [new SectionKey(2026, "W", "01", "722.451", "012", "00")],
            true, expired ? new DateOnly(2026, 10, 31) : null, WatchBackupStatus.Active);

    private static void AssertRemovedEntry(WatchBackupEntry expected, WatchBackupEntry actual)
    {
        Assert.Equal((expected.Id, expected.Label), (actual.Id, actual.Label));
        Assert.Equal(expected.Sections.ToArray(), actual.Sections.ToArray());
    }

    private static ReadOnlyMemory<byte> File(params WatchBackupEntry[] entries) =>
        WatchBackupJson.Serialize(new(new Version(1, 2), SettingsClock.Now, entries));

    private sealed class BackupPorts : IWatchBackupFileAction, IRuntimeWatchBackup, IRuntimeWatchCommands
    {
        public ReadOnlyMemory<byte>? Content { get; init; }
        public Guid? Failed { get; init; }
        public Guid? AtSectionLimit { get; init; }
        public ImmutableDictionary<Guid, WatchStatus> Known { get; set; } = ImmutableDictionary<Guid, WatchStatus>.Empty;
        public ImmutableArray<NewSubscription> Created { get; private set; } = [];
        public Func<ReadOnlyMemory<byte>, CancellationToken, Task<WatchBackupSaveOutcome>>? Save { get; init; }
        public Task<WatchBackupSaveOutcome> SaveAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
            Save!(content, cancellationToken);
        public Task<ReadOnlyMemory<byte>?> OpenAsync(CancellationToken cancellationToken = default) => Task.FromResult(Content);
        public Task<ImmutableArray<SubscriptionSnapshot>> ListSubscriptionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ImmutableArray<SubscriptionSnapshot>.Empty);
        public Task<ImmutableDictionary<Guid, WatchStatus>> FindSavedAsync(IReadOnlyCollection<Guid> ids,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ids.Where(Known.ContainsKey).ToImmutableDictionary(id => id, id => Known[id]));
        public Task<SubscriptionSnapshot> CreateAsync(NewSubscription command, CancellationToken cancellationToken = default)
        {
            if (command.Id == AtSectionLimit) throw new ActiveSectionLimitException();
            if (command.Id == Failed) throw new IOException("storage failure");
            Created = Created.Add(command);
            return Task.FromResult(new SubscriptionSnapshot(command.Id, 1, 1, command.Kind, command.Label, WatchStatus.Active,
                command.InitialNoticeEnabled, command.Expiry, command.CreatedAtUtc, command.Sections.Select(key => new MemberSnapshot(key, 0, null))));
        }
        public Task<SubscriptionSnapshot> CreatePausedAsync(NewSubscription command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<SubscriptionSnapshot> ChangeAsync(SubscriptionChange command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OwnedRefreshResult> RefreshAsync(SectionKey key, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
