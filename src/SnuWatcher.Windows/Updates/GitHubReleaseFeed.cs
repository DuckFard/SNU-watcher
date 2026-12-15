using System.Globalization;
using System.Text.Json;

namespace SnuWatcher.Windows.Updates;

/// <summary>The newest published version and the start of its release notes as plain text, or null notes.</summary>
public sealed record PublishedRelease(ReleaseVersion Version, string? Notes);

/// <summary>
/// Reads this project's published (non-draft) releases with recognized tags from the GitHub API. Only preview installs
/// consider prereleases. Returns the newest eligible tag and the start of its notes as plain text; no markup is
/// interpreted and no link in it is followed. The release page is built from the version.
/// </summary>
public static class GitHubReleaseFeed
{
    /// <summary>The only release list the app asks for.</summary>
    public static readonly Uri ReleasesApi = new("https://api.github.com/repos/DuckFard/SNU-watcher/releases?per_page=20");

    /// <summary>Larger responses are rejected unread; twenty releases with full notes are far smaller.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>Notes longer than this many characters are cut, and end with "…"; the release page has the rest.</summary>
    public const int MaxNotesLength = 400;

    /// <summary>Notes with more non-blank lines than this are cut, and end with "…".</summary>
    public const int MaxNotesLines = 6;

    /// <summary>Returns the newest eligible published release in a release list, or null if it has none.</summary>
    /// <exception cref="InvalidDataException">The response is too large or is not a release list.</exception>
    /// <exception cref="JsonException">The response is not valid JSON.</exception>
    public static PublishedRelease? Newest(ReadOnlySpan<byte> json, bool includePrereleases)
    {
        if (json.Length > MaxBytes) throw new InvalidDataException("The release list is too large.");
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16 });
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("The response is not a release list.");
        (ReleaseVersion Version, JsonElement Body)? newest = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object) continue;
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind != JsonValueKind.False) continue;
            if (!includePrereleases && release.TryGetProperty("prerelease", out var prerelease)
                && prerelease.ValueKind != JsonValueKind.False) continue;
            if (!release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) continue;
            if (!ReleaseVersion.TryParse(tag.GetString(), out var version)) continue;
            if (!includePrereleases && version!.Preview is not null) continue;
            if (newest is null || version! > newest.Value.Version)
                newest = (version!, release.TryGetProperty("body", out var body) ? body : default);
        }
        return newest is { } winner ? new(winner.Version, Notes(winner.Body)) : null;
    }

    /// <summary>Non-blank lines without control or formatting characters, cut to the limits; null if nothing is left.</summary>
    private static string? Notes(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.String) return null;
        string text;
        try { text = body.GetString()!; }
        catch (InvalidOperationException) { return null; } // valid JSON, but a lone surrogate escape is not text
        var clean = new string(text.ReplaceLineEndings("\n").Select(c => c == '\t' ? ' ' : c)
            .Where(c => c == '\n' || !(char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)).ToArray());
        var lines = clean.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var notes = string.Join('\n', lines.Take(MaxNotesLines));
        var truncated = lines.Length > MaxNotesLines;
        if (notes.Length > MaxNotesLength)
        {
            notes = notes[..(char.IsHighSurrogate(notes[MaxNotesLength - 1]) ? MaxNotesLength - 1 : MaxNotesLength)];
            truncated = true;
        }
        return truncated ? notes.TrimEnd() + "…" : notes;
    }

    /// <summary>The release page for <paramref name="version"/> in this repository.</summary>
    public static Uri ReleasePage(ReleaseVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new("https://github.com/DuckFard/SNU-watcher/releases/tag/" + version.Tag);
    }
}
