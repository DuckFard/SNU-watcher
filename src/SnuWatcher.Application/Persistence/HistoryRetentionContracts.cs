namespace SnuWatcher.Application.Persistence;

/// <summary>Fixed per-transaction bounds and keep floors for semantic retention. Not a schedule.</summary>
public static class HistoryRetentionLimits
{
    /// <summary>Issued checks examined by one retention transaction.</summary>
    public const int CheckWindow = 128;
    /// <summary>Issued-scope rows (and their completions) one transaction may delete, beyond its first check.</summary>
    public const int MaxScopeRowsPerStep = 4096;
    /// <summary>Source requests examined by one retention transaction.</summary>
    public const int SourceRequestWindow = 256;
    /// <summary>The newest issued checks are kept regardless of any timestamp or UTC clock change.</summary>
    public const long RecentChecksKept = 1024;
    /// <summary>The newest source requests of each source are kept regardless of any timestamp.</summary>
    public const long RecentSourceRequestsKept = 256;
    public const int MaxSourceIdLength = 128;
}

public enum HistoryRetentionPhase
{
    Checks,
    SourceRequests,
}

/// <summary>Keyset position of one retention pass. Positions only advance; they carry no deletion authority.</summary>
public sealed record HistoryRetentionCursor
{
    public HistoryRetentionCursor(HistoryRetentionPhase phase, long afterOrdinal, string afterSourceId = "")
    {
        ArgumentNullException.ThrowIfNull(afterSourceId);
        Phase = PersistenceValidation.Defined(phase, nameof(phase));
        AfterOrdinal = PersistenceValidation.Nonnegative(afterOrdinal, nameof(afterOrdinal));
        if (afterSourceId.Length > HistoryRetentionLimits.MaxSourceIdLength || (phase == HistoryRetentionPhase.Checks && afterSourceId.Length != 0))
            throw new ArgumentException("The retention cursor source is invalid.", nameof(afterSourceId));
        AfterSourceId = afterSourceId;
    }
    public HistoryRetentionPhase Phase { get; }
    public long AfterOrdinal { get; }
    public string AfterSourceId { get; }
}

/// <summary>One committed retention transaction. A null <see cref="Next"/> ends the pass.</summary>
public sealed record HistoryRetentionStep
{
    public HistoryRetentionStep(int deletedChecks, int deletedSourceRequests, HistoryRetentionCursor? next)
    {
        DeletedChecks = (int)PersistenceValidation.Nonnegative(deletedChecks, nameof(deletedChecks));
        DeletedSourceRequests = (int)PersistenceValidation.Nonnegative(deletedSourceRequests, nameof(deletedSourceRequests));
        Next = next;
    }
    public int DeletedChecks { get; }
    public int DeletedSourceRequests { get; }
    public HistoryRetentionCursor? Next { get; }
}

/// <summary>
/// Removes old per-check and per-request records that no saved fact depends on. Each call is one short
/// bounded transaction. Alert history, delivery records, watches, section state and source policy are never
/// removed. Pass <c>null</c> to start a pass; continue with the returned cursor until it is <c>null</c>.
/// </summary>
public interface IHistoryRetentionStore
{
    Task<HistoryRetentionStep> PruneHistoryAsync(HistoryRetentionCursor? after, DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken = default);
}
