using System.Collections.Immutable;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Sources;
using SnuWatcher.Core;
using SnuWatcher.Windows.Presentation.Common;

namespace SnuWatcher.Windows.Presentation.Watches;

/// <summary>The group definition reviewed by the student and the verified candidates for that review.</summary>
public sealed record GroupAdditionSnapshot(SubscriptionSnapshot? Group, ImmutableList<CourseSearchRow> Rows,
    bool IsLoading, string? IssueKey)
{
    /// <summary>The keys explicitly selected from the current search.</summary>
    public ImmutableHashSet<SectionKey> SelectedKeys { get; init; } = [];
    /// <summary>The refusal from the most recent save attempt, if any.</summary>
    public string? SaveIssueKey { get; init; }
    /// <summary>Whether a review is open for the captured group.</summary>
    public bool IsOpen => Group is not null;
    /// <summary>Whether the selection and existing members exceed the storage bound.</summary>
    public bool ExceedsSectionLimit => Group is not null && Group.Members.Length + SelectedKeys.Count > PersistenceLimits.MaxSections;
}

/// <summary>Finds additional sections through the interactive runtime and confirms only selected result rows.</summary>
public sealed class GroupAdditionViewModel
{
    private readonly IRuntimeCourseQueries queries;
    private readonly IUiDispatcher dispatcher;
    private readonly Func<WatchListState> watchState;
    private readonly Func<bool> stopping;

    internal GroupAdditionViewModel(IRuntimeCourseQueries queries, IUiDispatcher dispatcher, TimeProvider clock,
        Func<WatchListState> watchState, Func<bool> stopping,
        Func<Func<SubscriptionChange?>, CancellationToken, Task> change, Action<string> reportError)
    {
        ArgumentNullException.ThrowIfNull(queries);
        this.queries = queries; this.dispatcher = dispatcher; this.watchState = watchState; this.stopping = stopping;
        Model = new(new(null, [], false, null), dispatcher);
        SearchCommand = new(SearchAsync, dispatcher, reportError,
            () => CanEdit(watchState()) && !Model.State.IsOpen && SelectedGroup(watchState()) is not null);
        SaveCommand = new(token => change(() => BuildChange(clock.GetUtcNow()), token), dispatcher, reportError,
            () => CanEdit(watchState()) && CanSave(Model.State));
        CancelCommand = new(_ => dispatcher.InvokeAsync(() => { if (!SaveCommand.IsExecuting) Clear(); }), dispatcher, reportError,
            () => !stopping() && Model.State.IsOpen && !SaveCommand.IsExecuting);
    }

    /// <summary>Immutable search and selection state for binding.</summary>
    public UiSnapshotModel<GroupAdditionSnapshot> Model { get; }
    /// <summary>Searches the selected group's courses.</summary>
    public UiAsyncCommand SearchCommand { get; }
    /// <summary>Submits the chosen candidates against the reviewed revision.</summary>
    public UiAsyncCommand SaveCommand { get; }
    /// <summary>Closes the review and cancels its search.</summary>
    public UiAsyncCommand CancelCommand { get; }

    /// <summary>Updates an existing candidate's selection on the dispatcher.</summary>
    public void ToggleSection(SectionKey key, bool selected)
    {
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("Section selection requires its dispatcher.");
        if (stopping() || SaveCommand.IsExecuting) return;
        var state = Model.State;
        if (state.SelectedKeys.Contains(key) == selected || !state.Rows.Any(row => row.Key == key)) return;
        Publish(state with
        {
            SelectedKeys = selected ? state.SelectedKeys.Add(key) : state.SelectedKeys.Remove(key),
            SaveIssueKey = null,
        });
    }

    internal void ShowActiveSectionLimit()
    {
        if (!stopping() && Model.State.IsOpen)
            Publish(Model.State with { SaveIssueKey = "Ui.ActiveSectionLimit" });
    }

    internal void Clear()
    {
        SearchCommand.Cancel();
        if (Model.State.IsOpen) Publish(new(null, [], false, null));
    }

    internal static SubscriptionSnapshot? SelectedGroup(WatchListState state) =>
        state.Details?.Source.Subscription is { Kind: SubscriptionKind.Group, Status: not WatchStatus.Removed } group
            ? group : null;

    private bool CanEdit(WatchListState state) => !stopping() && !state.IsLoading && !state.IsMutating && !state.SelectionPending;

    private static bool CanSave(GroupAdditionSnapshot state) =>
        !state.IsLoading && !state.SelectedKeys.IsEmpty && !state.ExceedsSectionLimit;

    private SubscriptionChange? BuildChange(DateTimeOffset now)
    {
        var state = Model.State;
        var selected = watchState();
        return !stopping() && CanSave(state) && state.Group is { } group && SelectedGroup(selected)?.Id == group.Id
            ? new AddSubscriptionSections(group.Id, group.DefinitionRevision, now,
                state.Rows.Select(row => row.Key).Where(state.SelectedKeys.Contains)) : null;
    }

    private async Task SearchAsync(CancellationToken token)
    {
        GroupAdditionSnapshot? request = null;
        await dispatcher.InvokeAsync(() =>
        {
            var state = watchState();
            if (!CanEdit(state) || SelectedGroup(state) is not { } group) return;
            request = new(group, [], true, "Ui.Loading");
            Publish(request);
        }, token).ConfigureAwait(false);
        if (request is null) return;

        try
        {
            var result = await FindSectionsAsync(request.Group!, token).ConfigureAwait(false);
            await dispatcher.InvokeAsync(() =>
            {
                if (!stopping() && !token.IsCancellationRequested && ReferenceEquals(Model.State, request)) Publish(result);
            }).ConfigureAwait(false);
        }
        finally
        {
            await dispatcher.InvokeAsync(() =>
            {
                if (!stopping() && ReferenceEquals(Model.State, request)) Publish(token.IsCancellationRequested
                    ? new(null, [], false, null) : request with { IsLoading = false, IssueKey = "Ui.DataUnavailable" });
            }).ConfigureAwait(false);
        }
    }

    private async Task<GroupAdditionSnapshot> FindSectionsAsync(SubscriptionSnapshot group, CancellationToken token)
    {
        var memberKeys = group.Members.Select(member => member.Key).ToHashSet();
        var term = group.Members[0].Key;
        var selector = string.Concat(term.SemesterCode, term.DetailSemesterCode);
        var rows = ImmutableList.CreateBuilder<CourseSearchRow>();
        var failed = false;
        var partial = false;
        foreach (var course in group.Members.Select(member => member.Key.CourseCode).Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            // The interactive gateway verifies this selector against the catalog before searching.
            var query = new CourseSearchQuery(term.Year, selector, course);
            var read = await queries.SearchAsync(query, token).ConfigureAwait(false);
            if (read.Data is not { } data || data.Query != query)
            {
                failed = true;
                continue;
            }
            partial |= read.Status == SourceReadStatus.Partial;
            foreach (var row in data.Rows)
            {
                var key = row.Key;
                if (key.Year != term.Year || key.SemesterCode != term.SemesterCode
                    || key.DetailSemesterCode != term.DetailSemesterCode || key.CourseCode != course)
                    partial = true;
                else if (!memberKeys.Contains(key))
                    rows.Add(row);
            }
        }
        var issue = failed ? "Ui.DataUnavailable" : partial ? "Ui.PartialResults"
            : rows.Count == 0 ? "Ui.NoOtherSections" : null;
        return new(group, rows.ToImmutable(), false, issue);
    }

    private void Publish(GroupAdditionSnapshot snapshot)
    {
        Model.Replace(snapshot);
        SearchCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }
}
