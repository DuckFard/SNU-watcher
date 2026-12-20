using System.Collections.Immutable;
using SnuWatcher.Application.Monitoring.Health;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation;
using SnuWatcher.Application.Presentation.Reads;
using SnuWatcher.Core;

namespace SnuWatcher.Windows.Presentation.Watches;

/// <summary>One replacement UI snapshot. A collapsed group has no measured member health.</summary>
public sealed record WatchListState
{
    internal WatchListState() { }
    /// <summary>Only the current bounded page.</summary>
    public ImmutableArray<WatchRow> Rows { get; internal init; } = [];
    /// <summary>Whether the first page was read successfully.</summary>
    public bool IsLoaded { get; internal init; }
    /// <summary>Whether a bounded page read owns the paging controls.</summary>
    public bool IsLoading { get; internal init; }
    /// <summary>One-based position, without claiming a total page count.</summary>
    public long PageNumber { get; internal init; } = 1;
    /// <summary>Whether a retained backward cursor exists.</summary>
    public bool HasPrevious { get; internal init; }
    /// <summary>Whether the source page has another forward cursor.</summary>
    public bool HasNext { get; internal init; }
    /// <summary>Older backward positions were discarded; First still reaches the beginning.</summary>
    public bool BackHistoryLimited { get; internal init; }
    /// <summary>Current action message resource key, never a raw exception.</summary>
    public string? MessageKey { get; internal init; }
    /// <summary>Paging notice independent of a mutation receipt.</summary>
    public string? PagingNoticeKey { get; internal init; }
    /// <summary>Stable selection, including a watch outside the visible page.</summary>
    public Guid? SelectedId { get; internal init; }
    /// <summary>All current members from one atomic details read.</summary>
    public WatchDetailsView? Details { get; internal init; }
    /// <summary>The exact member to refresh manually.</summary>
    public SectionKey? SelectedMemberKey { get; internal init; }
    /// <summary>Whether the latest selected details are pending.</summary>
    public bool SelectionPending { get; internal init; }
    /// <summary>Whether a definition mutation owns the controls.</summary>
    public bool IsMutating { get; internal init; }
    /// <summary>Editable label, separate from the confirmed definition.</summary>
    public string RenameText { get; internal init; } = "";
    /// <summary>Whether the next expiry edit removes the boundary.</summary>
    public bool NoExpiry { get; internal init; } = true;
    /// <summary>Korea calendar date chosen in the editor.</summary>
    public DateTime? ExpiryDate { get; internal init; }
    /// <summary>Watches marked for a bulk action; always a subset of the visible page, separate from the selection.</summary>
    public ImmutableHashSet<Guid> MarkedIds { get; internal init; } = [];
    /// <summary>The marked rows a pending removal names, captured with their revisions when it was asked; empty when none is pending.</summary>
    public ImmutableArray<WatchRow> PendingRemoval { get; internal init; } = [];
    /// <summary>The latest bulk action's result, or null.</summary>
    public WatchBulkSummary? BulkSummary { get; internal init; }
    /// <summary>Whether Remove marked is waiting for its confirmation.</summary>
    public bool IsRemovalPending => !PendingRemoval.IsDefaultOrEmpty;
    /// <summary>The confirmation question, naming how many watches would be removed.</summary>
    public WatchCountMessage? RemovalPrompt => IsRemovalPending
        ? new(PendingRemoval.Length == 1 ? "Ui.BulkRemovePromptOne" : "Ui.BulkRemovePrompt", PendingRemoval.Length) : null;
    /// <summary>Whether every row on a non-empty page is marked.</summary>
    public bool AllMarked => !Rows.IsDefaultOrEmpty && Rows.All(row => MarkedIds.Contains(row.Id));
    /// <summary>Whether marks may change now.</summary>
    public bool CanMark => IsLoaded && !IsLoading && !IsMutating && !IsRemovalPending && !Rows.IsDefaultOrEmpty;

    internal WatchListState WithMarks(ImmutableHashSet<Guid> ids) => this with
    {
        MarkedIds = ids,
        Rows = Rows.Select(row =>
        {
            var marked = ids.Contains(row.Id);
            return row.IsMarked == marked ? row : row with { IsMarked = marked };
        }).ToImmutableArray(),
    };
}

/// <summary>A localized sentence: a Ui.* format key and the counts it names.</summary>
public sealed record WatchCountMessage
{
    internal WatchCountMessage(string key, int count = 0, int total = 0) { Key = key; Count = count; Total = total; }
    /// <summary>Ui.* resource key of a format with up to two numbers.</summary>
    public string Key { get; }
    /// <summary>The first number.</summary>
    public int Count { get; }
    /// <summary>The second number, when the format has one.</summary>
    public int Total { get; }
    /// <summary>Readable text if this is ever announced as an item.</summary>
    public override string ToString() => Key;
}

/// <summary>The bulk lifecycle actions.</summary>
public enum WatchBulkAction
{
    /// <summary>Pause marked effective-active watches.</summary>
    Pause,
    /// <summary>Resume marked paused or expired watches whose expiry has not passed.</summary>
    Resume,
    /// <summary>Remove marked watches after confirmation.</summary>
    Remove,
}

/// <summary>What one bulk action did. Counts never claim more than each watch's own result proves.</summary>
public sealed record WatchBulkSummary
{
    private readonly int selectionSkipped;

    internal WatchBulkSummary(WatchBulkAction action, int marked, int applied, int ineligible, int selectionSkipped,
        int conflicts, int failed, int limitRefusals, int uncertain, int notAttempted, bool reloadFailed)
    {
        Action = action; Marked = marked; Applied = applied; Skipped = ineligible + selectionSkipped; Conflicts = conflicts; Failed = failed;
        this.selectionSkipped = selectionSkipped;
        LimitRefusals = limitRefusals;
        Uncertain = uncertain; NotAttempted = notAttempted; ReloadFailed = reloadFailed;
    }
    /// <summary>The action applied.</summary>
    public WatchBulkAction Action { get; }
    /// <summary>Marked watches the action was asked for.</summary>
    public int Marked { get; }
    /// <summary>Watches whose change was saved.</summary>
    public int Applied { get; }
    /// <summary>Watches that were ineligible or no longer marked on the current page.</summary>
    public int Skipped { get; }
    /// <summary>Watches that changed elsewhere since they were shown.</summary>
    public int Conflicts { get; }
    /// <summary>Watches whose change failed without being saved.</summary>
    public int Failed { get; }
    /// <summary>Watches that could not be resumed because of the active section limit.</summary>
    public int LimitRefusals { get; }
    /// <summary>Watches whose change was interrupted with an unknown result.</summary>
    public int Uncertain { get; }
    /// <summary>Watches not tried because the action was canceled first.</summary>
    public int NotAttempted { get; }
    /// <summary>Whether the page or details could not be loaded afterwards.</summary>
    public bool ReloadFailed { get; }

    private string Verb => Action switch { WatchBulkAction.Pause => "Paused", WatchBulkAction.Resume => "Resumed", _ => "Removed" };
    /// <summary>"3 watches paused." or "2 of 3 watches paused."</summary>
    public WatchCountMessage Headline => Applied == 0 ? new($"Ui.Bulk{Verb}None")
        : Applied == Marked ? new(Applied == 1 ? $"Ui.Bulk{Verb}One" : $"Ui.Bulk{Verb}", Applied)
        : new($"Ui.Bulk{Verb}Some", Applied, Marked);
    /// <summary>Watches that were ineligible or no longer marked on the current page.</summary>
    public WatchCountMessage? SkippedMessage => Skipped == 0 ? null
        : Counted(selectionSkipped > 0 ? "Ui.BulkSkipped"
            : Action == WatchBulkAction.Pause ? "Ui.BulkSkippedPause" : "Ui.BulkSkippedResume", Skipped);
    /// <summary>Watches that changed elsewhere.</summary>
    public WatchCountMessage? ConflictMessage => Conflicts == 0 ? null : Counted("Ui.BulkConflict", Conflicts);
    /// <summary>Watches that could not be changed.</summary>
    public WatchCountMessage? FailedMessage => Failed == 0 ? null : Counted("Ui.BulkFailed", Failed);
    /// <summary>Watches that could not be resumed because of the active section limit.</summary>
    public WatchCountMessage? LimitMessage => LimitRefusals == 0 ? null : Counted("Ui.BulkLimit", LimitRefusals);
    /// <summary>A watch whose result is unknown; at most one, because changes run one at a time.</summary>
    public WatchCountMessage? UncertainMessage => Uncertain == 0 ? null : new("Ui.BulkUncertain", Uncertain);
    /// <summary>Watches not tried.</summary>
    public WatchCountMessage? NotAttemptedMessage => NotAttempted == 0 ? null : Counted("Ui.BulkNotAttempted", NotAttempted);
    /// <summary>The list may be out of date.</summary>
    public WatchCountMessage? ReloadFailedMessage => ReloadFailed ? new("Ui.BulkReloadFailed") : null;

    private static WatchCountMessage Counted(string key, int count) => new(count == 1 ? key + "One" : key, count);
}

/// <summary>One visible definition and its optional single-section state.</summary>
public sealed record WatchRow
{
    internal WatchRow(WatchDefinitionSummary definition, SectionHealthSnapshot? health, WatchStatus status, string? termLabel)
    { Definition = definition; Health = health; Status = status; TermLabel = termLabel; }
    /// <summary>The exact immutable definition summary.</summary>
    public WatchDefinitionSummary Definition { get; }
    /// <summary>Null for collapsed groups, whose coverage is unmeasured.</summary>
    public SectionHealthSnapshot? Health { get; }
    /// <summary>Effective lifecycle, independent of source health.</summary>
    public WatchStatus Status { get; }
    /// <summary>Source-derived display hint only, never term authority.</summary>
    public string? TermLabel { get; }
    /// <summary>Stable watch identity.</summary>
    public Guid Id => Definition.Id;
    /// <summary>Whether the current page's marked IDs include this watch.</summary>
    public bool IsMarked { get; internal init; }
    /// <summary>Original saved label.</summary>
    public string Label => Definition.Label;
    /// <summary>Full academic identity used for grouping.</summary>
    public AcademicTermIdentity Term => Definition.Term;
    /// <summary>Exact member count, including unloaded groups.</summary>
    public int MemberCount => Definition.MemberCount;
    /// <summary>Exact code and leading-zero section, when a single-section watch.</summary>
    public string Identifier => Health is null ? "—" : WatchFormatting.Identifier(Health.Key);
    /// <summary>Last known count pair, even if unavailable now.</summary>
    public string CountsText => WatchFormatting.Counts(Health);
    /// <summary>Lifecycle resource key.</summary>
    public string StatusKey => WatchFormatting.Status(Status);
    /// <summary>No full/open claim is made for an unmeasured group.</summary>
    public string AvailabilityKey => Health is null ? "Ui.GroupUnmeasured" : WatchFormatting.Availability(Health.Availability);
    /// <summary>Current data-health key.</summary>
    public string DataStateKey => Health is null ? "Ui.GroupUnmeasured" : WatchFormatting.DataState(Health.DataState);
    /// <summary>Original last successful observation, formatted in Korea time.</summary>
    public string LastSuccessText => WatchFormatting.Time(Health?.LastSuccessfulAtUtc);
    /// <summary>The row's accessible name: WPF names a grid row after its item, so this is what a screen reader says.</summary>
    public override string ToString() => AccessibleName.Of(Label, Health is null ? null : Identifier);
}

/// <summary>One selected membership with pure health derived from one evaluation instant.</summary>
public sealed record WatchDetailsView
{
    internal WatchDetailsView(WatchDetailsSnapshot source, GroupHealthSnapshot health, IEnumerable<WatchMemberRow> members)
    { Source = source; Health = health; Members = members.ToImmutableArray(); }
    /// <summary>Exact atomic source for local age-only reprojection.</summary>
    public WatchDetailsSnapshot Source { get; }
    /// <summary>Coverage and lifecycle for the entire current membership.</summary>
    public GroupHealthSnapshot Health { get; }
    /// <summary>Every exact member, with no truncation.</summary>
    public ImmutableArray<WatchMemberRow> Members { get; }
    /// <summary>Original saved label.</summary>
    public string Label => Source.Subscription.Label;
    /// <summary>Current verified coverage, separate from apparent availability.</summary>
    public string CoverageText => $"{Health.CoverageCount}/{Health.MemberCount}";
    /// <summary>Lifecycle key.</summary>
    public string StatusKey => WatchFormatting.Status(Health.EffectiveWatchStatus);
    /// <summary>All-full is possible only with complete current coverage.</summary>
    public string AvailabilityKey => WatchFormatting.Availability(Health.Availability);
}

/// <summary>One member's unchanged counts and original timestamps alongside current health.</summary>
public sealed record WatchMemberRow
{
    internal WatchMemberRow(SectionHealthSnapshot health) => Health = health;
    /// <summary>Pure health projection retaining historical facts.</summary>
    public SectionHealthSnapshot Health { get; }
    /// <summary>Full identity for selection and manual refresh.</summary>
    public SectionKey Key => Health.Key;
    /// <summary>Exact code and leading-zero section.</summary>
    public string Identifier => WatchFormatting.Identifier(Key);
    /// <summary>Last known count pair; not a claim of current availability.</summary>
    public string CountsText => WatchFormatting.Counts(Health);
    /// <summary>Apparent seats only when current, otherwise unavailable.</summary>
    public string CurrentSeatsText => Health.Availability == AvailabilityState.Unknown ? "—"
        : Health.LastKnownCounts!.Value.ApparentSeats.ToString(System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>Current health resource key.</summary>
    public string DataStateKey => WatchFormatting.DataState(Health.DataState);
    /// <summary>Current availability resource key.</summary>
    public string AvailabilityKey => WatchFormatting.Availability(Health.Availability);
    /// <summary>Latest check result, independent of last success.</summary>
    public string OutcomeKey => WatchFormatting.Outcome(Health.LatestOutcome);
    /// <summary>Last successful source time in Korea time.</summary>
    public string LastSuccessText => WatchFormatting.Time(Health.LastSuccessfulAtUtc);
    /// <summary>Latest completed attempt time in Korea time.</summary>
    public string LastCheckText => WatchFormatting.Time(Health.LastCompletedAttemptAtUtc);
    /// <summary>The row's accessible name: WPF names a grid row after its item, so this is what a screen reader says.</summary>
    public override string ToString() => AccessibleName.Of(Identifier);
    /// <summary>Localized age of the original successful observation in its largest whole unit.</summary>
    public WatchCountMessage AgeMessage => Health.Age switch
    {
        null => new("Ui.AgeUnknown"),
        { Days: > 0 } age => new(age.Days == 1 ? "Ui.AgeDay" : "Ui.AgeDays", age.Days),
        { Hours: > 0 } age => new(age.Hours == 1 ? "Ui.AgeHour" : "Ui.AgeHours", age.Hours),
        { Minutes: > 0 } age => new(age.Minutes == 1 ? "Ui.AgeMinute" : "Ui.AgeMinutes", age.Minutes),
        _ => new("Ui.AgeUnderMinute"),
    };
}
