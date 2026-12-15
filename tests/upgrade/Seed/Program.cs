using System.Text.Json;
using System.Threading.Channels;
using SnuWatcher.Application.Delivery.Batches;
using SnuWatcher.Application.Monitoring.Scheduling;
using SnuWatcher.Application.Observations;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation.Alerts;
using SnuWatcher.Application.Sources;
using SnuWatcher.Application.Watches;
using SnuWatcher.Core;
using SnuWatcher.Infrastructure.Persistence;
using static ProfileEvidence;

var profile = UpgradeProfile.FromArguments(args);
await using var owner = await profile.AcquireAsync();
Require(!Path.Exists(profile.DirectoryPath), "Seeding requires a fresh profile directory.");
Directory.CreateDirectory(profile.DirectoryPath);
var factory = new SqliteConnectionFactory(profile.DatabasePath);
var clock = new FixtureClock(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));
using var lifecycle = new SemaphoreSlim(1);
await using var store = await SqliteWatchStore.OpenAsync(factory, clock);
var watches = new WatchManagementService(store, lifecycle);
var primary = Key("012");
await watches.CreateAsync(new(Guid.NewGuid(), "Active section", SubscriptionKind.Section, [primary], true, null, clock.GetUtcNow()));
await CheckAndDeliverAsync(store, primary, clock, lifecycle);

// Add enough superseded completions to cross the candidate's keep floor of 1,024 issued checks.
for (var index = 0; index < 1030; index++)
{
    var now = clock.GetUtcNow();
    var check = await store.IssueCheckAsync(new CheckIssue(now, [primary]));
    var observation = SeatObservation.Valid(primary, check.Token.Ordinal, now, new SeatCount(119, 120), QuotaMeaning.EnrolledOverQuota);
    var completion = new SectionCompletion(check.Token, observation, CheckOutcome.Success);
    var context = await store.ReadCommitContextAsync(check.Token, primary);
    var result = await store.TryCommitSectionAsync(ObservationPreparer.Prepare(context, completion, now));
    Require(result.Status == CommitWriteStatus.Committed && result.Receipt!.EventId is null, "The repeated check did not commit without a new alert.");
}

await watches.CreateAsync(new(Guid.NewGuid(), "Active group", SubscriptionKind.Group, [primary, Key("013")], false, null, clock.GetUtcNow()));
var pausing = await watches.CreateAsync(new(Guid.NewGuid(), "Paused section", SubscriptionKind.Section, [Key("014")], false, null, clock.GetUtcNow()));
var paused = await watches.ChangeAsync(new PauseSubscription(pausing.Id, pausing.DefinitionRevision, clock.GetUtcNow()));
Require(paused.Status == WatchStatus.Paused, "The paused watch did not reach paused status.");
var expiry = WatchExpiry.FromLocalDate(new DateOnly(2026, 9, 2));
var expiring = await watches.CreateAsync(new(Guid.NewGuid(), "Expired section", SubscriptionKind.Section, [Key("015")], false, expiry, clock.GetUtcNow()));
clock.Advance(TimeSpan.FromDays(8));
var expired = await watches.ChangeAsync(new SetSubscriptionExpiry(expiring.Id, expiring.DefinitionRevision, clock.GetUtcNow(),
    WatchExpiry.FromLocalDate(expiry.LocalDate.AddDays(1))));
Require(expired.Status == WatchStatus.Expired, "The expiring watch did not reach expired status.");

var history = await ((IAlertHistoryReader)store).ReadPageAsync();
Require(history.Items.Single().Delivery.Status == DeliveryStatus.OsAccepted, "The simulated acceptance was not durable.");
var completedChecks = CompletedChecks(factory);
Require(completedChecks == 1031, "The fixture did not record all completed checks.");
var evidence = new { AsOfUtc = clock.GetUtcNow(), completedChecks, ActiveSectionCount = 2, Profile = await ReadAsync(store) };
await using var manifest = new FileStream(profile.ManifestPath, FileMode.CreateNew);
await JsonSerializer.SerializeAsync(manifest, evidence, JsonOptions);
Console.WriteLine($"Seeded four watches, {completedChecks} completed checks and one simulated delivered alert with the v1.0.0 store.");

static SectionKey Key(string section) => new(2026, "U000200002", "U000300001", "F32.102", section, "000");

static async Task CheckAndDeliverAsync(SqliteWatchStore store, SectionKey section, TimeProvider clock, SemaphoreSlim lifecycle)
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var updates = Channel.CreateUnbounded<WatchMonitorUpdate>();
    var monitor = new WatchMonitorLoop(store, new OfflineSource(section, clock), store, clock,
        new WatchMonitorOptions(jitterPercent: 0), updates.Writer);
    var running = monitor.RunAsync(stop.Token);
    try
    {
        while (!(await updates.Reader.ReadAsync(stop.Token)).CommittedSections.Contains(section)) { }
        var channel = new OfflineChannel();
        var delivery = new BatchDeliveryCoordinator(store, clock, lifecycle, channel);
        var result = await delivery.TryDeliverSectionAsync(section, new BatchDeliveryPolicy(TimeSpan.FromMinutes(2), 3), cancellationToken: stop.Token);
        Require(result.Disposition == BatchDeliveryRunDisposition.ResultRecorded && channel.Calls == 1, "The offline delivery did not record the simulated acceptance.");
    }
    finally
    {
        stop.Cancel();
        await running;
    }
}

sealed class OfflineSource(SectionKey key, TimeProvider clock) : ICourseSource
{
    private const string Selector = "U000200002U000300001";

    public Task<SourceRead<CourseCatalogData>> GetCatalogAsync(CatalogQuery query, SourceRequestPurpose purpose, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new SourceRead<CourseCatalogData>(SourceReadStatus.Complete,
            new(query, [new CatalogTerm(key.Year, Selector, "Offline upgrade term", null)], []), [], clock.GetUtcNow()));
    }

    public Task<SourceRead<CourseSearchData>> SearchAsync(CourseSearchQuery query, SourceRequestPurpose purpose, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Require(purpose == SourceRequestPurpose.Watch && query.CourseCode == key.CourseCode && query.TermSelector == Selector,
            "The monitor requested an unexpected fixture scope.");
        var now = clock.GetUtcNow();
        return Task.FromResult(new SourceRead<CourseSearchData>(SourceReadStatus.Complete,
            new(query, [new CourseSearchRow(key, "Offline upgrade course", null, null, null, 119, 120, null, "Enrollment/Quota", now)], 1), [], now));
    }

    public Task<SourceRead<CourseDetails>> GetDetailsAsync(SectionKey key, SourceRequestPurpose purpose, CancellationToken ct) =>
        throw new InvalidOperationException("The monitor requested unexpected course details.");
}

sealed class OfflineChannel : IBatchDesktopAlertChannel
{
    public int Calls { get; private set; }

    public Task<BatchChannelReadiness> ReadReadinessAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(BatchChannelReadiness.Ready);
    }

    public Task<BatchChannelResult> SendAsync(BatchDesktopSubmission submission, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Calls++;
        return Task.FromResult(new BatchChannelResult(BatchChannelOutcome.OsAccepted));
    }
}
