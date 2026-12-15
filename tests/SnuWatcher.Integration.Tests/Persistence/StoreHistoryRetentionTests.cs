using System.Text;
using Microsoft.Data.Sqlite;
using SnuWatcher.Application.Delivery.Batches;
using SnuWatcher.Application.Monitoring.SourcePolicy;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation.Reads;
using SnuWatcher.Infrastructure.Persistence;
using Xunit;

namespace SnuWatcher.Integration.Tests.Persistence;

public sealed class StoreHistoryRetentionTests
{
    private static readonly string[] UntouchedTables =
    [
        "StoreMetadata", "SectionIdentities", "Subscriptions", "Members", "SectionState", "Events", "EventRecipients",
        "Outbox", "DeliveryAttempts", "DeliveryBatches", "DeliveryBatchEvents", "DeliveryBatchAttempts",
        "DeliveryBatchAttemptEvents", "DeliveryBatchResults", "SourcePolicies", "LegacyImports", "UiPreferences",
        "UiPreferenceWrites", "UiTermCacheState", "UiTermHints",
    ];

    [Fact]
    public async Task OldCompletedChecksAreRemovedWhileARecentOneReplaysItsOriginalReceipt()
    {
        await using var f = await StoreFixture.CreateAsync();
        var key = StoreFixture.Key();
        var first = await f.IssueAsync(key);
        var firstFacts = f.Counts(first, key, 119);
        await f.CommitAsync(firstFacts);
        await f.ObserveAsync(key, 118);
        f.Clock.Advance(TimeSpan.FromDays(8));
        var recent = await f.IssueAsync(key);
        var recentFacts = f.Counts(recent, key, 117);
        var original = await f.CommitAsync(recentFacts);
        await AdvanceIssuedAsync(f, HistoryRetentionLimits.RecentChecksKept);

        var steps = await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7));

        Assert.Equal(2, steps.Sum(s => s.DeletedChecks));
        Assert.Equal(1, Count(f, "IssuedChecks"));
        Assert.Equal(1, Count(f, "IssuedScopes"));
        Assert.Equal(1, Count(f, "Completions"));
        var replay = await f.CommitAsync(recentFacts);
        Assert.Equal(CommitWriteStatus.Replayed, replay.Status);
        Assert.Equal(original.Receipt, replay.Receipt);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.ReadCommitContextAsync(first.Token, key, default));
        Assert.Equal(0, (await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7))).Sum(s => s.DeletedChecks));
    }

    [Fact]
    public async Task ChecksThatSavedFactsDependOnAreKeptWholeAndAlertAndDeliveryRecordsAreUntouched()
    {
        await using var f = await StoreFixture.CreateAsync();
        var watched = StoreFixture.Key("001");
        var failing = StoreFixture.Key("002");
        var plain = StoreFixture.Key("003");
        var delivered = StoreFixture.Key("004");
        await f.AddAsync(watched, initialNotice: false);
        await f.AddAsync(delivered, initialNotice: true);
        var member = await f.IssueAsync(watched);
        var memberFacts = f.Counts(member, watched, 120);
        var memberReceipt = await f.CommitAsync(memberFacts);                 // initializes the member, no alert
        var opening = await f.ObserveAsync(watched, 119);                     // alert trigger only
        Assert.NotNull(opening.Receipt!.EventId);
        await f.ObserveAsync(watched, 119);                                   // latest and baseline of "001"
        var baseline = await f.ObserveAsync(failing, 100);                    // baseline of "002" only
        var failed = await f.IssueAsync(failing);
        await f.CommitAsync(f.Unknown(failed, failing));                      // removable
        var latestFailed = await f.IssueAsync(failing);
        await f.CommitAsync(f.Unknown(latestFailed, failing));                // latest of "002"
        var superseded = await f.ObserveAsync(plain, 100);                    // removable
        await f.ObserveAsync(plain, 101);
        var alert = await f.ObserveAsync(delivered, 100);
        var pending = Assert.Single(await f.Store.ReadPendingDeliveriesAsync(20, default), p => p.EventId == alert.Receipt!.EventId);
        await f.Store.RecordDeliveryResultAsync(new(pending.EventId, pending.DeliveryRevision, DeliveryStatus.Pending, 1, f.Clock.GetUtcNow()), default);
        var unresolved = await StoreBatchBehaviorTests.ReserveAsync(f, watched);
        f.Clock.Advance(TimeSpan.FromDays(8));
        await AdvanceIssuedAsync(f, HistoryRetentionLimits.RecentChecksKept);
        var section = await f.Store.ReadSectionAsync(failing, default);
        Assert.Equal(baseline.Receipt!.Token.Ordinal, section.Baseline!.AttemptSequence);
        Assert.Equal(latestFailed.Token.Ordinal, section.LatestCompletedOrdinal);
        var before = Dump(f, UntouchedTables);
        var pendingBefore = Shape(await f.Store.ReadPendingDeliveriesAsync(20, default));
        var workBefore = await ((IPendingDeliveryWorkReader)f.Store).ReadPageAsync(null, 20, default);
        var checksBefore = Count(f, "IssuedChecks");

        var steps = await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7));

        Assert.Equal(2, steps.Sum(s => s.DeletedChecks));
        Assert.Equal(checksBefore - 2, Count(f, "IssuedChecks"));
        var ordinals = Ordinals(f);
        Assert.DoesNotContain(failed.Token.Ordinal, ordinals);
        Assert.DoesNotContain(superseded.Receipt!.Token.Ordinal, ordinals);
        Assert.Contains(member.Token.Ordinal, ordinals);
        Assert.Contains(opening.Receipt.Token.Ordinal, ordinals);
        Assert.Contains(baseline.Receipt.Token.Ordinal, ordinals);
        Assert.Contains(latestFailed.Token.Ordinal, ordinals);
        Assert.Equal(0, Scalar(f, "SELECT count(*) FROM IssuedChecks c WHERE NOT EXISTS(SELECT 1 FROM IssuedScopes s WHERE s.tokenId=c.id);"));
        Assert.Equal(before, Dump(f, UntouchedTables));
        Assert.Equal(pendingBefore, Shape(await f.Store.ReadPendingDeliveriesAsync(20, default)));
        Assert.Equal(workBefore.Items.Select(w => w.ToString()),
            (await ((IPendingDeliveryWorkReader)f.Store).ReadPageAsync(null, 20, default)).Items.Select(w => w.ToString()));
        Assert.Equal(unresolved.AttemptId, Assert.Single(await ((IDeliveryRecoveryStore)f.Store).ReadUnresolvedAttemptsAsync(null, 10, default)).AttemptId);
        var replay = await f.CommitAsync(memberFacts);
        Assert.Equal(CommitWriteStatus.Replayed, replay.Status);
        Assert.Equal(memberReceipt.Receipt, replay.Receipt);
        Assert.Empty(Rows(f, "PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task TheNewestIssuedChecksSurviveAForwardClockJumpAndTheFloorIsExact()
    {
        await using var f = await StoreFixture.CreateAsync();
        var key = StoreFixture.Key();
        var observed = new List<long>();
        for (var i = 0; i < 4; i++) observed.Add((await f.ObserveAsync(key, 100 + i)).Receipt!.Token.Ordinal);
        f.Clock.Advance(TimeSpan.FromDays(60));

        Assert.Equal(0, (await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7))).Sum(s => s.DeletedChecks));

        // issuedOrdinal = second + 1024: the second check is the newest one outside the kept floor.
        await AdvanceIssuedAsync(f, observed[1] + HistoryRetentionLimits.RecentChecksKept - observed[3]);
        Assert.Equal(2, (await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7))).Sum(s => s.DeletedChecks));
        Assert.Equal(observed.Skip(2), Ordinals(f));
    }

    [Fact]
    public async Task TheCutoffBoundaryIsExactAndIndependentOfItsOffset()
    {
        await using var f = await StoreFixture.CreateAsync();
        var key = StoreFixture.Key();
        var cutoff = f.Clock.GetUtcNow();
        f.Clock.Set(cutoff.AddTicks(-1));
        var before = await f.ObserveAsync(key, 100);
        f.Clock.Set(cutoff);
        var at = await f.ObserveAsync(key, 101);
        f.Clock.Advance(TimeSpan.FromDays(1));
        await f.ObserveAsync(key, 102);
        await AdvanceIssuedAsync(f, HistoryRetentionLimits.RecentChecksKept);
        // The store has only ever written issuedUtc through StoreWire.At (round-trip "O", always UTC).
        Assert.Equal(cutoff.AddTicks(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Assert.Single(Rows(f, $"SELECT issuedUtc FROM IssuedChecks WHERE ordinal={before.Receipt!.Token.Ordinal};")));

        await PruneAsync(f, cutoff.ToOffset(TimeSpan.FromHours(9)));

        var ordinals = Ordinals(f);
        Assert.DoesNotContain(before.Receipt.Token.Ordinal, ordinals);
        Assert.Contains(at.Receipt!.Token.Ordinal, ordinals);
    }

    [Fact]
    public async Task IncompleteChecksAreKeptUntilAnEarlierProcessIssuedThem()
    {
        await using var f = await StoreFixture.CreateAsync();
        var a = StoreFixture.Key("001");
        var b = StoreFixture.Key("002");
        var partial = await f.IssueAsync(a, b);
        await f.CommitAsync(f.Counts(partial, a, 100));
        var untouched = await f.IssueAsync(b);
        f.Clock.Advance(TimeSpan.FromDays(8));
        await f.ObserveAsync(a, 101);
        await f.ObserveAsync(b, 101);
        await AdvanceIssuedAsync(f, HistoryRetentionLimits.RecentChecksKept);

        Assert.Equal(0, (await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7))).Sum(s => s.DeletedChecks));
        var completion = f.Counts(partial, b, 100);
        Assert.Equal(CommitWriteStatus.Committed, (await f.CommitAsync(completion)).Status);
        var receipt = await f.CommitAsync(completion);
        Assert.Equal(CommitWriteStatus.Replayed, receipt.Status);

        await f.ReopenAsync();
        Assert.Equal(2, (await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7))).Sum(s => s.DeletedChecks));
        Assert.DoesNotContain(untouched.Token.Ordinal, Ordinals(f));
        Assert.DoesNotContain(partial.Token.Ordinal, Ordinals(f));
        Assert.Empty(Rows(f, "PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task EachTransactionIsBoundedByScopeRowsAndCheckWindow()
    {
        await using var f = await StoreFixture.CreateAsync();
        var scope = Enumerable.Range(0, 100).Select(i => StoreFixture.Key(i.ToString("000"))).ToArray();
        for (var i = 0; i < 50; i++) await f.IssueAsync(scope);
        for (var i = 0; i < 150; i++) await f.IssueAsync(StoreFixture.Key("900"));
        await AdvanceIssuedAsync(f, HistoryRetentionLimits.RecentChecksKept);
        await f.ReopenAsync();
        f.Clock.Advance(TimeSpan.FromDays(8));

        var steps = await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7));

        Assert.Equal(40, steps[0].DeletedChecks); // 41 checks of 100 scope rows would exceed 4,096.
        Assert.All(steps, s => Assert.True(s.DeletedChecks <= HistoryRetentionLimits.CheckWindow));
        Assert.Equal(200, steps.Sum(s => s.DeletedChecks));
        Assert.Equal(0, Count(f, "IssuedChecks"));
        Assert.Equal(0, Count(f, "IssuedScopes"));
    }

    [Fact]
    public async Task OldSourceRequestsAreRemovedWhilePolicyOrderingWatermarksAndCooldownSurvive()
    {
        await using var f = await StoreFixture.CreateAsync();
        var store = (ISourcePolicyStore)f.Store;
        const string source = SourcePolicyIds.SnuSugang;
        IssuedSourceRequest? last, unfinished = null;
        for (var i = 1; i <= 300; i++)
        {
            last = (await store.TryIssueSourceRequestAsync(new(source, SourceRequestKind.SearchPage), default)).Issued!;
            if (i == 7) { unfinished = last; continue; }
            var outcome = i switch
            {
                1 => SourceRequestOutcome.AccessRestricted,
                5 => SourceRequestOutcome.Success,
                _ => SourceRequestOutcome.Unavailable,
            };
            var result = await store.RecordSourceRequestResultAsync(new(last.Token, outcome, f.Clock.GetUtcNow()), default);
            if (i == 1)
                Assert.True((await store.ResumeSourceAccessAsync(new(source, result.PolicyRevision), default)).Applied);
        }
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        last = (await store.TryIssueSourceRequestAsync(new(source, SourceRequestKind.Detail), default)).Issued!;
        var cooldownResult = new SourceRequestResultCommand(last.Token, SourceRequestOutcome.RateLimited, f.Clock.GetUtcNow(), receivedAtUtc: f.Clock.GetUtcNow());
        var cooldownReceipt = await store.RecordSourceRequestResultAsync(cooldownResult, default);
        f.Clock.Advance(TimeSpan.FromDays(8));
        var policy = await store.ReadSourcePolicyAsync(source, default);
        Assert.NotNull(policy.Cooldown);
        Assert.Equal(1, policy.ResumeWatermark);
        var evidence = (await ((IWatchDashboardReader)f.Store).ReadSourceStatusAsync(default)).LatestCompletedTransport;
        var before = Dump(f, UntouchedTables);

        var steps = await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7));

        // Ordinals 1..45 are outside the newest 256 of 301; 5 is the last success and 7 has no result yet.
        Assert.Equal(43, steps.Sum(s => s.DeletedSourceRequests));
        Assert.Equal(before, Dump(f, UntouchedTables));
        Assert.Equal(policy, await store.ReadSourcePolicyAsync(source, default));
        Assert.Equal(evidence, (await ((IWatchDashboardReader)f.Store).ReadSourceStatusAsync(default)).LatestCompletedTransport);
        Assert.Equal(cooldownReceipt, await store.RecordSourceRequestResultAsync(cooldownResult, default));
        Assert.Equal(1, Scalar(f, "SELECT count(*) FROM SourceRequests WHERE ordinal=5;"));
        Assert.Equal(1, Scalar(f, $"SELECT count(*) FROM SourceRequests WHERE ordinal={unfinished!.Token.Ordinal};"));
        Assert.Equal(last.Token.Ordinal + 1, (await store.TryIssueSourceRequestAsync(new(source, SourceRequestKind.Detail), default)).Issued!.Token.Ordinal);

        await f.ReopenAsync();
        var reopened = await ((ISourcePolicyStore)f.Store).ReadSourcePolicyAsync(source, default);
        Assert.Equal(policy.ResumeWatermark, reopened.ResumeWatermark);
        Assert.Equal(policy.Cooldown, reopened.Cooldown);
        // Now issued by an earlier process: 7 goes, and 46 left the newest 256 when 302 was issued.
        Assert.Equal(2, (await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7))).Sum(s => s.DeletedSourceRequests));
        Assert.Equal(0, Scalar(f, $"SELECT count(*) FROM SourceRequests WHERE ordinal={unfinished.Token.Ordinal};"));
        Assert.Equal(0, (await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7))).Sum(s => s.DeletedSourceRequests));
        Assert.Empty(Rows(f, "PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task SourcePolicyAnchorsSurviveOutsideTheNewestRequestWindow()
    {
        await using var f = await StoreFixture.CreateAsync();
        const string source = SourcePolicyIds.SnuSugang;
        var store = (ISourcePolicyStore)f.Store;
        List<IssuedSourceRequest> issued = [];
        for (var i = 0; i < HistoryRetentionLimits.RecentSourceRequestsKept + 4; i++)
            issued.Add((await store.TryIssueSourceRequestAsync(new(source, SourceRequestKind.SearchPage), default)).Issued!);

        var outcomes = new[] { SourceRequestOutcome.AccessRestricted, SourceRequestOutcome.Success, SourceRequestOutcome.Unavailable };
        var commands = outcomes.Select((outcome, i) => new SourceRequestResultCommand(issued[i].Token, outcome, f.Clock.GetUtcNow())).ToArray();
        List<SourcePolicyReceipt> receipts = [];
        foreach (var command in commands)
            receipts.Add(await store.RecordSourceRequestResultAsync(command, default));
        var policy = await store.ReadSourcePolicyAsync(source, default);
        Assert.Equal(1, policy.AccessPause?.CausingOrdinal);
        Assert.Equal(2, policy.Progress.LastSuccessfulOrdinal);
        Assert.Equal(3, policy.Progress.LatestCompletedOrdinal);

        f.Clock.Advance(TimeSpan.FromDays(8));
        await f.ReopenAsync();
        store = (ISourcePolicyStore)f.Store;
        Assert.Equal(1, (await PruneAsync(f, f.Clock.GetUtcNow().AddDays(-7))).Sum(step => step.DeletedSourceRequests));
        Assert.Equal(Enumerable.Range(1, issued.Count).Where(ordinal => ordinal != 4),
            Rows(f, "SELECT ordinal FROM SourceRequests ORDER BY ordinal;").Select(int.Parse));
        Assert.Equal(policy, await store.ReadSourcePolicyAsync(source, default));
        Assert.False((await store.TryIssueSourceRequestAsync(new(source, SourceRequestKind.Detail), default)).WasIssued);
        for (var i = 0; i < commands.Length; i++)
            Assert.Equal(receipts[i], await store.RecordSourceRequestResultAsync(commands[i], default));
    }

    [Fact]
    public async Task AFaultedOrCanceledStepChangesNothingAndAStopMidPassLeavesAConsistentStore()
    {
        var fault = false;
        await using var f = await StoreFixture.CreateAsync(stage =>
        {
            if (fault && stage == SqliteStoreWriteStage.HistoryRetention) throw new IOException("injected");
        });
        var key = StoreFixture.Key("900");
        for (var i = 0; i < 300; i++) await f.ObserveAsync(key, 100);
        f.Clock.Advance(TimeSpan.FromDays(8));
        var recent = await f.IssueAsync(key);
        var recentFacts = f.Counts(recent, key, 99);
        var receipt = await f.CommitAsync(recentFacts);
        await AdvanceIssuedAsync(f, HistoryRetentionLimits.RecentChecksKept);
        var cutoff = f.Clock.GetUtcNow().AddDays(-7);
        var checks = Count(f, "IssuedChecks");

        fault = true;
        await Assert.ThrowsAsync<IOException>(() => f.Store.PruneHistoryAsync(null, cutoff, default));
        fault = false;
        Assert.Equal(checks, Count(f, "IssuedChecks"));
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Store.PruneHistoryAsync(null, cutoff, canceled.Token));
        }
        Assert.Equal(checks, Count(f, "IssuedChecks"));

        var first = await f.Store.PruneHistoryAsync(null, cutoff, default);
        Assert.Equal(HistoryRetentionLimits.CheckWindow, first.DeletedChecks);
        await f.ReopenAsync(); // shutdown in the middle of a pass
        Assert.Equal("ok", Assert.Single(Rows(f, "PRAGMA integrity_check;")));
        Assert.Empty(Rows(f, "PRAGMA foreign_key_check;"));
        Assert.Equal(CommitWriteStatus.Replayed, (await f.CommitAsync(recentFacts)).Status);

        await PruneAsync(f, cutoff);
        Assert.Equal(1, Count(f, "IssuedChecks"));
        Assert.Equal(receipt.Receipt, (await f.CommitAsync(recentFacts)).Receipt);
    }

    private static async Task<List<HistoryRetentionStep>> PruneAsync(StoreFixture f, DateTimeOffset cutoff)
    {
        List<HistoryRetentionStep> steps = [];
        HistoryRetentionCursor? cursor = null;
        do
        {
            var step = await f.Store.PruneHistoryAsync(cursor, cutoff, default);
            steps.Add(step);
            cursor = step.Next;
        }
        while (cursor is not null);
        return steps;
    }

    // Simulates later checks whose rows are already gone; issuance only ever reads this counter.
    private static Task AdvanceIssuedAsync(StoreFixture f, long by)
    {
        using var connection = new SqliteConnectionFactory(f.DatabasePath).Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE StoreMetadata SET issuedOrdinal=issuedOrdinal+$by WHERE id=1;";
        command.Parameters.AddWithValue("$by", by);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static List<(Guid, long, DeliveryStatus, int, long)> Shape(IEnumerable<PendingDelivery> rows) =>
        rows.Select(p => (p.EventId, p.DeliveryRevision, p.Status, p.Attempts, p.Trigger.AttemptSequence)).ToList();

    private static long Count(StoreFixture f, string table) => Scalar(f, $"SELECT count(*) FROM {table};");

    private static long Scalar(StoreFixture f, string sql) => long.Parse(Assert.Single(Rows(f, sql)));

    private static List<long> Ordinals(StoreFixture f) =>
        Rows(f, "SELECT ordinal FROM IssuedChecks ORDER BY ordinal;").Select(long.Parse).ToList();

    private static List<string> Rows(StoreFixture f, string sql)
    {
        using var connection = new SqliteConnectionFactory(f.DatabasePath).Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        List<string> rows = [];
        while (reader.Read())
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "∅" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return rows;
    }

    private static string Dump(StoreFixture f, IEnumerable<string> tables)
    {
        var text = new StringBuilder();
        foreach (var table in tables)
        {
            text.Append('#').AppendLine(table);
            foreach (var row in Rows(f, $"SELECT * FROM {table} ORDER BY rowid;")) text.AppendLine(row);
        }
        return text.ToString();
    }
}
