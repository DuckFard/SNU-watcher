using System.Collections.Concurrent;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Sources;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Common;
using Xunit;
using static SnuWatcher.Windows.Tests.Presentation.Watches.WatchPresentationFixture;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

public sealed class GroupAdditionViewModelTests
{
    private static readonly SectionKey First = Key("001");
    private static readonly SectionKey Second = Key("002", "F32.103");
    private static readonly SectionKey Candidate = Key("003");
    private static readonly SourceProblem Problem = new(SourceProblemKind.Unavailable, "source_unavailable");

    [Fact]
    public async Task SearchesDistinctCoursesInSavedTermAndOnlyAddsCheckedVerifiedRows()
    {
        await using var fixture = new WatchPresentationFixture();
        var queries = new ConcurrentQueue<CourseSearchQuery>();
        var otherCandidate = Key("003", Second.CourseCode);
        var wrongTerm = new SectionKey(First.Year - 1, First.SemesterCode, First.DetailSemesterCode, First.CourseCode, "004", "000");
        fixture.Search = (query, _) =>
        {
            queries.Enqueue(query);
            return Task.FromResult(query.CourseCode == First.CourseCode
                ? Read(fixture, query, SourceReadStatus.Partial, First, Candidate, wrongTerm, otherCandidate)
                : Read(fixture, query, SourceReadStatus.Complete, Second, otherCandidate));
        };
        fixture.Add(1, status: WatchStatus.Paused, sections: [fixture.Current(First), fixture.Current(Second), fixture.Current(Key("009"))]);
        var model = fixture.ViewModel;
        await model.SelectWatchAsync(Id(1));
        var additions = model.Additions;

        Assert.True(model.CanAddSections);
        Assert.Equal(UiCommandOutcome.Completed, await additions.SearchCommand.ExecuteAsync());
        Assert.Equal(new[] { First.CourseCode, Second.CourseCode }, queries.Select(query => query.CourseCode));
        Assert.All(queries, query =>
        {
            Assert.Equal(First.Year, query.Year);
            Assert.Equal(First.SemesterCode + First.DetailSemesterCode, query.TermSelector);
            Assert.Null(query.Page);
        });
        Assert.Equal("Ui.PartialResults", additions.Model.State.IssueKey);
        Assert.Equal([Candidate, otherCandidate], additions.Model.State.Rows.Select(row => row.Key));
        var rows = additions.Model.State.Rows;
        Assert.Empty(fixture.Changes);
        Assert.False(additions.SaveCommand.CanExecute(null));
        await fixture.Dispatcher.InvokeAsync(() => additions.ToggleSection(wrongTerm, true));
        Assert.False(additions.SaveCommand.CanExecute(null));
        await fixture.Dispatcher.InvokeAsync(() => additions.ToggleSection(Candidate, true));
        Assert.Same(rows, additions.Model.State.Rows);
        Assert.Equal(UiCommandOutcome.Completed, await additions.SaveCommand.ExecuteAsync());
        var command = Assert.IsType<AddSubscriptionSections>(Assert.Single(fixture.Changes));
        Assert.Equal(Id(1), command.Id);
        Assert.Equal(1, command.ExpectedRevision);
        Assert.Equal(Candidate, Assert.Single(command.Sections));
        Assert.False(additions.Model.State.IsOpen);
        Assert.Equal("Ui.WatchSaved", model.State.MessageKey);
        Assert.Contains(model.State.Details!.Members, row => row.Key == Candidate);
    }

    [Fact]
    public async Task ActiveSectionLimitAppearsInTheAdditionPanelAndPreservesTheSelection()
    {
        await using var fixture = new WatchPresentationFixture();
        AddGroup(fixture);
        fixture.Search = (query, _) => Task.FromResult(Read(fixture, query, SourceReadStatus.Complete,
            query.CourseCode == First.CourseCode ? Candidate : Second));
        fixture.Change = (_, _) => Task.FromException<SubscriptionSnapshot>(new ActiveSectionLimitException());
        var model = fixture.ViewModel;
        await model.SelectWatchAsync(Id(1));
        var additions = model.Additions;
        await additions.SearchCommand.ExecuteAsync();
        await fixture.Dispatcher.InvokeAsync(() => additions.ToggleSection(Candidate, true));

        await additions.SaveCommand.ExecuteAsync();

        Assert.Equal("Ui.ActiveSectionLimit", additions.Model.State.SaveIssueKey);
        Assert.Null(model.State.MessageKey);
        Assert.Equal(Candidate, Assert.Single(additions.Model.State.SelectedKeys));
        Assert.Equal(2, model.State.Details!.Members.Length);
        await fixture.Dispatcher.InvokeAsync(() => additions.ToggleSection(Candidate, false));
        Assert.Null(additions.Model.State.SaveIssueKey);
    }

    [Fact]
    public async Task ConflictUsesOriginalRevisionAfterDetailsReloadAndClearsCandidates()
    {
        await using var fixture = new WatchPresentationFixture();
        AddGroup(fixture);
        fixture.Search = (query, _) => Task.FromResult(Read(fixture, query, SourceReadStatus.Complete,
            query.CourseCode == First.CourseCode ? Candidate : Second));
        var model = fixture.ViewModel;
        await model.SelectWatchAsync(Id(1));
        var additions = model.Additions;
        await additions.SearchCommand.ExecuteAsync();
        fixture.Apply(new RenameSubscription(Id(1), 1, fixture.Clock.GetUtcNow(), "New label"));
        await model.ReloadCommand.ExecuteAsync();
        Assert.Equal(2, model.State.Details!.Source.Subscription.DefinitionRevision);
        await fixture.Dispatcher.InvokeAsync(() => additions.ToggleSection(Candidate, true));

        await additions.SaveCommand.ExecuteAsync();

        Assert.Equal(1, Assert.IsType<AddSubscriptionSections>(Assert.Single(fixture.Changes)).ExpectedRevision);
        Assert.False(additions.Model.State.IsOpen);
        Assert.Empty(additions.Model.State.Rows);
        Assert.Equal("Ui.WatchConflict", model.State.MessageKey);
        Assert.Equal("New label", model.State.Details!.Label);
    }

    [Theory]
    [InlineData(WatchStatus.Active)]
    [InlineData(WatchStatus.Paused)]
    public async Task ConfirmingAdditionRepublishesLifecycleAvailabilityWithoutAnotherUiEvent(WatchStatus status)
    {
        await using var fixture = new WatchPresentationFixture();
        fixture.Add(1, status: status, sections: [fixture.Current(First), fixture.Current(Second)]);
        fixture.Search = (query, _) => Task.FromResult(Read(fixture, query, SourceReadStatus.Complete,
            query.CourseCode == First.CourseCode ? Candidate : Second));
        var model = fixture.ViewModel;
        await model.SelectWatchAsync(Id(1));
        var additions = model.Additions;
        await additions.SearchCommand.ExecuteAsync();
        await fixture.Dispatcher.InvokeAsync(() => additions.ToggleSection(Candidate, true));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Change = async (command, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return fixture.Apply(command);
        };
        var save = additions.SaveCommand.ExecuteAsync();
        var deadline = TimeSpan.FromSeconds(5);
        Task[] restored;
        try
        {
            await entered.Task.WaitAsync(deadline);
            Assert.False(model.PauseCommand.CanExecute(null));
            Assert.False(model.ResumeCommand.CanExecute(null));
            Assert.False(model.RemoveCommand.CanExecute(null));
            var lifecycle = status == WatchStatus.Active ? model.PauseCommand : model.ResumeCommand;
            restored = new[] { lifecycle, model.RemoveCommand }.Select(WhenEnabled).ToArray();
        }
        finally { release.TrySetResult(); }

        Assert.Equal(UiCommandOutcome.Completed, await save.WaitAsync(deadline));
        await Task.WhenAll(restored).WaitAsync(deadline);
        Assert.Equal(status == WatchStatus.Active, model.PauseCommand.CanExecute(null));
        Assert.Equal(status == WatchStatus.Paused, model.ResumeCommand.CanExecute(null));
        Assert.True(model.RemoveCommand.CanExecute(null));
        Assert.Equal("Ui.WatchSaved", model.State.MessageKey);
    }

    private static Task WhenEnabled(UiAsyncCommand command)
    {
        var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        command.CanExecuteChanged += (_, _) => { if (command.CanExecute(null)) enabled.TrySetResult(); };
        return enabled.Task;
    }

    [Theory]
    [InlineData(SourceReadStatus.Complete, "Ui.NoOtherSections")]
    [InlineData(SourceReadStatus.Partial, "Ui.PartialResults")]
    [InlineData(SourceReadStatus.Failed, "Ui.DataUnavailable")]
    public async Task EmptyPartialAndFailedSearchesReportTheirOwnEvidence(SourceReadStatus status, string issue)
    {
        await using var fixture = new WatchPresentationFixture();
        AddGroup(fixture);
        fixture.Add(2);
        fixture.Search = (query, _) => Task.FromResult(Read(fixture, query, status));
        var model = fixture.ViewModel;
        var additions = model.Additions;
        await model.SelectWatchAsync(Id(1));
        await additions.SearchCommand.ExecuteAsync();
        Assert.Equal(issue, additions.Model.State.IssueKey);
        Assert.False(additions.SaveCommand.CanExecute(null));
        await model.SelectWatchAsync(Id(2));
        Assert.False(model.CanAddSections);
        Assert.False(additions.Model.State.IsOpen);
        Assert.Equal(UiCommandOutcome.Unavailable, await additions.SearchCommand.ExecuteAsync());
    }

    [Fact]
    public async Task CancelDetachesTheCurrentSearchAndStopsTheRemainingCourses()
    {
        await using var fixture = new WatchPresentationFixture();
        AddGroup(fixture);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        fixture.Search = async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Expected cancellation.");
        };
        await fixture.ViewModel.SelectWatchAsync(Id(1));
        var additions = fixture.ViewModel.Additions;
        var pending = additions.SearchCommand.ExecuteAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(additions.Model.State.IsLoading);
        await additions.CancelCommand.ExecuteAsync();

        Assert.Equal(UiCommandOutcome.Canceled, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, calls);
        Assert.False(additions.Model.State.IsOpen);
        Assert.Empty(fixture.Changes);
    }

    private static void AddGroup(WatchPresentationFixture fixture) =>
        fixture.Add(1, sections: [fixture.Current(First), fixture.Current(Second)]);

    private static SourceRead<CourseSearchData> Read(WatchPresentationFixture fixture, CourseSearchQuery query,
        SourceReadStatus status, params SectionKey[] keys)
    {
        var now = fixture.Clock.GetUtcNow();
        return new(status, status == SourceReadStatus.Failed ? null : new(query,
            keys.Select(key => new CourseSearchRow(key, "Course", "Instructor", null, null, null, null, null, null, now)), 1),
            status == SourceReadStatus.Complete ? [] : [Problem], now);
    }
}
