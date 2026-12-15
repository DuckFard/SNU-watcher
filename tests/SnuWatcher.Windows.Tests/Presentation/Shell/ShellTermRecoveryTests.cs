using SnuWatcher.Application.Monitoring.Scheduling;
using SnuWatcher.Application.Sources;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Presentation.Search;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Shell;

/// <summary>
/// A current-term read that failed (for example at start-up without a connection) is read again by itself, once per
/// sign that the registration site may be reachable: Windows reporting a connection again, or a newer successful term
/// lookup by the monitor. It goes through the same command as Try again and never stacks, loops or replaces a term.
/// </summary>
public sealed class ShellTermRecoveryTests
{
    private static readonly DateTimeOffset FirstLookup = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AFailedReconnectReadRetriesAfterFiveSecondsAndSelectsTheTerm()
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);
        fixture.Ports.CatalogHandler = (query, _) => Current(query);

        await AdvanceAsync(fixture, 4);
        Assert.Equal(2, fixture.Ports.HttpCalls);
        await WhenTermReadEndsAsync(fixture, () => AdvanceAsync(fixture, 1));

        Assert.Equal(3, fixture.Ports.HttpCalls);
        Assert.NotNull(fixture.Search.SelectedTerm);
        Assert.Null(fixture.Search.Model.State.IssueKey);
        await AdvanceAsync(fixture, 7200);
        Assert.Equal(3, fixture.Ports.HttpCalls);
    }

    [Fact]
    public async Task OnlyThreeFollowUpsRunAtFiveFifteenAndFortyFiveSeconds()
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);

        foreach (var (gap, reads) in new[] { (5, 3), (10, 4), (30, 5) })
        {
            await AdvanceAsync(fixture, gap - 1);
            Assert.Equal(reads - 1, fixture.Ports.HttpCalls);
            await WhenTermReadEndsAsync(fixture, () => AdvanceAsync(fixture, 1));
            Assert.Equal(reads, fixture.Ports.HttpCalls);
        }
        await AdvanceAsync(fixture, 7200);
        Assert.Equal(5, fixture.Ports.HttpCalls);
    }

    [Fact]
    public async Task ASlowFollowUpStartsTheNextDelayWhenItFails()
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SourceRead<CourseCatalogData>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Ports.CatalogHandler = (_, token) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(token);
        };

        await AdvanceAsync(fixture, 5);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await AdvanceAsync(fixture, 10);
        Assert.Equal(3, fixture.Ports.HttpCalls);
        await WhenTermReadEndsAsync(fixture, () =>
        {
            release.SetResult(Offline());
            return Task.CompletedTask;
        });
        fixture.Ports.CatalogHandler = (query, _) => Current(query);
        await AdvanceAsync(fixture, 9);
        Assert.Equal(3, fixture.Ports.HttpCalls);
        await WhenTermReadEndsAsync(fixture, () => AdvanceAsync(fixture, 1));
        Assert.Equal(4, fixture.Ports.HttpCalls);
        Assert.NotNull(fixture.Search.SelectedTerm);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task OfflineOrSuspendedDropsTheFollowUp(bool online, bool suspended)
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);
        await SignalAsync(fixture, ShellPorts.Runtime(online, suspended));
        await AdvanceAsync(fixture, 7200);
        Assert.Equal(2, fixture.Ports.HttpCalls);
    }

    [Fact]
    public async Task ClosingTheShellDropsTheFollowUp()
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);
        Assert.True(fixture.Clock.HasPendingTimer);
        await fixture.Shell.DisposeAsync();
        Assert.False(fixture.Clock.HasPendingTimer);
        await AdvanceAsync(fixture, 7200);
        Assert.Equal(2, fixture.Ports.HttpCalls);
    }

    [Theory]
    [InlineData("try again")]
    [InlineData("catalog")]
    [InlineData("search")]
    public async Task AManualReadDropsTheFollowUpEvenIfTheReadFails(string read)
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);
        var command = read switch
        {
            "try again" => fixture.Search.LoadCurrentTermCommand,
            "catalog" => fixture.Search.LoadCatalogCommand,
            _ => fixture.Search.SearchCommand,
        };
        Assert.Equal(UiCommandOutcome.Completed, await command.ExecuteAsync());
        Assert.Equal(CourseUiLoadState.Failed, fixture.Search.Model.State.CatalogState);
        Assert.Equal(3, fixture.Ports.HttpCalls);
        await AdvanceAsync(fixture, 7200);
        Assert.Equal(3, fixture.Ports.HttpCalls);
    }

    [Fact]
    public async Task SelectingATermDropsTheFollowUpEvenIfTheSelectionIsCleared()
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);
        await fixture.Dispatcher.InvokeAsync(() =>
        {
            var model = fixture.Search.Model;
            var term = new CatalogTerm(2026, "21", "2학기", null);
            model.Replace(model.State with { Terms = [term] });
            fixture.Search.SelectedTerm = term;
            Assert.NotNull(fixture.Search.SelectedTerm);
            fixture.Search.SelectedTerm = null;
        });
        await AdvanceAsync(fixture, 7200);
        Assert.Equal(2, fixture.Ports.HttpCalls);
    }

    [Theory]
    [InlineData(SourceProblemKind.RateLimited)]
    [InlineData(SourceProblemKind.AccessRestricted)]
    public async Task CooldownAndAccessRestrictionDoNotScheduleFollowUps(SourceProblemKind kind)
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture, kind);
        await AdvanceAndSettleAsync(fixture, 7200);
        Assert.Equal(2, fixture.Ports.HttpCalls);
    }

    [Fact]
    public async Task ARateLimitedFollowUpEndsTheSchedule()
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SourceRead<CourseCatalogData>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Ports.CatalogHandler = (_, token) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(token);
        };

        await AdvanceAsync(fixture, 5);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var timerArmedDuringRead = fixture.Clock.HasPendingTimer;
        release.SetResult(Blocked(fixture, SourceProblemKind.RateLimited));
        await fixture.Search.LoadCurrentTermCommand.LatestExecution.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SourceProblemKind.RateLimited, Assert.Single(fixture.Search.Model.State.CatalogRead!.Problems).Kind);
        await AdvanceAndSettleAsync(fixture, 7200);
        Assert.Equal(3, fixture.Ports.HttpCalls);
        Assert.False(timerArmedDuringRead);
    }

    [Fact]
    public async Task ANewerSignReplacesThePendingSchedule()
    {
        await using var fixture = new ShellFixture();
        await StartFailedRecoveryAsync(fixture);
        await AdvanceAsync(fixture, 4);
        await WhenTermReadEndsAsync(fixture, async () =>
            Assert.True(await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup))));

        await AdvanceAsync(fixture, 4);
        Assert.Equal(3, fixture.Ports.HttpCalls);
        await WhenTermReadEndsAsync(fixture, () => AdvanceAsync(fixture, 1));
        Assert.Equal(4, fixture.Ports.HttpCalls);
        await WhenTermReadEndsAsync(fixture, () => AdvanceAsync(fixture, 10));
        Assert.Equal(5, fixture.Ports.HttpCalls);
        await WhenTermReadEndsAsync(fixture, () => AdvanceAsync(fixture, 30));
        Assert.Equal(6, fixture.Ports.HttpCalls);
        await AdvanceAsync(fixture, 7200);
        Assert.Equal(6, fixture.Ports.HttpCalls);
    }

    private static async Task StartFailedRecoveryAsync(ShellFixture fixture,
        SourceProblemKind kind = SourceProblemKind.Unavailable)
    {
        await FailFirstReadAsync(fixture);
        await SignalAsync(fixture, ShellPorts.Runtime(online: false));
        if (kind != SourceProblemKind.Unavailable)
            fixture.Ports.CatalogHandler = (_, _) => Task.FromResult(Blocked(fixture, kind));
        await WhenTermReadEndsAsync(fixture, async () =>
            Assert.True(await SignalAsync(fixture, ShellPorts.Runtime(online: true))));
        Assert.Equal(2, fixture.Ports.HttpCalls);
    }

    private static SourceRead<CourseCatalogData> Blocked(ShellFixture fixture, SourceProblemKind kind) =>
        new(SourceReadStatus.Failed, null, [new(kind, "source_blocked", TimeSpan.FromMinutes(1))], fixture.Clock.Now);

    private static async Task WhenTermReadEndsAsync(ShellFixture fixture, Func<Task> trigger)
    {
        var command = fixture.Search.LoadCurrentTermCommand;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void StateChanged(object? sender, EventArgs args)
        {
            if (!command.IsExecuting) ended.TrySetResult();
        }
        command.CanExecuteChanged += StateChanged;
        try
        {
            await trigger();
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { command.CanExecuteChanged -= StateChanged; }
    }

    private static async Task AdvanceAsync(ShellFixture fixture, int seconds)
    {
        await fixture.Dispatcher.InvokeAsync(() => fixture.Clock.Advance(TimeSpan.FromSeconds(seconds)));
        await fixture.Dispatcher.InvokeAsync(() => { });
    }

    private static async Task AdvanceAndSettleAsync(ShellFixture fixture, int seconds)
    {
        await AdvanceAsync(fixture, seconds);
        await fixture.Search.LoadCurrentTermCommand.LatestExecution.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AConnectionAfterAFailedReadReadsTheTermOnceAndClearsTheNotice()
    {
        await using var fixture = new ShellFixture();
        await FailFirstReadAsync(fixture);
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: false)));
        Assert.Equal(1, fixture.Ports.HttpCalls);

        fixture.Ports.CatalogHandler = (query, _) => Current(query);
        Assert.True(await SignalAsync(fixture, ShellPorts.Runtime(online: true)));
        await ReadSettledAsync(fixture);
        var state = fixture.Search.Model.State;
        Assert.Equal((2026, "21"), (state.SelectedTerm!.Year, state.SelectedTerm.Selector));
        Assert.Equal(CourseUiLoadState.Complete, state.CatalogState);
        Assert.Null(state.IssueKey);
        Assert.Equal(2, fixture.Ports.HttpCalls);

        // A known term is never read again or replaced, whatever signs follow.
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: false)));
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup)));
        Assert.Equal(2, fixture.Ports.HttpCalls);
        Assert.Same(state.SelectedTerm, fixture.Search.Model.State.SelectedTerm);
    }

    [Fact]
    public async Task NoReadStartsWhileOfflineOrAsleepOrWithoutAChange()
    {
        await using var fixture = new ShellFixture();
        await FailFirstReadAsync(fixture);
        // The first facts seen are no change; nor is the same connected state again.
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true)));
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true)));
        // A successful lookup reported while offline or asleep starts nothing then.
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: false, termLookupSuccess: FirstLookup)));
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true, suspended: true, termLookupSuccess: FirstLookup.AddMinutes(1))));
        Assert.Equal(1, fixture.Ports.HttpCalls);
        Assert.Equal(CourseUiLoadState.Failed, fixture.Search.Model.State.CatalogState);

        // Waking up connected is the sign.
        fixture.Ports.CatalogHandler = (query, _) => Current(query);
        Assert.True(await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup.AddMinutes(1))));
        await ReadSettledAsync(fixture);
        Assert.NotNull(fixture.Search.Model.State.SelectedTerm);
        Assert.Equal(2, fixture.Ports.HttpCalls);
    }

    [Theory]
    [InlineData(true, false, 2)]
    [InlineData(false, false, 1)]
    [InlineData(true, true, 1)]
    public async Task ReconnectingDuringTheStartupReadRetriesAfterItFailsIfStillOnlineAndAwake(
        bool online, bool suspended, int expectedReads)
    {
        await using var fixture = new ShellFixture();
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: false)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SourceRead<CourseCatalogData>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Ports.CatalogHandler = (_, _) => { entered.TrySetResult(); return release.Task; };
        var loading = fixture.Search.LoadCurrentTermCommand.ExecuteAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true)));
            Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online, suspended)));
            Assert.Equal(1, fixture.Ports.HttpCalls);
            fixture.Ports.CatalogHandler = (query, _) => Current(query);
        }
        finally { release.TrySetResult(Offline()); }
        Assert.Equal(UiCommandOutcome.Completed, await loading);
        await ReadSettledAsync(fixture);
        Assert.Equal(expectedReads, fixture.Ports.HttpCalls);
        Assert.Equal(expectedReads == 2 ? CourseUiLoadState.Complete : CourseUiLoadState.Failed,
            fixture.Search.Model.State.CatalogState);
        Assert.Equal(expectedReads == 2 ? null : "Ui.CurrentTermUnavailable", fixture.Search.Model.State.IssueKey);
    }

    [Fact]
    public async Task ReconnectingWhenFailureIsPublishedRetriesAfterTheCommandFinishes()
    {
        await using var fixture = new ShellFixture();
        await SignalAsync(fixture, ShellPorts.Runtime(online: false));
        fixture.Ports.CatalogHandler = (_, _) => Task.FromResult(Offline());
        int? readsAtRecovery = null;
        fixture.Search.Model.PropertyChanged += (_, _) =>
        {
            if (readsAtRecovery is not null || !fixture.Search.LoadCurrentTermCommand.IsExecuting
                || fixture.Search.Model.State.CatalogState != CourseUiLoadState.Failed) return;
            fixture.Ports.CatalogHandler = (query, _) => Current(query);
            fixture.Shell.UpdateRuntime(ShellPorts.Runtime(online: true), null);
            readsAtRecovery = fixture.Ports.HttpCalls;
        };

        Assert.Equal(UiCommandOutcome.Completed, await fixture.Search.LoadCurrentTermCommand.ExecuteAsync());
        Assert.Equal(1, readsAtRecovery);
        await ReadSettledAsync(fixture);
        Assert.Equal(2, fixture.Ports.HttpCalls);
        Assert.NotNull(fixture.Search.SelectedTerm);
        Assert.Null(fixture.Search.Model.State.IssueKey);
    }

    [Fact]
    public async Task SignsDuringARunningReadCoalesceAndAnotherFailureKeepsTheNotice()
    {
        await using var fixture = new ShellFixture();
        await FailFirstReadAsync(fixture);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SourceRead<CourseCatalogData>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Ports.CatalogHandler = (_, _) => { entered.TrySetResult(); return release.Task; };
        await SignalAsync(fixture, ShellPorts.Runtime(online: false));
        try
        {
            Assert.True(await SignalAsync(fixture, ShellPorts.Runtime(online: true)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await SignalAsync(fixture, ShellPorts.Runtime(online: false));
            await SignalAsync(fixture, ShellPorts.Runtime(online: true));
            await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup));
            Assert.Equal(CourseUiLoadState.Loading, fixture.Search.Model.State.CatalogState);
        }
        finally { release.TrySetResult(Offline()); }
        await ShellFixture.EventuallyAsync(() => fixture.Ports.HttpCalls == 3);
        await ReadSettledAsync(fixture);
        Assert.Equal(3, fixture.Ports.HttpCalls);
        var state = fixture.Search.Model.State;
        Assert.Null(state.SelectedTerm);
        Assert.Equal((CourseUiLoadState.Failed, "Ui.CurrentTermUnavailable"), (state.CatalogState, state.IssueKey));

        // A later sign may try again.
        fixture.Ports.CatalogHandler = (query, _) => Current(query);
        Assert.True(await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup.AddMinutes(5))));
        await ReadSettledAsync(fixture);
        Assert.NotNull(fixture.Search.Model.State.SelectedTerm);
        Assert.Equal(4, fixture.Ports.HttpCalls);
    }

    [Fact]
    public async Task ANewerSuccessfulTermLookupIsASignOnceWithoutAConnectionChange()
    {
        await using var fixture = new ShellFixture();
        await FailFirstReadAsync(fixture);
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true)));
        Assert.True(await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup)));
        await ReadSettledAsync(fixture);
        Assert.Equal(CourseUiLoadState.Failed, fixture.Search.Model.State.CatalogState);
        // The same lookup reported again, or an older one, is not a new sign.
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup)));
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup.AddMinutes(-1))));
        Assert.Equal(2, fixture.Ports.HttpCalls);

        fixture.Ports.CatalogHandler = (query, _) => Current(query);
        Assert.True(await SignalAsync(fixture, ShellPorts.Runtime(online: true, termLookupSuccess: FirstLookup.AddMinutes(5))));
        await ReadSettledAsync(fixture);
        Assert.NotNull(fixture.Search.Model.State.SelectedTerm);
        Assert.Null(fixture.Search.Model.State.IssueKey);
    }

    [Fact]
    public async Task ACompletedReadClearsThePendingRecoverySignal()
    {
        await using var fixture = new ShellFixture();
        await SignalAsync(fixture, ShellPorts.Runtime(online: false));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Ports.CatalogHandler = async (query, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return await Current(query);
        };
        var loading = fixture.Search.LoadCurrentTermCommand.ExecuteAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true)));
        }
        finally { release.TrySetResult(); }
        Assert.Equal(UiCommandOutcome.Completed, await loading);
        Assert.NotNull(fixture.Search.SelectedTerm);
        Assert.Equal(1, fixture.Ports.HttpCalls);

        await fixture.Dispatcher.InvokeAsync(() => fixture.Search.SelectedTerm = null);
        fixture.Ports.CatalogHandler = (_, _) => Task.FromResult(Offline());
        Assert.Equal(UiCommandOutcome.Completed, await fixture.Search.LoadCurrentTermCommand.ExecuteAsync());
        Assert.Equal(CourseUiLoadState.Failed, fixture.Search.Model.State.CatalogState);
        Assert.False(fixture.Search.LoadCurrentTermCommand.IsExecuting);
        Assert.Equal(2, fixture.Ports.HttpCalls);
    }

    [Fact]
    public async Task CancelClearsThePendingRecoverySignalAndAllowsManualRetry()
    {
        await using var fixture = new ShellFixture();
        await SignalAsync(fixture, ShellPorts.Runtime(online: false));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Ports.CatalogHandler = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };
        var loading = fixture.Search.LoadCurrentTermCommand.ExecuteAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await SignalAsync(fixture, ShellPorts.Runtime(online: true)));
        await fixture.Search.CancelCommand.ExecuteAsync();
        Assert.Equal(UiCommandOutcome.Canceled, await loading);
        Assert.Equal(CourseUiLoadState.Canceled, fixture.Search.Model.State.CatalogState);
        Assert.Equal(1, fixture.Ports.HttpCalls);

        // A later manual failure cannot consume the old signal.
        fixture.Ports.CatalogHandler = (_, _) => Task.FromResult(Offline());
        Assert.Equal(UiCommandOutcome.Completed, await fixture.Search.LoadCurrentTermCommand.ExecuteAsync());
        Assert.Equal(CourseUiLoadState.Failed, fixture.Search.Model.State.CatalogState);
        Assert.False(fixture.Search.LoadCurrentTermCommand.IsExecuting);
        Assert.Equal(2, fixture.Ports.HttpCalls);

        // Try again still works.
        fixture.Ports.CatalogHandler = (query, _) => Current(query);
        Assert.Equal(UiCommandOutcome.Completed, await fixture.Search.LoadCurrentTermCommand.ExecuteAsync());
        Assert.NotNull(fixture.Search.Model.State.SelectedTerm);
    }

    /// <summary>
    /// A search that read the term first publishes the failed read before the search itself ends. A sign arriving in
    /// that moment must not start a second read beside the running search.
    /// </summary>
    [Fact]
    public async Task ASignWhileASearchIsFinishingStartsNoRead()
    {
        await using var fixture = new ShellFixture();
        fixture.Ports.CatalogHandler = (_, _) => Task.FromResult(Offline());
        UiCommandOutcome? duringSearch = null;
        fixture.Search.Model.PropertyChanged += (_, _) =>
        {
            if (duringSearch is null && fixture.Search.SearchCommand.IsExecuting
                && fixture.Search.Model.State.CatalogState == CourseUiLoadState.Failed)
            {
                var started = fixture.Search.RetryCurrentTermAfterRecoveryAsync();
                duringSearch = started.IsCompleted ? started.Result : UiCommandOutcome.Busy;
            }
        };
        await fixture.Search.SearchCommand.ExecuteAsync();
        Assert.Equal(UiCommandOutcome.Unavailable, duringSearch);
        Assert.Equal(1, fixture.Ports.HttpCalls);
        Assert.False(fixture.Search.LoadCurrentTermCommand.IsExecuting);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Search.RetryCurrentTermAfterRecoveryAsync());
    }

    private static async Task FailFirstReadAsync(ShellFixture fixture)
    {
        fixture.Ports.CatalogHandler = (_, _) => Task.FromResult(Offline());
        await fixture.Shell.LoadInitialAsync();
        Assert.Equal(UiCommandOutcome.Completed, await fixture.Search.LoadCurrentTermCommand.ExecuteAsync());
        var state = fixture.Search.Model.State;
        Assert.Equal((CourseUiLoadState.Failed, "Ui.CurrentTermUnavailable"), (state.CatalogState, state.IssueKey));
        Assert.Equal(1, fixture.Ports.HttpCalls);
    }

    /// <summary>Delivers one runtime snapshot as the desktop does and reports whether a term read started.</summary>
    private static async Task<bool> SignalAsync(ShellFixture fixture, WatchMonitorSnapshot snapshot)
    {
        var started = false;
        await fixture.Dispatcher.InvokeAsync(() =>
        {
            var before = fixture.Search.LoadCurrentTermCommand.IsExecuting;
            fixture.Shell.UpdateRuntime(snapshot, null);
            started = !before && fixture.Search.LoadCurrentTermCommand.IsExecuting;
        });
        return started;
    }

    private static Task ReadSettledAsync(ShellFixture fixture) => ShellFixture.EventuallyAsync(() =>
        !fixture.Search.LoadCurrentTermCommand.IsExecuting && fixture.Search.Model.State.CatalogState != CourseUiLoadState.Loading);

    private static SourceRead<CourseCatalogData> Offline() => new(SourceReadStatus.Failed, null,
        [new(SourceProblemKind.Unavailable, SourceProblem.NetworkUnavailableCode)], DateTimeOffset.UtcNow);

    private static Task<SourceRead<CourseCatalogData>> Current(CatalogQuery query) => Task.FromResult(new SourceRead<CourseCatalogData>(
        SourceReadStatus.Complete, new CourseCatalogData(query, [new(2026, "21", "2학기", null)], [new("COLLEGE", "단과대학", null, "UP_DEPT")])
        { CurrentYear = 2026, CurrentTermSelector = "21" }, [], DateTimeOffset.UtcNow));
}
