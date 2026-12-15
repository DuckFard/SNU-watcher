using SnuWatcher.Application.Migration;
using SnuWatcher.Application.Persistence;

namespace SnuWatcher.Application.Watches;

/// <summary>
/// Serializes watch mutations with notification delivery. Production composition must route creation,
/// import and lifecycle changes through this service, and inject the same single-permit gate into
/// <see cref="Delivery.DeliveryCoordinator"/>. Direct store mutations bypass that ordering guarantee.
/// The gate belongs to the caller; polling does not use it. No source or notification call is made here.
/// </summary>
public sealed class WatchManagementService
{
    private readonly IWatchStore _store;
    private readonly SemaphoreSlim _lifecycleGate;

    public WatchManagementService(IWatchStore store, SemaphoreSlim lifecycleGate)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(lifecycleGate);
        _store = store;
        _lifecycleGate = lifecycleGate;
    }

    public Task<SubscriptionSnapshot> CreateAsync(NewSubscription command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return MutateAsync(token => _store.CreateSubscriptionAsync(command, token), cancellationToken);
    }

    /// <summary>
    /// Waits for any current send and its result write before changing the watch. After pause, removal or
    /// expiry completes, delivery revalidates against that committed state before starting another send.
    /// The store remains responsible for optimistic revision checks and activation-generation semantics.
    /// </summary>
    public Task<SubscriptionSnapshot> ChangeAsync(SubscriptionChange command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return MutateAsync(token => _store.ChangeSubscriptionAsync(command, token), cancellationToken);
    }

    /// <summary>
    /// Creates a watch and pauses it while holding the shared lifecycle gate across both writes, so no delivery can
    /// start in between. A check may still commit an event for the new generation in between; delivery revalidates
    /// under the gate afterwards, sees Paused and does not send it. Once the create has committed, the pause runs to
    /// completion regardless of cancellation. If the pause fails, the committed active watch is reported through
    /// <see cref="WatchPauseAfterCreateException"/>.
    /// </summary>
    public Task<SubscriptionSnapshot> CreatePausedAsync(NewSubscription command, TimeProvider clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(clock);
        return MutateAsync(async token =>
        {
            var created = await _store.CreateSubscriptionAsync(command, token).ConfigureAwait(false);
            if (created.Status != WatchStatus.Active) return created;
            try
            {
                return await _store.ChangeSubscriptionAsync(new PauseSubscription(created.Id, created.DefinitionRevision, clock.GetUtcNow()),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { throw new WatchPauseAfterCreateException(created, error); }
        }, cancellationToken);
    }

    public Task<LegacyImportReceipt> ImportLegacyAsync(LegacyImportBatch command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return MutateAsync(token => _store.ImportLegacyBatchAsync(command, token), cancellationToken);
    }

    private async Task<T> MutateAsync<T>(Func<CancellationToken, Task<T>> mutation, CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await mutation(cancellationToken).ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }
}

/// <summary>A watch was created and committed active, but the following pause failed. The watch is not paused.</summary>
public sealed class WatchPauseAfterCreateException : InvalidOperationException
{
    public WatchPauseAfterCreateException(SubscriptionSnapshot created, Exception innerException)
        : base("The watch was added but could not be paused.", innerException)
    {
        ArgumentNullException.ThrowIfNull(created);
        Created = created;
    }

    /// <summary>The committed, still active watch.</summary>
    public SubscriptionSnapshot Created { get; }
}
