using System.Collections.Immutable;
using System.Diagnostics;
using SnuWatcher.Application.Delivery;
using SnuWatcher.Application.Delivery.Batches;
using SnuWatcher.Application.Migration;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Monitoring.Scheduling;
using SnuWatcher.Application.Monitoring.SourcePolicy;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Sources;
using SnuWatcher.Application.Watches.Backup;
using SnuWatcher.Core;
using SnuWatcher.Infrastructure.Persistence;
using SnuWatcher.Integration.Tests.Persistence;
using Xunit;

namespace SnuWatcher.Integration.Tests;

public sealed class MonitoringRuntimeSessionTests
{
    [Fact]
    public async Task EmptySessionMakesNoSourceCallsAndLeavesInjectedResourcesOwnedByCaller()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        var channel = new AlertChannel();
        var session = Session(fixture, source, channel, clock, gate);
        await session.StartAsync();
        await UntilAsync(() => Task.FromResult(session.LatestSnapshot is not null));

        Assert.Equal(0, source.CatalogCalls);
        Assert.Equal(0, source.SearchCalls);
        Assert.Equal(0, source.DetailCalls);
        Assert.Empty(channel.Envelopes);
        var stop = session.StopAsync();
        Assert.Same(stop, session.StopAsync());
        Assert.True((await stop.WaitAsync(Timeout)).IsFinalized);
        Assert.Equal(RuntimeSessionState.Stopped, session.State);
        Assert.Null(session.Failure);
        await session.DisposeAsync();
        Assert.Equal(0, source.DisposeCount);
        Assert.Empty(await fixture.Store.ListSubscriptionsAsync(default));
        Assert.True(gate.Wait(0));
        gate.Release();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OverLimitPersistedWatchesKeepMonitoringAtStartupAndAfterClockCorrection(bool atStartup)
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var expiry = WatchExpiry.FromLocalDate(new DateOnly(2026, 11, 1));
        var older = await fixture.Store.CreateSubscriptionAsync(fixture.NewSection(StoreFixture.Key(course: "OLDER"), expiry: expiry));
        fixture.Clock.Set(expiry.ExclusiveUtc);
        var keys = Enumerable.Range(0, PersistenceLimits.MaxSections)
            .Select(index => StoreFixture.Key((index % 1000).ToString("D3", System.Globalization.CultureInfo.InvariantCulture), $"TEST.{index / 1000}"));
        await fixture.Store.CreateSubscriptionAsync(new(Guid.NewGuid(), "Group", SubscriptionKind.Group, keys, true, null, fixture.Clock.GetUtcNow()));
        if (atStartup)
        {
            fixture.Clock.Set(expiry.ExclusiveUtc.AddSeconds(-1));
            await fixture.ReopenAsync();
        }

        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var pendingRead = new TaskCompletionSource<SourceRead<CourseSearchData>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source(fixture.Store, clock) { Handler = (_, token) => pendingRead.Task.WaitAsync(token) };
        await using var session = Session(fixture, source, new AlertChannel(), clock, gate);
        await session.StartAsync();

        if (!atStartup)
        {
            await UntilAsync(() => Task.FromResult(session.LatestSnapshot?.Queries.Sum(query => query.Scope.Length) == PersistenceLimits.MaxSections));
            fixture.Clock.Set(expiry.ExclusiveUtc.AddSeconds(-1));
            Assert.True(session.Wake());
        }

        var revived = Assert.Single(older.Members).Key;
        await UntilAsync(() => Task.FromResult(session.Failure is not null
            || session.LatestSnapshot?.Queries.Any(query => query.Scope.Contains(revived)) == true));
        Assert.Null(session.Failure);
        Assert.Equal(RuntimeSessionState.Running, session.State);
        var limited = session.LatestSnapshot!;
        Assert.Equal("watch_plan_limit_exceeded", limited.ReasonCode);
        Assert.Equal(PersistenceLimits.MaxSections, limited.Queries.Sum(query => query.Scope.Length));
        Assert.DoesNotContain(limited.Queries.SelectMany(query => query.Scope), key => key == StoreFixture.Key("999", "TEST.1"));
        await session.ChangeAsync(new PauseSubscription(older.Id, older.DefinitionRevision, fixture.Clock.GetUtcNow()));
        await UntilAsync(() => Task.FromResult(session.LatestSnapshot is { ReasonCode: null } snapshot
            && snapshot.Queries.Sum(query => query.Scope.Length) == PersistenceLimits.MaxSections));
        Assert.True((await session.StopAsync()).IsFinalized);
    }

    [Fact]
    public async Task StartupRecoveryCompletesBeforeAnyNewSubmissionAndKeepsTheExistingBatchKey()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var key = StoreFixture.Key();
        await fixture.AddAsync(key);
        await fixture.ObserveAsync(key, 119);
        var old = await StoreBatchBehaviorTests.ReserveAsync(fixture, key);
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        var channel = new AlertChannel { Handler = async (envelope, _) =>
        {
            Assert.DoesNotContain(await fixture.Store.ReadUnresolvedAttemptsAsync(null, 100, default), row => row.AttemptId == old.AttemptId);
            var covered = Assert.Single(await fixture.Store.ReadBatchAttemptCoverageAsync(envelope.AttemptId, 0, 100, default));
            Assert.Equal(1, covered.AttemptsBefore);
            return new BatchChannelResult(BatchChannelOutcome.OsAccepted);
        } };
        await using var session = Session(fixture, source, channel, clock, gate);

        await session.StartAsync();
        await UntilAsync(async () => channel.Envelopes.Length == 1 && (await fixture.Store.ReadPendingDeliveriesAsync(10, default)).IsEmpty);

        Assert.Equal(old.Envelope.NativeDedupeKey, channel.Envelopes[0].NativeDedupeKey);
        Assert.True((await session.StopAsync()).IsFinalized);
    }

    [Fact]
    public async Task RetryableNativeFailureDoesNotStopPollingOrBecomeRuntimeFatalState()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        await fixture.AddAsync(StoreFixture.Key());
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        var channel = new AlertChannel { Handler = (_, _) => Task.FromResult(new BatchChannelResult(BatchChannelOutcome.RetryableFailure)) };
        await using var session = Session(fixture, source, channel, clock, gate);
        await session.StartAsync();
        await UntilAsync(() => Task.FromResult(channel.Envelopes.Length >= 1));

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(session.Wake());
        await UntilAsync(() => Task.FromResult(source.SearchCalls >= 2));

        Assert.Equal(RuntimeSessionState.Running, session.State);
        Assert.Null(session.Failure);
        Assert.False(session.FailureTask.IsCompleted);
        Assert.True((await session.StopAsync()).IsFinalized);
    }

    [Fact]
    public async Task SlowDriverDoesNotHoldPollingAndStopCancelsMonitorBeforeDriverCompletes()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        await fixture.AddAsync(StoreFixture.Key());
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        var searching = NewSignal();
        var sourceCanceled = NewSignal();
        var never = new TaskCompletionSource<SourceRead<CourseSearchData>>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Handler = async (query, token) =>
        {
            if (source.SearchCalls == 1) return await source.RowsAsync(query, token);
            searching.TrySetResult();
            try { return await never.Task.WaitAsync(token); }
            catch (OperationCanceledException) { sourceCanceled.TrySetResult(); throw; }
        };
        var sending = NewSignal();
        var driver = new TaskCompletionSource<BatchChannelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new AlertChannel { Handler = (_, _) => { sending.TrySetResult(); return driver.Task; } };
        await using var session = Session(fixture, source, channel, clock, gate);
        await session.StartAsync();
        await sending.Task.WaitAsync(Timeout);
        clock.Advance(TimeSpan.FromSeconds(31));
        session.Wake();
        await searching.Task.WaitAsync(Timeout);

        var stop = session.StopAsync();
        await sourceCanceled.Task.WaitAsync(Timeout);
        Assert.False(stop.IsCompleted);
        Assert.False(session.Wake());
        driver.SetResult(new BatchChannelResult(BatchChannelOutcome.OsAccepted));
        Assert.True((await stop.WaitAsync(Timeout)).IsFinalized);
        Assert.Single(channel.Envelopes);
    }

    [Fact]
    public async Task FailedKnownResultStopsActorsRetainsResourcesAndFinalizationRetriesExactCommandWithoutNewSend()
    {
        var fault = false;
        await using var fixture = await StoreFixture.CreateAsync(stage =>
        {
            if (fault && stage == SqliteStoreWriteStage.BatchResult) throw new IOException("private result store failure");
        });
        await fixture.AddAsync(StoreFixture.Key());
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        var channel = new AlertChannel();
        var batches = new RecordingBatches(fixture.Store);
        var session = Session(fixture, source, channel, clock, gate, batches: batches);
        fault = true;
        await session.StartAsync();
        var failure = await session.FailureTask.WaitAsync(Timeout);
        Assert.Equal(RuntimeFailureKind.SavedState, failure.Kind);
        var blocked = await session.StopAsync().WaitAsync(Timeout);
        Assert.Equal(RuntimeSessionStopDisposition.Blocked, blocked.Disposition);
        Assert.Single(blocked.PendingKnownSections);
        Assert.Equal(RuntimeSessionState.StopBlocked, session.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        var searches = source.SearchCalls;
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(session.Wake());
        Assert.Equal(searches, source.SearchCalls);
        Assert.Equal(0, source.DisposeCount);
        Assert.Equal(0, Assert.Single(await fixture.Store.ReadPendingDeliveriesAsync(10, default)).Attempts);
        fault = false;

        var firstRetry = session.RetryFinalizeStopAsync();
        var secondRetry = session.RetryFinalizeStopAsync();
        Assert.True((await firstRetry.WaitAsync(Timeout)).IsFinalized);
        Assert.True((await secondRetry.WaitAsync(Timeout)).IsFinalized);
        Assert.All(batches.Commands, command => Assert.Same(batches.Commands[0], command));
        Assert.Single(channel.Envelopes);
        Assert.Empty(await fixture.Store.ReadPendingDeliveriesAsync(10, default));
        Assert.Equal(RuntimeSessionState.Stopped, session.State);
        await session.DisposeAsync();
        Assert.True(gate.Wait(0));
        gate.Release();
    }

    [Fact]
    public async Task AdmittedMutationCanCommitLateButShutdownDrainsItAndRejectsFurtherCommands()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        await using var session = Session(fixture, source, new AlertChannel(), clock, gate, options: new(maxAdmittedCommands: 1));
        await session.StartAsync();
        await UntilAsync(() => Task.FromResult(session.LatestSnapshot is not null));
        await gate.WaitAsync();
        var mutation = session.CreateAsync(fixture.NewSection(StoreFixture.Key(), initialNotice: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CreateAsync(fixture.NewSection(StoreFixture.Key("013"))));
        var stop = session.StopAsync();
        Assert.False(stop.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CreateAsync(fixture.NewSection(StoreFixture.Key("014"))));
        gate.Release();

        var committed = await mutation.WaitAsync(Timeout);
        Assert.True((await stop.WaitAsync(Timeout)).IsFinalized);
        Assert.Equal(committed.Id, Assert.Single(await fixture.Store.ListSubscriptionsAsync(default)).Id);
        Assert.Equal(0, source.SearchCalls);
    }

    [Fact]
    public async Task SavedPolicyStorageDiagnosticIsStickyFatalEvenWhenNoUiReaderConsumesUpdates()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        string? diagnostic = null;
        await using var session = Session(fixture, source, new AlertChannel(), clock, gate, diagnostic: () => Volatile.Read(ref diagnostic));
        await session.StartAsync();
        await UntilAsync(() => Task.FromResult(session.LatestSnapshot is not null));
        diagnostic = "source_policy_storage_failed";
        session.Wake();

        var failure = await session.FailureTask.WaitAsync(Timeout);

        Assert.Equal(RuntimeFailureKind.SavedState, failure.Kind);
        Assert.Equal("source_policy_storage_failed", failure.Code);
        Assert.True((await session.StopAsync()).IsFinalized);
        Assert.Equal(0, source.CatalogCalls);
        Assert.Equal(0, source.SearchCalls);
    }

    [Fact]
    public async Task BlockingDriverCancellationCallbackCannotBlockStopAdmissionOrMonitorCancellation()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        await fixture.AddAsync(StoreFixture.Key());
        using var gate = new SemaphoreSlim(1, 1);
        using var releaseCallback = new ManualResetEventSlim();
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        var searchStarted = NewSignal();
        var callbackStarted = NewSignal();
        var sourceCanceled = NewSignal();
        var never = new TaskCompletionSource<SourceRead<CourseSearchData>>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Handler = async (query, token) =>
        {
            if (source.SearchCalls == 1) return await source.RowsAsync(query, token);
            searchStarted.TrySetResult();
            try { return await never.Task.WaitAsync(token); }
            catch (OperationCanceledException) { sourceCanceled.TrySetResult(); throw; }
        };
        var sending = NewSignal();
        var driver = new TaskCompletionSource<BatchChannelResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new AlertChannel { Handler = async (_, token) =>
        {
            using var registration = token.Register(() =>
            {
                callbackStarted.TrySetResult();
                if (!releaseCallback.Wait(Timeout)) throw new TimeoutException("The private cancellation callback was not released.");
            });
            sending.TrySetResult();
            return await driver.Task;
        } };
        await using var session = Session(fixture, source, channel, clock, gate);
        await session.StartAsync();
        await sending.Task.WaitAsync(Timeout);
        clock.Advance(TimeSpan.FromSeconds(31));
        session.Wake();
        await searchStarted.Task.WaitAsync(Timeout);
        var returned = NewSignal();
        var stopping = Task.Run(async () =>
        {
            var work = session.StopAsync();
            returned.TrySetResult();
            return await work;
        });
        try
        {
            await callbackStarted.Task.WaitAsync(Timeout);
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await sourceCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(stopping.IsCompleted);
        }
        finally { releaseCallback.Set(); driver.TrySetResult(new BatchChannelResult(BatchChannelOutcome.OsAccepted)); }
        Assert.True((await stopping.WaitAsync(Timeout)).IsFinalized);
    }

    [Fact]
    public async Task StopDuringStartupWaitsActualRecoveryCommitAndStartsNoActorsOrSourceCalls()
    {
        using var release = new ManualResetEventSlim();
        var recording = NewSignal();
        await using var fixture = await StoreFixture.CreateAsync(stage =>
        {
            if (stage != SqliteStoreWriteStage.BatchResult) return;
            recording.TrySetResult();
            if (!release.Wait(Timeout)) throw new TimeoutException("The private recovery transaction was not released.");
        });
        await fixture.AddAsync(StoreFixture.Key());
        await fixture.ObserveAsync(StoreFixture.Key(), 119);
        await StoreBatchBehaviorTests.ReserveAsync(fixture, StoreFixture.Key());
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        var source = new Source(fixture.Store, clock);
        var channel = new AlertChannel();
        await using var session = Session(fixture, source, channel, clock, gate);
        var starting = session.StartAsync();
        await recording.Task.WaitAsync(Timeout);
        var stopping = session.StopAsync();
        try
        {
            Assert.False(stopping.IsCompleted);
            Assert.Equal(0, source.CatalogCalls);
            Assert.Equal(0, source.SearchCalls);
            Assert.Empty(channel.Envelopes);
        }
        finally { release.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
        Assert.True((await stopping.WaitAsync(Timeout)).IsFinalized);
        Assert.Null(session.Failure);
        Assert.Empty(await fixture.Store.ReadUnresolvedAttemptsAsync(null, 100, default));
        Assert.Equal(1, Assert.Single(await fixture.Store.ReadPendingDeliveriesAsync(10, default)).Attempts);
    }

    [Fact]
    public async Task RestoringABackupCreatesSavedWatchesOnceAndNeverBringsBackARemovedWatch()
    {
        await using var original = await StoreFixture.CreateAsync();
        var now = original.Clock.GetUtcNow();
        var group = await original.Store.CreateSubscriptionAsync(new(Guid.NewGuid(), "통계 (A-1)", SubscriptionKind.Group,
            [StoreFixture.Key("012"), StoreFixture.Key("013", "M1234.00100")], false, WatchExpiry.FromLocalDate(new(2026, 12, 31)), now), default);
        var paused = await original.AddAsync(StoreFixture.Key("001"), label: "Paused");
        await original.Store.ChangeSubscriptionAsync(new PauseSubscription(paused.Id, paused.DefinitionRevision, now), default);
        var later = await original.AddAsync(StoreFixture.Key("002"), label: "Removed later");
        var file = WatchBackupJson.Parse(WatchBackupJson.Serialize(
            WatchBackupDocument.FromSubscriptions(await original.Store.ListSubscriptionsAsync(default), new Version(1, 0), now)));
        await original.Store.ChangeSubscriptionAsync(new RemoveSubscription(later.Id, later.DefinitionRevision, now), default);

        // The same profile names the removed watch from the exported file.
        var again = await RestoreAsync(original, file);
        Assert.Equal((3, 0, 2, 0), (again.Plan.Total, again.Plan.ToAdd.Length, again.Plan.AlreadyPresent, again.Result.Added));
        var removedEntry = Assert.Single(again.Result.PreviouslyRemoved);
        Assert.Same(Assert.Single(again.Plan.PreviouslyRemoved), removedEntry);
        Assert.Equal((later.Id, "Removed later", StoreFixture.Key("002")),
            (removedEntry.Id, removedEntry.Label, Assert.Single(removedEntry.Sections)));
        Assert.Equal(WatchStatus.Removed, (await original.Store.FindSubscriptionAsync(later.Id, default))!.Status);

        // A new PC: every saved watch is created with its identity and settings; the paused one ends paused.
        await using var fresh = await StoreFixture.CreateAsync();
        var restored = await RestoreAsync(fresh, file);
        Assert.Equal((3, WatchRestoreStop.Completed), (restored.Result.Added, restored.Result.Stop));
        Assert.Empty(restored.Result.PreviouslyRemoved);
        var watches = (await fresh.Store.ListSubscriptionsAsync(default)).ToDictionary(watch => watch.Id);
        var copy = watches[group.Id];
        Assert.Equal((group.Label, group.Kind, false, group.Expiry!.LocalDate, WatchStatus.Active),
            (copy.Label, copy.Kind, copy.InitialNoticeEnabled, copy.Expiry!.LocalDate, copy.Status));
        Assert.Equal(group.Members.Select(member => member.Key).ToHashSet(), copy.Members.Select(member => member.Key).ToHashSet());
        Assert.Equal(WatchStatus.Paused, watches[paused.Id].Status);
        Assert.Equal(WatchStatus.Active, watches[later.Id].Status);

        var second = await RestoreAsync(fresh, file);
        Assert.Equal((0, 0, 3), (second.Plan.ToAdd.Length, second.Result.Added, second.Plan.AlreadyPresent));
        Assert.Equal(3, (await fresh.Store.ListSubscriptionsAsync(default)).Length);
    }

    [Fact]
    public async Task RestoreContinuesAfterTwoGroupsWouldExceedTheActiveSectionLimit()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var limit = PersistenceLimits.MaxSections;
        var now = fixture.Clock.GetUtcNow();
        var first = new WatchBackupEntry(Guid.NewGuid(), "First group", SubscriptionKind.Group,
            Enumerable.Range(0, limit - 1).Select(BackupSection), true, null, WatchBackupStatus.Active);
        var refused = new WatchBackupEntry(Guid.NewGuid(), "Over limit", SubscriptionKind.Group,
            [BackupSection(limit - 1), BackupSection(limit)], true, null, WatchBackupStatus.Active);
        var next = new WatchBackupEntry(Guid.NewGuid(), "At the limit", SubscriptionKind.Section,
            [BackupSection(limit - 1)], true, null, WatchBackupStatus.Active);
        var paused = new WatchBackupEntry(Guid.NewGuid(), "Starts paused", SubscriptionKind.Section,
            [BackupSection(limit + 1)], true, null, WatchBackupStatus.Paused);
        var file = new WatchBackupDocument(new Version(1, 0), now, [first, refused, next, paused]);
        var before = await fixture.Store.ReadWatchPageAsync();

        var restored = await RestoreAsync(fixture, file);

        Assert.Equal((3, 1, WatchRestoreStop.Completed), (restored.Result.Added, restored.Result.Refused, restored.Result.Stop));
        await fixture.ReopenAsync();
        Assert.Null(await fixture.Store.FindSubscriptionAsync(refused.Id));
        Assert.Equal(before.CurrentCatalogRevision + 3, (await fixture.Store.ReadWatchPageAsync()).CurrentCatalogRevision);
        var saved = (await fixture.Store.ListSubscriptionsAsync()).ToDictionary(watch => watch.Id);
        Assert.Equal(3, saved.Count);
        Assert.Equal(WatchStatus.Active, saved[first.Id].Status);
        Assert.Equal(WatchStatus.Active, saved[next.Id].Status);
        Assert.Equal(WatchStatus.Paused, saved[paused.Id].Status);
    }

    private static SectionKey BackupSection(int index) =>
        StoreFixture.Key((index % 1_000).ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
            "TEST." + (index / 1_000).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static async Task<(WatchRestorePlan Plan, WatchRestoreResult Result)> RestoreAsync(StoreFixture fixture, WatchBackupDocument file)
    {
        using var gate = new SemaphoreSlim(1, 1);
        var clock = new SessionClock(fixture.Clock);
        await using var session = Session(fixture, new Source(fixture.Store, clock), new AlertChannel(), clock, gate);
        await session.StartAsync();
        await session.SetOnlineAsync(false);
        var plan = WatchRestorePlan.Create(file, await session.WatchBackup.FindSavedAsync([.. file.Watches.Select(watch => watch.Id)]), clock.GetUtcNow());
        var result = await WatchRestoreRunner.RestoreAsync(plan, session, clock);
        Assert.True((await session.StopAsync()).IsFinalized);
        Assert.Null(session.Failure);
        return (plan, result);
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static MonitoringRuntimeSession Session(StoreFixture f, Source source, AlertChannel channel, SessionClock clock,
        SemaphoreSlim gate, RuntimeSessionOptions? options = null, IBatchDeliveryStore? batches = null, Func<string?>? diagnostic = null) =>
        new(f.Store, f.Store, batches ?? f.Store, f.Store, f.Store, source, channel, clock,
            options ?? new(new(WatchMonitorProfile.Faster, jitterPercent: 0)), gate, diagnostic);
    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!await condition())
        {
            if (deadline.Elapsed > Timeout) throw new TimeoutException("The private runtime session did not reach the expected state.");
            await Task.Delay(5);
        }
    }

    private sealed class SessionClock(StoreClock utc) : TimeProvider
    {
        private long _extra;
        public override DateTimeOffset GetUtcNow() => utc.GetUtcNow();
        public override long GetTimestamp() => Stopwatch.GetTimestamp() + Interlocked.Read(ref _extra);
        public override long TimestampFrequency => Stopwatch.Frequency;
        internal void Advance(TimeSpan value)
        { utc.Advance(value); Interlocked.Add(ref _extra, checked((long)(value.TotalSeconds * TimestampFrequency))); }
    }

    private sealed class Source(SqliteWatchStore store, TimeProvider clock) : ICourseSource, IAsyncDisposable
    {
        private int _catalog, _search, _detail, _dispose;
        internal int CatalogCalls => Volatile.Read(ref _catalog);
        internal int SearchCalls => Volatile.Read(ref _search);
        internal int DetailCalls => Volatile.Read(ref _detail);
        internal int DisposeCount => Volatile.Read(ref _dispose);
        internal Func<CourseSearchQuery, CancellationToken, Task<SourceRead<CourseSearchData>>>? Handler { get; set; }
        public Task<SourceRead<CourseCatalogData>> GetCatalogAsync(CatalogQuery query, SourceRequestPurpose purpose, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _catalog);
            return Task.FromResult(new SourceRead<CourseCatalogData>(SourceReadStatus.Complete,
                new(query, [new CatalogTerm(query.Year, "U000200002U000300002", "Second semester", null)], []), [], clock.GetUtcNow()));
        }
        public Task<SourceRead<CourseSearchData>> SearchAsync(CourseSearchQuery query, SourceRequestPurpose purpose, CancellationToken token)
        { Interlocked.Increment(ref _search); return Handler?.Invoke(query, token) ?? RowsAsync(query, token); }
        internal async Task<SourceRead<CourseSearchData>> RowsAsync(CourseSearchQuery query, CancellationToken token)
        {
            var watches = await store.ListSubscriptionsAsync(token);
            var keys = watches.SelectMany(w => w.Members).Select(m => m.Key).Where(k => k.Year == query.Year
                && k.SemesterCode + k.DetailSemesterCode == query.TermSelector && k.CourseCode == query.CourseCode).Distinct();
            return new(SourceReadStatus.Complete, new(query, keys.Select(key => new CourseSearchRow(key,
                "Statistics", null, null, null, 119, 120, null, "Enrollment/Quota", clock.GetUtcNow())), 1), [], clock.GetUtcNow());
        }
        public Task<SourceRead<CourseDetails>> GetDetailsAsync(SectionKey key, SourceRequestPurpose purpose, CancellationToken token)
        { Interlocked.Increment(ref _detail); throw new NotSupportedException(); }
        public ValueTask DisposeAsync() { Interlocked.Increment(ref _dispose); return ValueTask.CompletedTask; }
    }

    private sealed class AlertChannel : IBatchDesktopAlertChannel
    {
        private ImmutableArray<BatchDeliveryEnvelope> _envelopes = [];
        private readonly object _sync = new();
        internal ImmutableArray<BatchDeliveryEnvelope> Envelopes { get { lock (_sync) return _envelopes; } }
        internal Func<BatchDeliveryEnvelope, CancellationToken, Task<BatchChannelResult>> Handler { get; set; } = (_, _) =>
            Task.FromResult(new BatchChannelResult(BatchChannelOutcome.OsAccepted));
        public Task<BatchChannelReadiness> ReadReadinessAsync(CancellationToken token)
        { token.ThrowIfCancellationRequested(); return Task.FromResult(BatchChannelReadiness.Ready); }
        public Task<BatchChannelResult> SendAsync(BatchDesktopSubmission submission, CancellationToken token)
        {
            var envelope = submission.Envelope;
            lock (_sync) _envelopes = _envelopes.Add(envelope);
            return Handler(envelope, token);
        }
    }

    private sealed class RecordingBatches(IBatchDeliveryStore inner) : IBatchDeliveryStore
    {
        internal List<BatchAttemptResultCommand> Commands { get; } = [];
        public Task<ImmutableArray<SectionDeliveryWork>> ReadPendingDeliverySectionsAsync(int limit, CancellationToken ct) => inner.ReadPendingDeliverySectionsAsync(limit, ct);
        public Task<BatchProjection> ProjectDeliveryBatchAsync(ProjectDeliveryBatchCommand command, CancellationToken ct) => inner.ProjectDeliveryBatchAsync(command, ct);
        public Task<BatchDeliveryContext> ReadDeliveryBatchContextAsync(Guid id, BatchDeliveryPolicy policy, DateTimeOffset at, CancellationToken ct) => inner.ReadDeliveryBatchContextAsync(id, policy, at, ct);
        public Task<BatchReservationResult> TryReserveBatchAttemptAsync(PreparedBatchAttempt command, CancellationToken ct) => inner.TryReserveBatchAttemptAsync(command, ct);
        public Task<BatchAttemptReceipt> RecordBatchAttemptResultAsync(BatchAttemptResultCommand command, CancellationToken ct)
        { Commands.Add(command); return inner.RecordBatchAttemptResultAsync(command, ct); }
        public Task<ImmutableArray<BatchAttemptCoverageItem>> ReadBatchAttemptCoverageAsync(Guid id, long after, int limit, CancellationToken ct) => inner.ReadBatchAttemptCoverageAsync(id, after, limit, ct);
    }
}
