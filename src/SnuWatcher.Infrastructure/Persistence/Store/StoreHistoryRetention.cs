using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using SnuWatcher.Application.Monitoring.SourcePolicy;
using SnuWatcher.Application.Persistence;

namespace SnuWatcher.Infrastructure.Persistence;

/// <summary>
/// Semantic retention. A check is kept or deleted whole (IssuedChecks, IssuedScopes and Completions together)
/// so a replay never meets a partial check. Age only selects candidates; safety comes from the keep set,
/// which every transaction evaluates under its own write reservation.
/// </summary>
public sealed partial class SqliteWatchStore : IHistoryRetentionStore
{
    // Ordinals issued before this store opened belong to an earlier process. Attempt tokens exist only in
    // memory and the database owner lease admits one process, so nothing can still complete them.
    private long _openedIssuedOrdinal;
    private ImmutableDictionary<string, long> _openedSourceOrdinals = ImmutableDictionary<string, long>.Empty;

    private void CaptureOpenedOrdinals(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        _openedIssuedOrdinal = Metadata(connection, transaction, "issuedOrdinal");
        var sources = ImmutableDictionary.CreateBuilder<string, long>(StringComparer.Ordinal);
        using (var query = Command(connection, transaction, "SELECT sourceId,issuedOrdinal FROM SourcePolicies;"))
        using (var reader = query.ExecuteReader())
            while (reader.Read()) sources.Add(reader.GetString(0), reader.GetInt64(1));
        transaction.Commit();
        _openedSourceOrdinals = sources.ToImmutable();
    }

    public Task<HistoryRetentionStep> PruneHistoryAsync(HistoryRetentionCursor? after, DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken = default)
    {
        var cursor = after ?? new HistoryRetentionCursor(HistoryRetentionPhase.Checks, 0);
        var cutoff = StoreWire.At(cutoffUtc);
        return _lane.ExecuteAsync(connection =>
        {
            using var transaction = BeginWrite(connection);
            var step = cursor.Phase == HistoryRetentionPhase.Checks
                ? PruneChecks(connection, transaction, cursor.AfterOrdinal, cutoff)
                : PruneSourceRequests(connection, transaction, cursor, cutoff);
            Checkpoint(SqliteStoreWriteStage.HistoryRetention);
            transaction.Commit();
            return step;
        }, cancellationToken);
    }

    private HistoryRetentionStep PruneChecks(SqliteConnection connection, SqliteTransaction transaction, long after, string cutoff)
    {
        var recentFloor = Metadata(connection, transaction, "issuedOrdinal") - HistoryRetentionLimits.RecentChecksKept;
        List<string> doomed = [];
        var examined = 0;
        var next = after;
        var scopeRows = 0L;
        var cut = false;
        using (var query = Command(connection, transaction, CheckWindowSql, ("$after", after), ("$limit", HistoryRetentionLimits.CheckWindow)))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                examined++;
                var ordinal = reader.GetInt64(1);
                var referenced = reader.GetBoolean(3);
                var complete = reader.GetBoolean(4);
                var scope = reader.GetInt64(5);
                var deletable = ordinal <= recentFloor && string.CompareOrdinal(reader.GetString(2), cutoff) < 0 && !referenced
                    && (complete || ordinal <= _openedIssuedOrdinal);
                if (deletable)
                {
                    if (doomed.Count > 0 && scopeRows + scope > HistoryRetentionLimits.MaxScopeRowsPerStep) { cut = true; break; }
                    scopeRows += scope;
                    doomed.Add(reader.GetString(0));
                }
                next = ordinal;
            }
        foreach (var id in doomed)
        {
            Run(connection, transaction, "DELETE FROM Completions WHERE tokenId=$id;", ("$id", id));
            Run(connection, transaction, "DELETE FROM IssuedScopes WHERE tokenId=$id;", ("$id", id));
            if (Run(connection, transaction, "DELETE FROM IssuedChecks WHERE id=$id;", ("$id", id)) != 1)
                throw new InvalidOperationException("A retained check changed during retention.");
        }
        var more = cut || examined == HistoryRetentionLimits.CheckWindow;
        return new(doomed.Count, 0, more
            ? new HistoryRetentionCursor(HistoryRetentionPhase.Checks, next)
            : new HistoryRetentionCursor(HistoryRetentionPhase.SourceRequests, 0));
    }

    private HistoryRetentionStep PruneSourceRequests(SqliteConnection connection, SqliteTransaction transaction,
        HistoryRetentionCursor cursor, string cutoff)
    {
        Dictionary<string, SourcePolicySnapshot> policies = new(StringComparer.Ordinal);
        List<string> doomed = [];
        var examined = 0;
        var nextSource = cursor.AfterSourceId;
        var nextOrdinal = cursor.AfterOrdinal;
        using (var query = Command(connection, transaction, SourceRequestWindowSql, ("$source", cursor.AfterSourceId),
            ("$ordinal", cursor.AfterOrdinal), ("$limit", HistoryRetentionLimits.SourceRequestWindow)))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                examined++;
                var source = reader.GetString(1);
                var ordinal = reader.GetInt64(2);
                if (!policies.TryGetValue(source, out var policy))
                {
                    policy = StoreSourcePolicyWire.ReadPolicy(reader.GetString(5));
                    if (policy.SourceId != source) throw new InvalidDataException("The source policy identity is inconsistent.");
                    policies.Add(source, policy);
                }
                var progress = policy.Progress;
                var anchored = ordinal == progress.LatestCompletedOrdinal || ordinal == progress.LastSuccessfulOrdinal
                    || ordinal == policy.AccessPause?.CausingOrdinal;
                var finished = reader.GetBoolean(4) || ordinal <= _openedSourceOrdinals.GetValueOrDefault(source);
                if (ordinal <= progress.LastIssuedOrdinal - HistoryRetentionLimits.RecentSourceRequestsKept
                    && string.CompareOrdinal(reader.GetString(3), cutoff) < 0 && !anchored && finished)
                    doomed.Add(reader.GetString(0));
                nextSource = source;
                nextOrdinal = ordinal;
            }
        foreach (var id in doomed)
        {
            Run(connection, transaction, "DELETE FROM SourceRequestResults WHERE requestId=$id;", ("$id", id));
            if (Run(connection, transaction, "DELETE FROM SourceRequests WHERE id=$id;", ("$id", id)) != 1)
                throw new InvalidOperationException("A retained source request changed during retention.");
        }
        return new(0, doomed.Count, examined == HistoryRetentionLimits.SourceRequestWindow
            ? new HistoryRetentionCursor(HistoryRetentionPhase.SourceRequests, nextOrdinal, nextSource) : null);
    }

    // Keep set: alert triggers, member initializations, each section's latest completed check and its valid
    // baseline check. Completeness means every issued scope row has its completion receipt.
    private const string CheckWindowSql = """
        SELECT c.id,c.ordinal,c.issuedUtc,
            EXISTS(SELECT 1 FROM Events e WHERE e.triggerOrdinal=c.ordinal)
            OR c.ordinal IN (SELECT initializedOrdinal FROM Members WHERE initializedOrdinal IS NOT NULL)
            OR c.ordinal IN (SELECT json_extract(snapshot,'$.ordinal') FROM SectionState)
            OR c.ordinal IN (SELECT json_extract(snapshot,'$.baseline.ordinal') FROM SectionState
                WHERE json_extract(snapshot,'$.baseline.ordinal') IS NOT NULL),
            NOT EXISTS(SELECT 1 FROM IssuedScopes s WHERE s.tokenId=c.id AND NOT EXISTS
                (SELECT 1 FROM Completions k WHERE k.tokenId=s.tokenId AND k.sectionKey=s.sectionKey)),
            (SELECT count(*) FROM IssuedScopes s WHERE s.tokenId=c.id)
        FROM IssuedChecks c WHERE c.ordinal>$after ORDER BY c.ordinal LIMIT $limit;
        """;

    private const string SourceRequestWindowSql = """
        SELECT r.id,r.sourceId,r.ordinal,r.issuedUtc,
            EXISTS(SELECT 1 FROM SourceRequestResults x WHERE x.requestId=r.id),p.snapshot
        FROM SourceRequests r JOIN SourcePolicies p ON p.sourceId=r.sourceId
        WHERE (r.sourceId,r.ordinal)>($source,$ordinal)
        ORDER BY r.sourceId,r.ordinal LIMIT $limit;
        """;
}
