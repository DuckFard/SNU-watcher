using System.Collections.Immutable;
using SnuWatcher.Application.Persistence;

namespace SnuWatcher.Application.Monitoring.Hosting;

/// <summary>Admitted runtime reads used by watch backup and restore.</summary>
public interface IRuntimeWatchBackup
{
    /// <summary>Every saved watch that is not removed, read on the store's background lane.</summary>
    Task<ImmutableArray<SubscriptionSnapshot>> ListSubscriptionsAsync(CancellationToken cancellationToken = default);
    /// <summary>Which of these identities are saved here in any state, including removed, read on the store's background lane.</summary>
    Task<ImmutableHashSet<Guid>> FindSavedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);
}
