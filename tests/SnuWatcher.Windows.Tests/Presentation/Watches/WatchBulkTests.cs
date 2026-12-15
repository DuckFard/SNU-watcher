using SnuWatcher.Application.Persistence;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Common;
using SnuWatcher.Windows.Presentation.Watches;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

public sealed class WatchBulkTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly WatchExpiry Past = WatchExpiry.FromLocalDate(new DateOnly(2026, 10, 1));
    private static readonly WatchExpiry Future = WatchExpiry.FromLocalDate(new DateOnly(2026, 12, 31));
    private static Guid Id(int value) => WatchPresentationFixture.Id(value);
    private static TaskCompletionSource<T> Barrier<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task Mark(WatchPresentationFixture fixture, params int[] ids) => fixture.Dispatcher.InvokeAsync(() =>
    {
        foreach (var id in ids) fixture.ViewModel.SetMarked(Id(id), true);
    });

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Deadline);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    [Fact]
    public async Task EachActionUsesSingleWatchEligibilityAndCountsSkippedWatches()
    {
        await using var fixture = new WatchPresentationFixture();
        fixture.Add(1);
        fixture.Add(2, status: WatchStatus.Paused);
        fixture.Add(3, expiry: Past); // stored active, effectively expired
        fixture.Add(4, status: WatchStatus.Expired, expiry: Future);
        fixture.Add(5, status: WatchStatus.Paused, expiry: Past);
        var model = fixture.ViewModel;
        await model.ReloadCommand.ExecuteAsync();
        await fixture.Dispatcher.InvokeAsync(() => model.SetAllMarked(true));
        Assert.True(model.State.AllMarked);

        Assert.Equal(UiCommandOutcome.Completed, await model.PauseMarkedCommand.ExecuteAsync().WaitAsync(Deadline));
        Assert.Equal([Id(1)], fixture.Changes.Select(change => Assert.IsType<PauseSubscription>(change).Id));
        var paused = model.State.BulkSummary!;
        Assert.Equal(("Ui.BulkPausedSome", 1, 5), (paused.Headline.Key, paused.Headline.Count, paused.Headline.Total));
        Assert.Equal(("Ui.BulkSkippedPause", 4), (paused.SkippedMessage!.Key, paused.SkippedMessage.Count));
        Assert.Null(paused.ConflictMessage);
        Assert.Empty(model.State.MarkedIds);

        // A reload the action itself prompted keeps its summary.
        await model.ReloadCommand.ExecuteAsync();
        Assert.Same(paused, model.State.BulkSummary);

        fixture.Changes.Clear();
        await fixture.Dispatcher.InvokeAsync(() => model.SetAllMarked(true));
        await model.ResumeMarkedCommand.ExecuteAsync().WaitAsync(Deadline);
        Assert.Equal([Id(1), Id(2), Id(4)], fixture.Changes.Select(change => Assert.IsType<ResumeSubscription>(change).Id));
        Assert.Equal(("Ui.BulkResumedSome", 3, 5, 2), (model.State.BulkSummary!.Headline.Key, model.State.BulkSummary.Applied,
            model.State.BulkSummary.Marked, model.State.BulkSummary.Skipped));

        await Mark(fixture, 3);
        Assert.False(model.PauseMarkedCommand.CanExecute(null));
        Assert.False(model.ResumeMarkedCommand.CanExecute(null));
        Assert.True(model.RemoveMarkedCommand.CanExecute(null));
    }

    [Fact]
    public async Task ChangesRunOneAtATimeThroughTheCommandPathWithEachShownRevisionAndReloadOnce()
    {
        await using var fixture = new WatchPresentationFixture();
        for (var id = 1; id <= 3; id++) fixture.Add(id);
        fixture.Apply(new RenameSubscription(Id(2), 1, fixture.Clock.GetUtcNow(), "새 이름"));
        await fixture.ViewModel.ReloadCommand.ExecuteAsync();
        var running = 0; var overlapped = false;
        fixture.Change = async (command, _) =>
        {
            if (Interlocked.Increment(ref running) > 1) overlapped = true;
            await Task.Delay(10);
            Interlocked.Decrement(ref running);
            return fixture.Apply(command);
        };
        await fixture.Dispatcher.InvokeAsync(() => fixture.ViewModel.SetAllMarked(true));
        var reads = fixture.PageReads;
        await fixture.ViewModel.PauseMarkedCommand.ExecuteAsync().WaitAsync(Deadline);
        Assert.False(overlapped);
        Assert.Equal([(Id(1), 1L), (Id(2), 2L), (Id(3), 1L)], fixture.Changes.Select(change => (change.Id, change.ExpectedRevision)));
        Assert.Equal(reads + 1, fixture.PageReads);
        Assert.All(fixture.ViewModel.State.Rows, row => Assert.Equal(WatchStatus.Paused, row.Status));
        Assert.Equal(("Ui.BulkPaused", 3), (fixture.ViewModel.State.BulkSummary!.Headline.Key, fixture.ViewModel.State.BulkSummary.Headline.Count));
    }

    [Fact]
    public async Task AConflictOrFailureOnOneWatchNeitherStopsNorUndoesTheOthers()
    {
        await using var fixture = new WatchPresentationFixture();
        for (var id = 1; id <= 4; id++) fixture.Add(id);
        await fixture.ViewModel.ReloadCommand.ExecuteAsync();
        fixture.Change = (command, _) =>
            command.Id == Id(2) ? Task.FromException<SubscriptionSnapshot>(new StoreVersionConflictException())
            : command.Id == Id(3) ? Task.FromException<SubscriptionSnapshot>(new IOException("private path"))
            : Task.FromResult(fixture.Apply(command));
        await fixture.Dispatcher.InvokeAsync(() => fixture.ViewModel.SetAllMarked(true));
        Assert.Equal(UiCommandOutcome.Completed, await fixture.ViewModel.PauseMarkedCommand.ExecuteAsync().WaitAsync(Deadline));
        Assert.Equal(4, fixture.Changes.Count);
        Assert.Equal(WatchStatus.Paused, fixture.Find(Id(1))!.Subscription.Status);
        Assert.Equal(WatchStatus.Paused, fixture.Find(Id(4))!.Subscription.Status);
        var summary = fixture.ViewModel.State.BulkSummary!;
        Assert.Equal(("Ui.BulkPausedSome", 2, 4), (summary.Headline.Key, summary.Headline.Count, summary.Headline.Total));
        Assert.Equal("Ui.BulkConflictOne", summary.ConflictMessage!.Key);
        Assert.Equal("Ui.BulkFailedOne", summary.FailedMessage!.Key);
        Assert.Null(summary.UncertainMessage);
        Assert.False(summary.ReloadFailed);
        Assert.Null(fixture.ViewModel.State.MessageKey);
    }

    [Theory]
    [InlineData(1, "Ui.BulkResumedSome")]
    [InlineData(2, "Ui.BulkResumedNone")]
    public async Task BulkResumeReportsSectionLimitRefusalsSeparately(int refused, string headlineKey)
    {
        await using var fixture = new WatchPresentationFixture();
        fixture.Add(1, status: WatchStatus.Paused);
        fixture.Add(2, status: WatchStatus.Paused);
        fixture.Change = (command, _) => command.Id == Id(1) || refused == 2
            ? Task.FromException<SubscriptionSnapshot>(new ActiveSectionLimitException())
            : Task.FromResult(fixture.Apply(command));
        var model = fixture.ViewModel;
        await model.ReloadCommand.ExecuteAsync();
        await Mark(fixture, 1, 2);

        Assert.Equal(UiCommandOutcome.Completed, await model.ResumeMarkedCommand.ExecuteAsync().WaitAsync(Deadline));

        var summary = Assert.IsType<WatchBulkSummary>(model.State.BulkSummary);
        Assert.Equal(0, summary.Failed);
        Assert.Null(summary.FailedMessage);
        Assert.Equal(2 - refused, summary.Applied);
        Assert.Equal(2, summary.Marked);
        Assert.Equal(new WatchCountMessage(headlineKey, 2 - refused, refused == 1 ? 2 : 0), summary.Headline);
        Assert.Equal(refused, summary.LimitRefusals);
        Assert.Equal(new WatchCountMessage(refused == 1 ? "Ui.BulkLimitOne" : "Ui.BulkLimit", refused), summary.LimitMessage);
        Assert.Equal(WatchStatus.Paused, fixture.Find(Id(1))!.Subscription.Status);
        Assert.Equal(refused == 1 ? WatchStatus.Active : WatchStatus.Paused, fixture.Find(Id(2))!.Subscription.Status);
    }

    [Fact]
    public async Task CancellationDuringAChangeLeavesThatResultUncertainAndTriesNoMore()
    {
        await using var fixture = new WatchPresentationFixture();
        for (var id = 1; id <= 3; id++) fixture.Add(id);
        await fixture.ViewModel.ReloadCommand.ExecuteAsync();
        var entered = Barrier<bool>();
        fixture.Change = async (command, token) =>
        {
            if (command.Id != Id(2)) return fixture.Apply(command);
            entered.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };
        await fixture.Dispatcher.InvokeAsync(() => fixture.ViewModel.SetAllMarked(true));
        var pausing = fixture.ViewModel.PauseMarkedCommand.ExecuteAsync();
        await entered.Task.WaitAsync(Deadline);
        fixture.ViewModel.PauseMarkedCommand.Cancel();
        Assert.Equal(UiCommandOutcome.Canceled, await pausing.WaitAsync(Deadline));
        Assert.Equal(2, fixture.Changes.Count);
        var summary = fixture.ViewModel.State.BulkSummary!;
        Assert.Equal((1, 1, 1), (summary.Applied, summary.Uncertain, summary.NotAttempted));
        Assert.Equal("Ui.BulkUncertain", summary.UncertainMessage!.Key);
        Assert.Equal("Ui.BulkNotAttemptedOne", summary.NotAttemptedMessage!.Key);
        Assert.True(summary.ReloadFailed);
    }

    [Fact]
    public async Task CancellationBetweenChangesLeavesEveryResultKnown()
    {
        await using var fixture = new WatchPresentationFixture();
        for (var id = 1; id <= 3; id++) fixture.Add(id);
        await fixture.ViewModel.ReloadCommand.ExecuteAsync();
        fixture.Change = async (command, token) =>
        {
            fixture.ViewModel.PauseMarkedCommand.Cancel();
            await Until(() => token.IsCancellationRequested);
            return fixture.Apply(command); // saved even though its caller stopped waiting
        };
        await fixture.Dispatcher.InvokeAsync(() => fixture.ViewModel.SetAllMarked(true));
        Assert.Equal(UiCommandOutcome.Canceled, await fixture.ViewModel.PauseMarkedCommand.ExecuteAsync().WaitAsync(Deadline));
        Assert.Single(fixture.Changes);
        var summary = fixture.ViewModel.State.BulkSummary!;
        Assert.Equal((1, 0, 2), (summary.Applied, summary.Uncertain, summary.NotAttempted));
        Assert.Equal(("Ui.BulkPausedSome", "Ui.BulkNotAttempted"), (summary.Headline.Key, summary.NotAttemptedMessage!.Key));
        Assert.Null(summary.UncertainMessage);
    }

    [Fact]
    public async Task MarksStayOnTheirPageAndOnlyForRowsItStillShows()
    {
        await using var fixture = new WatchPresentationFixture { RowsPerPage = 2 };
        for (var id = 1; id <= 4; id++) fixture.Add(id);
        var model = fixture.ViewModel;
        await model.ReloadCommand.ExecuteAsync();
        await Mark(fixture, 1, 2, 3); // 3 is not on this page
        Assert.Equal(2, model.State.MarkedIds.Count);
        await model.ReloadCommand.ExecuteAsync();
        Assert.Equal(2, model.State.MarkedIds.Count);
        fixture.Apply(new RemoveSubscription(Id(2), 1, fixture.Clock.GetUtcNow()));
        await model.ReloadCommand.ExecuteAsync();
        Assert.Equal([Id(1)], model.State.MarkedIds);
        await model.NextCommand.ExecuteAsync();
        Assert.Empty(model.State.MarkedIds);
        await Mark(fixture, 4);
        // A changed list restarts at the first page, which is a page move too.
        fixture.Apply(new PauseSubscription(Id(1), 1, fixture.Clock.GetUtcNow()));
        await model.ReloadCommand.ExecuteAsync();
        Assert.Equal(1, model.State.PageNumber);
        Assert.Empty(model.State.MarkedIds);
    }

    [Fact]
    public async Task MarksAndCheckboxProjectionsSurviveAgeRefreshAndSamePageReload()
    {
        await using var fixture = new WatchPresentationFixture();
        fixture.Add(1); fixture.Add(2);
        var model = fixture.ViewModel;
        await model.ReloadCommand.ExecuteAsync();
        await Mark(fixture, 1);
        var beforeRefresh = model.State;

        await fixture.Dispatcher.InvokeAsync(() =>
        {
            void ToggleOnPublication(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                model.Model.PropertyChanged -= ToggleOnPublication;
                model.SetMarked(Id(2), true);
            }
            model.Model.PropertyChanged += ToggleOnPublication;
            model.RefreshAges();
        });
        var afterRefresh = model.State;
        await model.ReloadCommand.ExecuteAsync();

        Assert.Equal(new[] { true, false }, beforeRefresh.Rows.Select(row => row.IsMarked));
        Assert.Equal(new[] { Id(1), Id(2) }, afterRefresh.MarkedIds.Order());
        Assert.All(afterRefresh.Rows, row => Assert.True(row.IsMarked));
        Assert.Equal(new[] { Id(1), Id(2) }, model.State.MarkedIds.Order());
        Assert.All(model.State.Rows, row => Assert.True(row.IsMarked));
    }

    [Fact]
    public async Task RemoveAsksFirstAndThenRemovesExactlyTheNamedWatches()
    {
        await using var fixture = new WatchPresentationFixture();
        for (var id = 1; id <= 3; id++) fixture.Add(id);
        var model = fixture.ViewModel;
        await model.SelectWatchAsync(Id(2));
        await Mark(fixture, 1, 2);
        Assert.False(model.ConfirmRemoveMarkedCommand.CanExecute(null));

        Assert.Equal(UiCommandOutcome.Completed, await model.RemoveMarkedCommand.ExecuteAsync());
        Assert.True(model.State.IsRemovalPending);
        Assert.Equal(("Ui.BulkRemovePrompt", 2), (model.State.RemovalPrompt!.Key, model.State.RemovalPrompt.Count));
        Assert.Empty(fixture.Changes);
        await Mark(fixture, 3); // marks are fixed while a confirmation names them
        Assert.Equal(2, model.State.MarkedIds.Count);
        Assert.False(model.PauseMarkedCommand.CanExecute(null));

        await model.CancelRemoveMarkedCommand.ExecuteAsync();
        Assert.False(model.State.IsRemovalPending);
        Assert.Equal(2, model.State.MarkedIds.Count);
        Assert.Empty(fixture.Changes);

        await model.RemoveMarkedCommand.ExecuteAsync();
        Assert.Equal(UiCommandOutcome.Completed, await model.ConfirmRemoveMarkedCommand.ExecuteAsync().WaitAsync(Deadline));
        Assert.Equal([Id(1), Id(2)], fixture.Changes.Select(change => Assert.IsType<RemoveSubscription>(change).Id));
        Assert.Equal([Id(3)], model.State.Rows.Select(row => row.Id));
        Assert.Null(model.State.SelectedId);
        Assert.False(model.State.IsRemovalPending);
        Assert.Equal("Ui.BulkRemoved", model.State.BulkSummary!.Headline.Key);
    }

    [Fact]
    public async Task AConfirmationUsesTheRevisionsItNamedAndEndsWhenANamedRowLeaves()
    {
        await using var fixture = new WatchPresentationFixture();
        for (var id = 1; id <= 3; id++) fixture.Add(id);
        var model = fixture.ViewModel;
        await model.ReloadCommand.ExecuteAsync();
        await Mark(fixture, 1);
        await model.RemoveMarkedCommand.ExecuteAsync();
        fixture.Apply(new RenameSubscription(Id(1), 1, fixture.Clock.GetUtcNow(), "elsewhere"));
        await model.ConfirmRemoveMarkedCommand.ExecuteAsync().WaitAsync(Deadline);
        Assert.Equal(1, Assert.Single(fixture.Changes).ExpectedRevision);
        Assert.NotNull(fixture.Find(Id(1)));
        Assert.Equal(("Ui.BulkRemovedNone", "Ui.BulkConflictOne"),
            (model.State.BulkSummary!.Headline.Key, model.State.BulkSummary.ConflictMessage!.Key));

        await Mark(fixture, 2, 3);
        await model.RemoveMarkedCommand.ExecuteAsync();
        fixture.Apply(new RemoveSubscription(Id(3), 1, fixture.Clock.GetUtcNow()));
        await model.ReloadCommand.ExecuteAsync();
        Assert.False(model.State.IsRemovalPending);
        Assert.Equal([Id(2)], model.State.MarkedIds);
    }

    [Fact]
    public async Task ConfirmedRemoveSkipsTheRemainingWatchWhenAnAdmittedPageMoveClearsItsMark()
    {
        await using var fixture = new WatchPresentationFixture { RowsPerPage = 2 };
        for (var id = 1; id <= 4; id++) fixture.Add(id);
        var model = fixture.ViewModel;
        await model.ReloadCommand.ExecuteAsync();
        await Mark(fixture, 1, 2);
        await model.RemoveMarkedCommand.ExecuteAsync();

        var firstStarted = Barrier<bool>();
        var releaseFirst = Barrier<bool>();
        fixture.Change = async (command, token) =>
        {
            if (command.Id == Id(1))
            {
                firstStarted.TrySetResult(true);
                await releaseFirst.Task.WaitAsync(token);
            }
            return fixture.Apply(command);
        };
        fixture.ReadPage = async (cursor, token) =>
        {
            fixture.ReadPage = null;
            await firstStarted.Task.WaitAsync(token);
            return await fixture.ReadWatchPageAsync(cursor, cancellationToken: token);
        };

        Task<UiCommandOutcome> confirm = Task.FromResult(UiCommandOutcome.Unavailable);
        Task<UiCommandOutcome> next = Task.FromResult(UiCommandOutcome.Unavailable);
        try
        {
            await fixture.Dispatcher.InvokeAsync(() =>
            {
                confirm = model.ConfirmRemoveMarkedCommand.ExecuteAsync();
                next = model.NextCommand.ExecuteAsync();
            });
            Assert.Equal(UiCommandOutcome.Completed, await next.WaitAsync(Deadline));
            Assert.Equal([Id(3), Id(4)], model.State.Rows.Select(row => row.Id));
            Assert.Empty(model.State.MarkedIds);
        }
        finally { releaseFirst.TrySetResult(true); }

        Assert.Equal(UiCommandOutcome.Completed, await confirm.WaitAsync(Deadline));
        Assert.Equal(Id(1), Assert.IsType<RemoveSubscription>(Assert.Single(fixture.Changes)).Id);
        Assert.NotNull(fixture.Find(Id(2)));
        var summary = model.State.BulkSummary!;
        Assert.Equal((2, 1, 1, 0), (summary.Marked, summary.Applied, summary.Skipped, summary.NotAttempted));
        Assert.Equal("Ui.BulkSkippedOne", summary.SkippedMessage!.Key);
    }

    [Fact]
    public async Task BulkActionsWaitForAMutationAndAPendingSelectionAndStopWithTheList()
    {
        await using var fixture = new WatchPresentationFixture();
        fixture.Add(1); fixture.Add(2);
        var model = fixture.ViewModel;
        await model.SelectWatchAsync(Id(1));
        await Mark(fixture, 2);
        Assert.True(model.PauseMarkedCommand.CanExecute(null));

        var entered = Barrier<bool>(); var release = Barrier<bool>();
        fixture.Change = async (command, _) => { entered.TrySetResult(true); await release.Task; return fixture.Apply(command); };
        var pausing = model.PauseCommand.ExecuteAsync();
        await entered.Task.WaitAsync(Deadline);
        await Until(() => model.State.IsMutating);
        Assert.False(model.PauseMarkedCommand.CanExecute(null));
        Assert.False(model.RemoveMarkedCommand.CanExecute(null));
        await fixture.Dispatcher.InvokeAsync(() => model.SetMarked(Id(1), true));
        Assert.Equal([Id(2)], model.State.MarkedIds);
        release.SetResult(true);
        await pausing.WaitAsync(Deadline);
        fixture.Change = null;

        var detailsEntered = Barrier<bool>(); var detailsRelease = Barrier<bool>();
        fixture.ReadDetails = async (id, _) => { detailsEntered.TrySetResult(true); await detailsRelease.Task; return fixture.Find(id); };
        var selecting = model.SelectWatchAsync(Id(2));
        await detailsEntered.Task.WaitAsync(Deadline);
        Assert.True(model.State.SelectionPending);
        Assert.False(model.PauseMarkedCommand.CanExecute(null));
        detailsRelease.SetResult(true);
        await selecting.WaitAsync(Deadline);
        fixture.ReadDetails = null;
        Assert.True(model.PauseMarkedCommand.CanExecute(null));

        fixture.Changes.Clear();
        await model.DisposeAsync();
        Assert.Equal(UiCommandOutcome.Unavailable, await model.PauseMarkedCommand.ExecuteAsync());
        Assert.Equal(UiCommandOutcome.Unavailable, await model.RemoveMarkedCommand.ExecuteAsync());
        await fixture.Dispatcher.InvokeAsync(() => model.SetAllMarked(false));
        Assert.Equal([Id(2)], model.State.MarkedIds);
        Assert.Empty(fixture.Changes);
    }
}
