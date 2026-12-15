using System.Collections.Immutable;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Watches.Backup;

namespace SnuWatcher.Application.Monitoring.Hosting;

public sealed partial class MonitoringRuntimeSession : IRuntimeWatchBackup
{
    /// <summary>Backup reads admitted and drained like other runtime operations.</summary>
    public IRuntimeWatchBackup WatchBackup => this;

    Task<ImmutableArray<SubscriptionSnapshot>> IRuntimeWatchBackup.ListSubscriptionsAsync(CancellationToken cancellationToken) =>
        AdmitUiOperation(token => RunPresentationAsync(() => _store.ListSubscriptionsAsync(token), token), cancellationToken);

    Task<ImmutableHashSet<Guid>> IRuntimeWatchBackup.FindSavedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > WatchBackupLimits.MaximumWatches) throw new ArgumentOutOfRangeException(nameof(ids));
        var requested = ids.ToArray();
        // The store's list hides removed watches; a single lookup finds a watch in any state.
        return AdmitUiOperation(token => RunPresentationAsync(async () =>
        {
            var saved = ImmutableHashSet.CreateBuilder<Guid>();
            foreach (var id in requested)
                if (await _store.FindSubscriptionAsync(id, token).ConfigureAwait(false) is not null) saved.Add(id);
            return saved.ToImmutable();
        }, token), cancellationToken);
    }
}
