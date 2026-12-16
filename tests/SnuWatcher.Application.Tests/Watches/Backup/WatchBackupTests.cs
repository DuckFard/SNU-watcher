using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Watches.Backup;
using SnuWatcher.Core;
using Xunit;

namespace SnuWatcher.Application.Tests.Watches.Backup;

public sealed class WatchBackupTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 3, 0, 0, TimeSpan.Zero);
    private static readonly SectionKey Key012 = new(2026, "U000200002", "U000300002", "F32.102", "012", "0");
    private static readonly SectionKey Key013 = new(2026, "U000200002", "U000300002", "F32.102", "013", "0");
    private static readonly Guid Active = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Paused = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid Removed = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid Ended = Guid.Parse("00000000-0000-0000-0000-00000000000d");

    [Fact]
    public void SavedFileRoundTripsWithoutRemovedWatchesAndKeepsIdentitiesExactly()
    {
        var document = WatchBackupDocument.FromSubscriptions(Saved(), new Version(1, 2, 3), Now);
        var bytes = WatchBackupJson.Serialize(document);
        var parsed = WatchBackupJson.Parse(bytes);

        Assert.Equal(bytes, WatchBackupJson.Serialize(parsed));
        Assert.Equal([Active, Paused, Ended], parsed.Watches.Select(watch => watch.Id));
        Assert.Equal((new Version(1, 2, 3), Now), (parsed.ApplicationVersion, parsed.ExportedAtUtc));
        var group = parsed.Watches[0];
        Assert.Equal(("통계 그룹", SubscriptionKind.Group, true, new DateOnly(2026, 12, 31), WatchBackupStatus.Active),
            (group.Label, group.Kind, group.InitialNoticeEnabled, group.ExpiryDate, group.Status));
        Assert.Equal([Key012, Key013], group.Sections.ToArray());
        Assert.Equal(WatchBackupStatus.Paused, parsed.Watches[1].Status);
        Assert.Null(parsed.Watches[1].ExpiryDate);
        Assert.Equal(WatchBackupStatus.Expired, parsed.Watches[2].Status); // Its end date passed before saving.

        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"format\": \"snu-watcher-watches\"", text);
        Assert.Contains("\"section\": \"012\"", text);
        Assert.Contains("\"courseCode\": \"F32.102\"", text);
        Assert.Contains("\"semester\": \"U000200002\"", text);
        Assert.Contains("\"year\": \"2026\"", text);
        Assert.Contains("통계 그룹", text);
        Assert.DoesNotContain(Removed.ToString("D"), text);
    }

    [Fact]
    public void ByteOrderMarkIsAccepted() =>
        Assert.Single(WatchBackupJson.Parse((byte[])[0xEF, 0xBB, 0xBF, .. File(watch => { })]).Watches);

    [Theory]
    [InlineData("not json", WatchBackupRejection.Malformed)]
    [InlineData("[]", WatchBackupRejection.Malformed)]
    [InlineData("{\"format\":\"other\",\"version\":1}", WatchBackupRejection.UnknownFormat)]
    [InlineData("{\"version\":1}", WatchBackupRejection.UnknownFormat)]
    [InlineData("{\"format\":\"snu-watcher-watches\",\"format\":\"snu-watcher-watches\",\"version\":1}", WatchBackupRejection.UnknownFormat)]
    [InlineData("{\"format\":\"snu-watcher-watches\",\"version\":2}", WatchBackupRejection.UnsupportedVersion)]
    [InlineData("{\"format\":\"snu-watcher-watches\",\"version\":\"1\"}", WatchBackupRejection.Malformed)]
    public void UnrecognizedFilesAreRefused(string json, WatchBackupRejection expected) =>
        AssertRejected(Encoding.UTF8.GetBytes(json), expected);

    [Theory]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("trailingComma")]
    [InlineData("comment")]
    [InlineData("badVersion")]
    [InlineData("badTime")]
    [InlineData("watchesNotArray")]
    public void MalformedDocumentsAreRefused(string change)
    {
        var root = Root();
        var text = change switch
        {
            "extra" => Set(root, "counts", 3),
            "missing" => Remove(root, "exportedAtUtc"),
            "trailingComma" => root.ToJsonString().Replace("]}", "],}", StringComparison.Ordinal),
            "comment" => "/* x */" + root.ToJsonString(),
            "badVersion" => Set(root, "applicationVersion", "v1"),
            "badTime" => Set(root, "exportedAtUtc", "yesterday"),
            _ => Set(root, "watches", "none"),
        };
        AssertRejected(Encoding.UTF8.GetBytes(text), WatchBackupRejection.Malformed);
    }

    [Theory]
    [InlineData("id", "not-a-guid")]
    [InlineData("id", "00000000-0000-0000-0000-000000000000")]
    [InlineData("label", "")]
    [InlineData("label", " padded")]
    [InlineData("label", "line\nbreak")]
    [InlineData("kind", "course")]
    [InlineData("status", "removed")]
    [InlineData("expiresOn", "2026/12/31")]
    [InlineData("expiresOn", "9999-12-31")]
    [InlineData("initialNotice", "yes")]
    [InlineData("year", "26")]
    [InlineData("year", "1999")]
    [InlineData("year", "２０２６")]
    [InlineData("section", "12")]
    [InlineData("courseCode", "F32 102")]
    [InlineData("subsubject", "")]
    [InlineData("extra", "x")]
    [InlineData("sectionExtra", "x")]
    public void InvalidWatchesAreRefused(string field, string value)
    {
        var bytes = File(watch =>
        {
            var section = watch["sections"]![0]!.AsObject();
            switch (field)
            {
                case "year" or "section" or "courseCode" or "subsubject": section[field] = value; break;
                case "sectionExtra": section["seats"] = value; break;
                case "extra": watch["seats"] = value; break;
                default: watch[field] = value; break;
            }
        });
        AssertRejected(bytes, WatchBackupRejection.InvalidWatch);
    }

    [Theory]
    [InlineData("duplicateSection")]
    [InlineData("mixedTerms")]
    [InlineData("sectionKindWithTwo")]
    [InlineData("noSections")]
    [InlineData("sectionNumber")]
    public void InvalidMembershipIsRefused(string change)
    {
        AssertRejected(File(watch =>
        {
            var sections = watch["sections"]!.AsArray();
            var copy = sections[0]!.DeepClone();
            switch (change)
            {
                case "duplicateSection": watch["kind"] = "group"; sections.Add(copy); break;
                case "mixedTerms": watch["kind"] = "group"; copy["year"] = "2027"; sections.Add(copy); break;
                case "sectionKindWithTwo": copy["section"] = "013"; sections.Add(copy); break;
                case "noSections": sections.Clear(); break;
                default: sections[0]!["section"] = 12; break;
            }
        }), WatchBackupRejection.InvalidWatch);
    }

    [Fact]
    public void RepeatedWatchesAndBoundsAreRefused()
    {
        var root = Root();
        var duplicate = root["watches"]![0]!.DeepClone();
        duplicate["id"] = Active.ToString("D").ToUpperInvariant();
        root["watches"]!.AsArray().Add(duplicate);
        AssertRejected(Encoding.UTF8.GetBytes(root.ToJsonString()), WatchBackupRejection.DuplicateWatch);

        var many = Root();
        var watches = many["watches"]!.AsArray();
        while (watches.Count <= WatchBackupLimits.MaximumWatches) watches.Add(new JsonObject());
        AssertRejected(Encoding.UTF8.GetBytes(many.ToJsonString()), WatchBackupRejection.TooManyWatches);

        AssertRejected(new byte[WatchBackupLimits.MaximumBytes + 1], WatchBackupRejection.TooLarge);
        var deep = string.Concat(Enumerable.Repeat("[", 20)) + string.Concat(Enumerable.Repeat("]", 20));
        AssertRejected(Encoding.UTF8.GetBytes(deep), WatchBackupRejection.Malformed);
        var invalidUtf8 = File(watch => watch["label"] = "O?");
        invalidUtf8[Array.IndexOf(invalidUtf8, (byte)'?')] = 0xFF;
        AssertRejected(invalidUtf8, WatchBackupRejection.Malformed);
        AssertRejected(File(watch => watch["label"] = new string('a', PersistenceLimits.MaxLabelLength + 1)), WatchBackupRejection.InvalidWatch);
        Assert.Throws<ArgumentOutOfRangeException>(() => new WatchBackupFormatException((WatchBackupRejection)99));
    }

    [Fact]
    public void SectionAndSerializedByteBoundsAreEnforced()
    {
        AssertRejected(File(watch =>
        {
            watch["kind"] = "group";
            var sections = watch["sections"]!.AsArray();
            while (sections.Count <= PersistenceLimits.MaxSections) sections.Add(new JsonObject());
        }), WatchBackupRejection.InvalidWatch);

        var keys = Enumerable.Range(0, PersistenceLimits.MaxSections)
            .Select(i => new SectionKey(2026, "01", "02", "F32.102", "012", i.ToString())).ToArray();
        var watches = Enumerable.Range(0, 20)
            .Select(_ => new WatchBackupEntry(Guid.NewGuid(), "Fixture", SubscriptionKind.Group, keys,
                false, null, WatchBackupStatus.Active));
        var document = new WatchBackupDocument(new Version(1, 2), Now, watches);
        Assert.Throws<InvalidOperationException>(() => WatchBackupJson.Serialize(document));
    }

    [Fact]
    public void RestorePlanSeparatesRemovedMatchesAndAddsOnlyNewUnendedWatches()
    {
        var file = WatchBackupDocument.FromSubscriptions(Saved(), new Version(1, 0), Now.AddDays(-30)); // Ended was not yet over then.
        Assert.Equal(WatchBackupStatus.Active, file.Watches[2].Status);
        var fresh = new WatchBackupEntry(Guid.NewGuid(), "New", SubscriptionKind.Section, [Key012], false, null, WatchBackupStatus.Expired);
        var removed = new WatchBackupEntry(Removed, "Removed", SubscriptionKind.Group, [Key012, Key013], false, null, WatchBackupStatus.Active);
        var removedAndExpired = new WatchBackupEntry(Guid.NewGuid(), "Removed and expired", SubscriptionKind.Section,
            [Key013], false, null, WatchBackupStatus.Expired);
        file = new(file.ApplicationVersion, file.ExportedAtUtc, [.. file.Watches, fresh, removed, removedAndExpired]);
        var existing = new Dictionary<Guid, WatchStatus>
        {
            [Active] = WatchStatus.Active, [Removed] = WatchStatus.Removed, [removedAndExpired.Id] = WatchStatus.Removed,
        };

        var plan = WatchRestorePlan.Create(file, existing, Now);

        Assert.Equal((6, 1, 2), (plan.Total, plan.AlreadyPresent, plan.Skipped));
        Assert.Equal([removed, removedAndExpired], plan.PreviouslyRemoved.ToArray());
        Assert.Equal([Paused], plan.ToAdd.Select(entry => entry.Id));
        var earlier = WatchRestorePlan.Create(file, ImmutableDictionary<Guid, WatchStatus>.Empty, Now.AddDays(-30));
        Assert.Equal((4, 0, 2), (earlier.ToAdd.Length, earlier.AlreadyPresent, earlier.Skipped));
        Assert.Empty(earlier.PreviouslyRemoved);
    }

    [Fact]
    public async Task RunnerCreatesActiveAndPausedWatchesThroughTheirCommands()
    {
        var runtime = new Runtime();
        var plan = WatchRestorePlan.Create(WatchBackupDocument.FromSubscriptions(Saved(), new Version(1, 0), Now),
            ImmutableDictionary<Guid, WatchStatus>.Empty, Now);

        var result = await WatchRestoreRunner.RestoreAsync(plan, runtime, TimeProvider.System);

        Assert.Equal((2, 2, WatchRestoreStop.Completed), (result.Planned, result.Added, result.Stop));
        Assert.Equal([("create", Active), ("paused", Paused)], runtime.Calls);
        var created = runtime.Commands[0];
        Assert.Equal(("통계 그룹", true, new DateOnly(2026, 12, 31)), (created.Label, created.InitialNoticeEnabled, created.Expiry!.LocalDate));
        Assert.Equal([Key012, Key013], created.Sections.ToArray());
    }

    [Fact]
    public async Task RunnerReportsRefusalsAndCancellation()
    {
        var plan = WatchRestorePlan.Create(WatchBackupDocument.FromSubscriptions(Saved(), new Version(1, 0), Now),
            ImmutableDictionary<Guid, WatchStatus>.Empty, Now);

        var refused = new Runtime { FailAt = 2 };
        var result = await WatchRestoreRunner.RestoreAsync(plan, refused, TimeProvider.System);
        Assert.Equal((1, WatchRestoreStop.Failed), (result.Added, result.Stop));

        using var cancellation = new CancellationTokenSource();
        var canceled = new Runtime { OnCreate = cancellation.Cancel };
        result = await WatchRestoreRunner.RestoreAsync(plan, canceled, TimeProvider.System, cancellation.Token);
        Assert.Equal((1, WatchRestoreStop.Canceled), (result.Added, result.Stop));

        var throwing = new Runtime { CancelAt = 1 };
        result = await WatchRestoreRunner.RestoreAsync(plan, throwing, TimeProvider.System);
        Assert.Equal((0, WatchRestoreStop.Canceled), (result.Added, result.Stop));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WatchRestoreResult(1, 0, 0, WatchRestoreStop.Completed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunnerKeepsConfirmedAdditionsWhenTheNextCreateFailsOrReturnsAnotherWatch(bool mismatchedId)
    {
        var plan = WatchRestorePlan.Create(WatchBackupDocument.FromSubscriptions(Saved(), new Version(1, 0), Now),
            ImmutableDictionary<Guid, WatchStatus>.Empty, Now);
        var runtime = new Runtime
        {
            FailAt = mismatchedId ? 0 : 2,
            Failure = new IOException("storage failure"),
            MismatchedIdAt = mismatchedId ? 2 : 0,
        };

        var result = await WatchRestoreRunner.RestoreAsync(plan, runtime, TimeProvider.System);

        Assert.Equal(new WatchRestoreResult(2, 1, 0, WatchRestoreStop.Failed), result);
        Assert.Equal([("create", Active), ("paused", Paused)], runtime.Calls);
    }

    private static void AssertRejected(byte[] bytes, WatchBackupRejection expected) =>
        Assert.Equal(expected, Assert.Throws<WatchBackupFormatException>(() => WatchBackupJson.Parse(bytes)).Rejection);

    private static JsonObject Root() => JsonNode.Parse(WatchBackupJson.Serialize(new(new Version(1, 0), Now,
        [new WatchBackupEntry(Active, "One", SubscriptionKind.Section, [Key012], true, null, WatchBackupStatus.Active)])))!.AsObject();

    private static byte[] File(Action<JsonObject> change)
    {
        var root = Root();
        change(root["watches"]![0]!.AsObject());
        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    private static string Set(JsonObject root, string name, JsonNode? value) { root[name] = value; return root.ToJsonString(); }
    private static string Remove(JsonObject root, string name) { root.Remove(name); return root.ToJsonString(); }

    private static ImmutableArray<SubscriptionSnapshot> Saved() =>
    [
        Snapshot(Active, SubscriptionKind.Group, "통계 그룹", WatchStatus.Active, WatchExpiry.FromLocalDate(new(2026, 12, 31)), Key012, Key013),
        Snapshot(Paused, SubscriptionKind.Section, "Paused", WatchStatus.Paused, null, Key013),
        Snapshot(Removed, SubscriptionKind.Section, "Removed", WatchStatus.Removed, null, Key012),
        Snapshot(Ended, SubscriptionKind.Section, "Ended", WatchStatus.Active, WatchExpiry.FromLocalDate(new(2026, 12, 1)), Key012),
    ];

    private static SubscriptionSnapshot Snapshot(Guid id, SubscriptionKind kind, string label, WatchStatus status, WatchExpiry? expiry,
        params SectionKey[] keys) => new(id, 1, 1, kind, label, status, true, expiry, Now.AddDays(-60), keys.Select(key => new MemberSnapshot(key, 0, null)));

    private sealed class Runtime : IRuntimeWatchCommands, IRuntimeWatchBackup
    {
        internal List<(string, Guid)> Calls { get; } = [];
        internal List<NewSubscription> Commands { get; } = [];
        internal int FailAt, CancelAt, MismatchedIdAt;
        internal Exception? Failure;
        internal Action? OnCreate;

        public Task<SubscriptionSnapshot> CreateAsync(NewSubscription command, CancellationToken cancellationToken = default) => Create("create", command);
        public Task<SubscriptionSnapshot> CreatePausedAsync(NewSubscription command, CancellationToken cancellationToken = default) => Create("paused", command);

        private Task<SubscriptionSnapshot> Create(string kind, NewSubscription command)
        {
            Calls.Add((kind, command.Id)); Commands.Add(command); OnCreate?.Invoke();
            if (Calls.Count == FailAt) throw Failure ?? new InvalidOperationException("refused");
            if (Calls.Count == CancelAt) throw new OperationCanceledException();
            var status = kind == "paused" ? WatchStatus.Paused : WatchStatus.Active;
            var id = Calls.Count == MismatchedIdAt ? Guid.NewGuid() : command.Id;
            var created = new SubscriptionSnapshot(id, 1, 1, command.Kind, command.Label, status, command.InitialNoticeEnabled,
                command.Expiry, command.CreatedAtUtc, command.Sections.Select(key => new MemberSnapshot(key, 0, null)));
            return Task.FromResult(created);
        }

        public Task<SubscriptionSnapshot> ChangeAsync(SubscriptionChange command, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OwnedRefreshResult> RefreshAsync(SectionKey key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImmutableArray<SubscriptionSnapshot>> ListSubscriptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImmutableDictionary<Guid, WatchStatus>> FindSavedAsync(IReadOnlyCollection<Guid> ids,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
