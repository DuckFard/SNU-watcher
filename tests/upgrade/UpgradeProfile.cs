using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Application.Presentation.Alerts;
using SnuWatcher.Infrastructure.Persistence;
using SnuWatcher.Windows;

internal sealed record UpgradeProfile(string DirectoryPath, string ManifestPath, string OwnerId)
{
    private const string AppId = "DuckFard.SnuWatcher";

    public string DatabasePath => Path.Combine(DirectoryPath, "watches.sqlite3");

    public static UpgradeProfile FromArguments(string[] args)
    {
        if (args.Length != 2 || args.Any(path => !Path.IsPathFullyQualified(path)))
            throw new ArgumentException("Supply absolute profile-directory and manifest-file paths.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0]));
        var manifest = Path.GetFullPath(args[1]);
        var production = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DuckFard", "SnuWatcher");
        if (string.Equals(directory, production, StringComparison.OrdinalIgnoreCase))
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
                throw new InvalidOperationException("The production profile is permitted only in GitHub Actions.");
            return new(directory, manifest, AppId);
        }

        var temp = Path.GetRelativePath(Path.GetTempPath(), directory);
        if (temp == "." || temp == ".." || temp.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(temp))
            throw new ArgumentException("A local test requires a private directory under the system temp folder.");
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory.ToUpperInvariant())));
        return new(directory, manifest, AppId + ".UpgradeTest." + identity);
    }

    public async Task<DatabaseOwnerGate> AcquireAsync()
    {
        var owner = await DatabaseOwnerGate.TryAcquireAsync(OwnerId);
        return owner.Lease ?? throw new InvalidOperationException("The profile already has a database owner.");
    }
}

internal static class ProfileEvidence
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task<JsonElement> ReadAsync(SqliteWatchStore store)
    {
        var watches = (await store.ListSubscriptionsAsync()).OrderBy(watch => watch.Id).Select(watch => new
        {
            watch.Id, watch.Kind, watch.Label, watch.Status, watch.Expiry,
            Sections = watch.Members.Select(member => member.Key),
        });
        IAlertHistoryReader history = store;
        var page = await history.ReadPageAsync();
        Require(!page.HasMore, "Unexpected extra alert history.");
        var alerts = new List<object>();
        foreach (var item in page.Items)
        {
            var recipients = await history.ReadRecipientsAsync(item.EventId);
            var attempts = await history.ReadAttemptsAsync(item.EventId);
            Require(recipients is { HasMore: false } && attempts is { HasMore: false }, "Incomplete alert details.");
            alerts.Add(new { item.Trigger, item.Delivery, Recipients = recipients!.Items, Attempts = attempts!.Items });
        }
        return JsonSerializer.SerializeToElement(new { watches, AlertCount = alerts.Count, alerts }, JsonOptions);
    }

    public static long CompletedChecks(SqliteConnectionFactory factory, DateTimeOffset? olderThan = null)
    {
        using var connection = factory.Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) FROM IssuedChecks c
            WHERE NOT EXISTS (SELECT 1 FROM IssuedScopes s WHERE s.tokenId=c.id AND NOT EXISTS
                (SELECT 1 FROM Completions d WHERE d.tokenId=s.tokenId AND d.sectionKey=s.sectionKey))
            AND ($cutoff IS NULL OR c.issuedUtc < $cutoff);
            """;
        command.Parameters.AddWithValue("$cutoff", olderThan?.ToUniversalTime().ToString("O") ?? (object)DBNull.Value);
        return (long)command.ExecuteScalar()!;
    }

    public static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

internal sealed class FixtureClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan interval) => now += interval;
}
