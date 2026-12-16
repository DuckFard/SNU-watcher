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
    private WatchRestorePlan(int total, ImmutableArray<WatchBackupEntry> toAdd, int alreadyPresent, int skipped,
        ImmutableArray<WatchBackupEntry> previouslyRemoved)
    { Total = total; ToAdd = toAdd; AlreadyPresent = alreadyPresent; Skipped = skipped; PreviouslyRemoved = previouslyRemoved; }

    /// <summary>Watches in the file.</summary>
    public int Total { get; }
    /// <summary>Entries that will be created, in file order.</summary>
    public ImmutableArray<WatchBackupEntry> ToAdd { get; }
    /// <summary>Entries whose identity is saved here as an active, paused or expired watch.</summary>
    public int AlreadyPresent { get; }
    /// <summary>Entries not restored because their end date has passed.</summary>
    public int Skipped { get; }
    /// <summary>Entries matching removed watches, in file order.</summary>
    public ImmutableArray<WatchBackupEntry> PreviouslyRemoved { get; }

    /// <summary>Plans against the identities saved here in any state, including removed.</summary>
    public static WatchRestorePlan Create(WatchBackupDocument document, IReadOnlyDictionary<Guid, WatchStatus> saved, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(saved);
        var add = ImmutableArray.CreateBuilder<WatchBackupEntry>();
        var removed = ImmutableArray.CreateBuilder<WatchBackupEntry>();
        int present = 0, skipped = 0;
        foreach (var entry in document.Watches)
        {
            if (saved.TryGetValue(entry.Id, out var status))
            {
                if (status == WatchStatus.Removed) removed.Add(entry);
                else present++;
            }
            else if (entry.IsExpiredAt(nowUtc)) skipped++;
            else add.Add(entry);
        }
        return new(document.Watches.Length, add.ToImmutable(), present, skipped, removed.ToImmutable());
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
    /// <summary>Entries matching removed watches when the restore was confirmed.</summary>
    public ImmutableArray<WatchBackupEntry> PreviouslyRemoved { get; internal init; } = [];
}

/// <summary>
/// Adds planned watches one at a time through admitted runtime commands, so each creation goes through
/// <see cref="WatchManagementService"/> and its shared lifecycle gate. It never contacts SNU.
/// </summary>
public static class WatchRestoreRunner
{
    /// <summary>
    /// Counts watches refused by the active section limit and continues. Cancellation, other failures except
    /// <see cref="OutOfMemoryException"/>, and a returned watch with the wrong identity stop the restore and
    /// return the confirmed addition and refusal counts.
    /// </summary>
    public static async Task<WatchRestoreResult> RestoreAsync(WatchRestorePlan plan, IRuntimeWatchCommands commands,
        TimeProvider clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(clock);
        int added = 0, refused = 0;
        WatchRestoreResult Finish(WatchRestoreStop stop) =>
            new(plan.ToAdd.Length, added, refused, stop) { PreviouslyRemoved = plan.PreviouslyRemoved };
        foreach (var entry in plan.ToAdd)
        {
            if (cancellationToken.IsCancellationRequested) return Finish(WatchRestoreStop.Canceled);
            try
            {
                var command = entry.ToNewSubscription(clock.GetUtcNow());
                var created = entry.Status == WatchBackupStatus.Paused
                    ? await commands.CreatePausedAsync(command, cancellationToken).ConfigureAwait(false)
                    : await commands.CreateAsync(command, cancellationToken).ConfigureAwait(false);
                if (created.Id != entry.Id) return Finish(WatchRestoreStop.Failed);
            }
            catch (ActiveSectionLimitException)
            {
                refused++;
                continue;
            }
            catch (OperationCanceledException)
            {
                // An admitted create may still commit; restoring again later adds it only if it is missing.
                return Finish(WatchRestoreStop.Canceled);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return Finish(WatchRestoreStop.Failed);
            }
            added++;
        }
        return Finish(WatchRestoreStop.Completed);
    }
}
