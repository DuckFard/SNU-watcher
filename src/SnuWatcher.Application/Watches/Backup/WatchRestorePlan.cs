using System.Collections.Immutable;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Persistence;

namespace SnuWatcher.Application.Watches.Backup;

/// <summary>
/// What a restore would do, decided against the watches this app has now. A watch whose identity already exists here,
/// including a removed one, is left alone; removed watches are never brought back. An entry saved as expired, or whose
/// last day has ended, is skipped. Everything else is added. Nothing is changed by planning.
/// </summary>
public sealed record WatchRestorePlan
{
    private WatchRestorePlan(int total, ImmutableArray<WatchBackupEntry> toAdd, int alreadyPresent, int skipped)
    { Total = total; ToAdd = toAdd; AlreadyPresent = alreadyPresent; Skipped = skipped; }

    /// <summary>Watches in the file.</summary>
    public int Total { get; }
    /// <summary>Entries that will be created, in file order.</summary>
    public ImmutableArray<WatchBackupEntry> ToAdd { get; }
    /// <summary>Entries whose identity is already saved here, in any state.</summary>
    public int AlreadyPresent { get; }
    /// <summary>Entries not restored because their end date has passed.</summary>
    public int Skipped { get; }

    /// <summary>Plans against the identities saved here in any state, including removed.</summary>
    public static WatchRestorePlan Create(WatchBackupDocument document, IEnumerable<Guid> saved, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(saved);
        var known = saved.ToHashSet();
        var add = ImmutableArray.CreateBuilder<WatchBackupEntry>();
        int present = 0, skipped = 0;
        foreach (var entry in document.Watches)
        {
            if (known.Contains(entry.Id)) present++;
            else if (entry.IsExpiredAt(nowUtc)) skipped++;
            else add.Add(entry);
        }
        return new(document.Watches.Length, add.ToImmutable(), present, skipped);
    }
}

/// <summary>Whether a restore attempted every planned watch or stopped early.</summary>
public enum WatchRestoreStop { Completed, Failed, Canceled }

/// <summary>
/// The known outcome of one restore. <see cref="Added"/> counts watches whose creation was confirmed.
/// </summary>
public sealed record WatchRestoreResult
{
    public WatchRestoreResult(int planned, int added, int refused, WatchRestoreStop stop)
    {
        if (planned < 0 || added < 0 || added > planned || refused < 0 || refused > planned - added || !Enum.IsDefined(stop)
            || stop == WatchRestoreStop.Completed && refused != planned - added) throw new ArgumentOutOfRangeException(nameof(added));
        Planned = planned; Added = added; Refused = refused; Stop = stop;
    }

    public int Planned { get; }
    public int Added { get; }
    /// <summary>Watches refused because adding them would exceed the active section limit.</summary>
    public int Refused { get; }
    public WatchRestoreStop Stop { get; }
}

/// <summary>
/// Adds planned watches one at a time through admitted runtime commands, so each creation goes through
/// <see cref="WatchManagementService"/> and its shared lifecycle gate. It never contacts SNU.
/// </summary>
public static class WatchRestoreRunner
{
    /// <summary>
    /// Counts watches refused by the active section limit and continues. Other failures and cancellation stop the
    /// restore, preserving confirmed additions.
    /// </summary>
    public static async Task<WatchRestoreResult> RestoreAsync(WatchRestorePlan plan, IRuntimeWatchCommands commands,
        TimeProvider clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(clock);
        int added = 0, refused = 0;
        foreach (var entry in plan.ToAdd)
        {
            if (cancellationToken.IsCancellationRequested) return new(plan.ToAdd.Length, added, refused, WatchRestoreStop.Canceled);
            var command = entry.ToNewSubscription(clock.GetUtcNow());
            SubscriptionSnapshot created;
            try
            {
                created = entry.Status == WatchBackupStatus.Paused
                    ? await commands.CreatePausedAsync(command, cancellationToken).ConfigureAwait(false)
                    : await commands.CreateAsync(command, cancellationToken).ConfigureAwait(false);
            }
            catch (ActiveSectionLimitException)
            {
                refused++;
                continue;
            }
            catch (OperationCanceledException)
            {
                // An admitted create may still commit; restoring again later adds it only if it is missing.
                return new(plan.ToAdd.Length, added, refused, WatchRestoreStop.Canceled);
            }
            catch (Exception error) when (IsRefusal(error)) { return new(plan.ToAdd.Length, added, refused, WatchRestoreStop.Failed); }
            if (created.Id != entry.Id) throw new InvalidOperationException("The runtime returned another watch.");
            added++;
        }
        return new(plan.ToAdd.Length, added, refused, WatchRestoreStop.Completed);
    }

    // Admission closed, store bounds or conflicts, and the runtime's wrapped saved-state failure all arrive as these.
    private static bool IsRefusal(Exception error) =>
        error is ArgumentException or KeyNotFoundException || error is InvalidOperationException and not ObjectDisposedException;
}