using System.Collections.Concurrent;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Tests.Monitoring.Scheduling;
using Xunit;

namespace SnuWatcher.Application.Tests.Monitoring.Hosting;

public sealed class RuntimeHistoryRetentionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AWholePassRunsAfterStartupRecoveryAndAgainAfterEachInterval()
    {
        var store = new ScriptedRetention();
        store.Step = (cursor, _) => Task.FromResult(new HistoryRetentionStep(1, 0,
            cursor is null ? new HistoryRetentionCursor(HistoryRetentionPhase.SourceRequests, 0) : null));
        await using var fixture = new MonitoringRuntimeSessionFixture(retention: store);
        var armed = DailyTimerArmed(fixture);
        var started = fixture.Clock.GetUtcNow();
        await fixture.Session.StartAsync();
        await MonitorFixture.EventuallyAsync(() => store.Calls.Count == 2);
        Assert.True(fixture.Recovery.Reads > 0);
        Assert.Null(store.Calls.First().Cursor);
        Assert.All(store.Calls, call => Assert.Equal(started - TimeSpan.FromDays(7), call.Cutoff));

        await armed.WaitAsync(Timeout);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        await MonitorFixture.EventuallyAsync(() => store.Calls.Count == 4);
        Assert.True((await fixture.Session.StopAsync().WaitAsync(Timeout)).IsFinalized);
        Assert.Equal(0, fixture.Clock.UndisposedTimerCount);
    }

    [Fact]
    public async Task AFailedPassIsNotARuntimeFailureAndRetriesAtTheNextInterval()
    {
        var store = new ScriptedRetention();
        store.Step = (_, _) => store.Calls.Count == 1
            ? throw new IOException("private database path")
            : Task.FromResult(new HistoryRetentionStep(0, 0, null));
        await using var fixture = new MonitoringRuntimeSessionFixture(retention: store);
        var armed = DailyTimerArmed(fixture);
        await fixture.Session.StartAsync();
        await armed.WaitAsync(Timeout);
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        await MonitorFixture.EventuallyAsync(() => store.Calls.Count == 2);
        Assert.Null(fixture.Session.Failure);
        Assert.Equal(RuntimeSessionState.Running, fixture.Session.State);
        var stop = await fixture.Session.StopAsync().WaitAsync(Timeout);
        Assert.True(stop.IsFinalized);
        Assert.Null(stop.Failure);
    }

    [Fact]
    public async Task StopCancelsBetweenStepsAndWaitsForTheStartedStep()
    {
        var store = new ScriptedRetention();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Step = async (_, _) =>
        {
            await release.Task; // like the store lane, a started step finishes regardless of cancellation
            return new HistoryRetentionStep(1, 0, new HistoryRetentionCursor(HistoryRetentionPhase.Checks, store.Calls.Count));
        };
        await using var fixture = new MonitoringRuntimeSessionFixture(retention: store);
        await fixture.Session.StartAsync();
        await MonitorFixture.EventuallyAsync(() => store.Calls.Count == 1);
        var stop = fixture.Session.StopAsync();
        await Task.Delay(50);
        Assert.False(stop.IsCompleted);
        release.SetResult();
        Assert.True((await stop.WaitAsync(Timeout)).IsFinalized);
        Assert.Single(store.Calls);
        Assert.Null(fixture.Session.Failure);
    }

    [Fact]
    public void OptionsDefaultToSevenDaysAndADailyPassAndRejectUnsafeValues()
    {
        var options = new RuntimeSessionOptions().Retention;
        Assert.Equal(TimeSpan.FromDays(7), options.MaximumAge);
        Assert.Equal(TimeSpan.FromDays(1), options.Interval);
        Assert.Equal(options, new RuntimeSessionOptions().WithDeliveryEnabled(false).Retention);
        Assert.Throws<ArgumentOutOfRangeException>(() => new HistoryRetentionOptions(maximumAge: TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HistoryRetentionOptions(interval: TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new HistoryRetentionCursor(HistoryRetentionPhase.Checks, 0, "source"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HistoryRetentionCursor(HistoryRetentionPhase.Checks, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HistoryRetentionStep(-1, 0, null));
    }

    // Advancing the clock before the delay timer exists would anchor it after the advance.
    private static Task DailyTimerArmed(MonitoringRuntimeSessionFixture fixture)
    {
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Clock.AfterTimerArmed = due => { if (due == TimeSpan.FromDays(1)) armed.TrySetResult(); };
        return armed.Task;
    }

    private sealed class ScriptedRetention : IHistoryRetentionStore
    {
        internal ConcurrentQueue<(HistoryRetentionCursor? Cursor, DateTimeOffset Cutoff)> Calls { get; } = new();
        internal Func<HistoryRetentionCursor?, CancellationToken, Task<HistoryRetentionStep>> Step { get; set; } =
            (_, _) => Task.FromResult(new HistoryRetentionStep(0, 0, null));

        public Task<HistoryRetentionStep> PruneHistoryAsync(HistoryRetentionCursor? after, DateTimeOffset cutoffUtc, CancellationToken token)
        {
            Calls.Enqueue((after, cutoffUtc));
            return Step(after, token);
        }
    }
}
