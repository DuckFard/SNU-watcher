using SnuWatcher.Application.Persistence;

namespace SnuWatcher.Application.Monitoring.Hosting;

/// <summary>Retention window and cadence. Alert history is never part of this window.</summary>
public sealed record HistoryRetentionOptions
{
    public HistoryRetentionOptions(TimeSpan? maximumAge = null, TimeSpan? interval = null)
    {
        MaximumAge = maximumAge ?? TimeSpan.FromDays(7);
        Interval = interval ?? TimeSpan.FromDays(1);
        if (MaximumAge < TimeSpan.FromDays(1) || MaximumAge > TimeSpan.FromDays(365)) throw new ArgumentOutOfRangeException(nameof(maximumAge));
        if (Interval < TimeSpan.FromMinutes(1) || Interval > TimeSpan.FromDays(7)) throw new ArgumentOutOfRangeException(nameof(interval));
    }
    public TimeSpan MaximumAge { get; }
    public TimeSpan Interval { get; }
}

/// <summary>
/// One pass right after startup recovery, then one per interval. Each step is one short store transaction,
/// so checks and deliveries queue behind at most one step. Cancellation is observed between steps; a started
/// step commits or rolls back whole. A failed pass is not a runtime failure: monitoring and delivery continue
/// and the next interval retries. The actor ends only through cancellation.
/// </summary>
internal sealed class HistoryRetentionActor(IHistoryRetentionStore store, TimeProvider clock, HistoryRetentionOptions options)
{
    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                var cutoff = clock.GetUtcNow() - options.MaximumAge;
                HistoryRetentionCursor? cursor = null;
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    cursor = (await store.PruneHistoryAsync(cursor, cutoff, cancellationToken).ConfigureAwait(false)).Next;
                }
                while (cursor is not null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            // Committed steps stay committed; the keep set is evaluated again from scratch on the next pass.
            catch (Exception error) when (error is not OutOfMemoryException) { }
            await Task.Delay(options.Interval, clock, cancellationToken).ConfigureAwait(false);
        }
    }
}
