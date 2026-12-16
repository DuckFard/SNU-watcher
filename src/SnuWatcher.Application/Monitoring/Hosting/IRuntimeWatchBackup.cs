using System.Collections.Immutable;
using SnuWatcher.Application.Persistence;

namespace SnuWatcher.Application.Monitoring.Hosting;

/// <summary>Admitted runtime reads used by watch backup and restore.</summary>
public interface IRuntimeWatchBackup
{
    /// <summary>Every saved watch that is not removed, read on the store's background lane.</summary>
    Task<ImmutableArray<SubscriptionSnapshot>> ListSubscriptionsAsync(CancellationToken cancellationToken = default);
    /// <summary>The current status for each matching watch, read on the store's background lane.</summary>
    Task<ImmutableDictionary<Guid, WatchStatus>> FindSavedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
}
