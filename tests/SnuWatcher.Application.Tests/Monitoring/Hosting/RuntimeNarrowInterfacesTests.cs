using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Monitoring.Scheduling;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Watches;
using SnuWatcher.Application.Watches.Backup;
using SnuWatcher.Application.Tests.Monitoring.Scheduling;
using Xunit;

namespace SnuWatcher.Application.Tests.Monitoring.Hosting;

public sealed class RuntimeNarrowInterfacesTests
{
    [Fact]
    public async Task NarrowWatchAndProfileViewsUseSameAdmissionReceiptsAndStopBoundary()
    {
        await using var fixture = new InteractiveRuntimeFixture();
        var watches = Assert.IsAssignableFrom<IRuntimeWatchCommands>(fixture.Session);
        var profile = Assert.IsAssignableFrom<IRuntimeRefreshProfile>(fixture.Session);
        await fixture.Session.StartAsync();
        var command = new NewSubscription(Guid.NewGuid(), "통계학", SubscriptionKind.Section,
            [MonitorFixture.Key()], false, null, MonitorFixture.Now);
        var receipt = ScriptedRuntimeMutations.Receipt(command);
        fixture.Mutations.Create = (actual, _) =>
        {
            Assert.Same(command, actual);
            return Task.FromResult(receipt);
        };
        Assert.Same(receipt, await watches.CreateAsync(command));
        Assert.Equal(WatchRefreshDisposition.NotWatched,
            (await watches.RefreshAsync(MonitorFixture.Key())).MonitorResult!.Disposition);
        await Assert.ThrowsAsync<StoreVersionConflictException>(() => watches.ChangeAsync(
            new PauseSubscription(command.Id, receipt.DefinitionRevision, MonitorFixture.Now)));
        Assert.Same(fixture.Session.AppliedRefreshProfile, profile.AppliedRefreshProfile);
        Assert.Same(await profile.SetRefreshProfileAsync(WatchMonitorProfile.Faster, 1), fixture.Session.AppliedRefreshProfile);
        await fixture.Session.StopAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => watches.CreateAsync(command));
        await Assert.ThrowsAsync<InvalidOperationException>(() => profile.SetRefreshProfileAsync(WatchMonitorProfile.Normal, 2));
        Assert.Equal(1, fixture.Mutations.Creates);
        Assert.Null(fixture.Session.Failure);
    }
    [Fact]
    public async Task BackupReadsAndPausedCreateUseTheRuntimeAndReportOnlyStorageFailures()
    {
        await using var fixture = new InteractiveRuntimeFixture();
        var backup = fixture.Session.WatchBackup;
        IRuntimeWatchCommands watches = fixture.Session;
        await fixture.Session.StartAsync();
        Assert.Empty(await backup.ListSubscriptionsAsync());
        Assert.Empty(await backup.FindSavedAsync([Guid.NewGuid()]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => backup.FindSavedAsync(new Guid[WatchBackupLimits.MaximumWatches + 1]));
        var command = new NewSubscription(Guid.NewGuid(), "통계학", SubscriptionKind.Section, [MonitorFixture.Key()], false, null, MonitorFixture.Now);
        var paused = new SubscriptionSnapshot(command.Id, 2, 1, command.Kind, command.Label, WatchStatus.Paused, false, null,
            command.CreatedAtUtc, [new(MonitorFixture.Key(), 0, null)]);
        fixture.Mutations.Change = (change, token) =>
        {
            Assert.Equal(CancellationToken.None, token);
            return Task.FromResult(Assert.IsType<PauseSubscription>(change).Id == command.Id ? paused : null!);
        };
        Assert.Same(paused, await watches.CreatePausedAsync(command));

        fixture.Mutations.Change = (_, _) => throw new StoreVersionConflictException();
        var refused = await Assert.ThrowsAsync<WatchPauseAfterCreateException>(() => watches.CreatePausedAsync(command));
        Assert.Equal(WatchStatus.Active, refused.Created.Status);
        Assert.Null(fixture.Session.Failure);

        fixture.Mutations.Change = (_, _) => throw new IOException("disk");
        await Assert.ThrowsAsync<WatchPauseAfterCreateException>(() => watches.CreatePausedAsync(command));
        Assert.Equal(RuntimeFailureKind.SavedState, fixture.Session.Failure?.Kind);
        await Assert.ThrowsAsync<ArgumentNullException>(() => watches.CreatePausedAsync(null!));
    }
}