using System.Text.Json;
using SnuWatcher.Application.Monitoring.Hosting;
using SnuWatcher.Application.Monitoring.Planning;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Infrastructure.Persistence;
using static ProfileEvidence;

var profile = UpgradeProfile.FromArguments(args);
await using var owner = await profile.AcquireAsync();
Require(File.Exists(profile.DatabasePath), "The seeded database is missing.");
using var manifest = JsonDocument.Parse(File.ReadAllBytes(profile.ManifestPath));
var evidence = manifest.RootElement;
var expected = evidence.GetProperty("profile");
var asOfUtc = evidence.GetProperty("asOfUtc").GetDateTimeOffset();
var clock = new FixtureClock(asOfUtc);
var factory = new SqliteConnectionFactory(profile.DatabasePath);
var completedBefore = evidence.GetProperty("completedChecks").GetInt64();
var cutoff = asOfUtc - new HistoryRetentionOptions().MaximumAge;
int deleted = 0;
int activeSections;

await using (var store = await SqliteWatchStore.OpenAsync(factory, clock))
{
    await VerifyAsync(store, "before retention");
    Require(CompletedChecks(factory) == completedBefore && CompletedChecks(factory, cutoff) > 0,
        "The stored check history does not match the fixture or has no old completions.");

    HistoryRetentionCursor? cursor = null;
    do
    {
        var step = await store.PruneHistoryAsync(cursor, cutoff);
        cursor = step.Next;
        deleted += step.DeletedChecks;
    } while (cursor is not null);
    Require(deleted > 0 && CompletedChecks(factory) == completedBefore - deleted, "Retention did not delete old completed checks.");
    await VerifyAsync(store, "after retention");
}

await using (var reopened = await SqliteWatchStore.OpenAsync(factory, clock))
{
    await VerifyAsync(reopened, "after reopening");
    // With no catalog loaded, every distinct eligible section is reported in the planner's blocked list.
    var plan = WatchQueryPlanner.Plan(await reopened.ListSubscriptionsAsync(), [], asOfUtc);
    activeSections = plan.BlockedSections.Length;
    Require(plan.ReasonCode is null && activeSections == evidence.GetProperty("activeSectionCount").GetInt32(),
        "The active-section limit counted a different number of distinct sections.");
}

Console.WriteLine($"Verified the watches and full alert history before and after retention and reopening. Deleted {deleted} old checks. Active sections: {activeSections}.");

async Task VerifyAsync(SqliteWatchStore store, string stage)
{
    Require(JsonElement.DeepEquals(expected, await ReadAsync(store)), $"The watch or alert data differs from the 1.0.0 manifest {stage}.");
}
