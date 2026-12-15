using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Core;

namespace SnuWatcher.Application.Watches.Backup;

/// <summary>
/// The explicit version 1 file schema. Writing and reading name every property; nothing is reflected from models.
/// Reading is strict: unknown, missing or repeated properties, wrong types, unknown format or version, repeated
/// watches and invalid watches each refuse the whole file.
/// </summary>
public static class WatchBackupJson
{
    private static readonly string[] RootProperties = ["format", "version", "applicationVersion", "exportedAtUtc", "watches"];
    private static readonly string[] WatchProperties = ["id", "label", "kind", "sections", "initialNotice", "expiresOn", "status"];
    private static readonly string[] SectionProperties = ["year", "semester", "detailSemester", "courseCode", "section", "subsubject"];
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        // Korean labels stay readable; characters unsafe in HTML are still escaped.
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>Serializes one document as UTF-8 JSON, or throws when the result would exceed the file bound.</summary>
    public static byte[] Serialize(WatchBackupDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, WriterOptions))
        {
            json.WriteStartObject();
            json.WriteString("format", WatchBackupLimits.FormatId);
            json.WriteNumber("version", WatchBackupLimits.Version);
            json.WriteString("applicationVersion", document.ApplicationVersion.ToString());
            json.WriteString("exportedAtUtc", document.ExportedAtUtc);
            json.WriteStartArray("watches");
            foreach (var watch in document.Watches)
            {
                json.WriteStartObject();
                json.WriteString("id", watch.Id.ToString("D"));
                json.WriteString("label", watch.Label);
                json.WriteString("kind", watch.Kind == SubscriptionKind.Group ? "group" : "section");
                json.WriteStartArray("sections");
                foreach (var key in watch.Sections)
                {
                    json.WriteStartObject();
                    json.WriteString("year", key.Year.ToString(CultureInfo.InvariantCulture));
                    json.WriteString("semester", key.SemesterCode);
                    json.WriteString("detailSemester", key.DetailSemesterCode);
                    json.WriteString("courseCode", key.CourseCode);
                    json.WriteString("section", key.Section);
                    json.WriteString("subsubject", key.SubsubjectCode);
                    json.WriteEndObject();
                    RequireWritableSize(json);
                }
                json.WriteEndArray();
                json.WriteBoolean("initialNotice", watch.InitialNoticeEnabled);
                if (watch.ExpiryDate is { } date) json.WriteString("expiresOn", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                else json.WriteNull("expiresOn");
                json.WriteString("status", watch.Status switch
                {
                    WatchBackupStatus.Active => "active",
                    WatchBackupStatus.Paused => "paused",
                    _ => "expired",
                });
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
            RequireWritableSize(json);
        }
        return buffer.ToArray();
    }

    private static void RequireWritableSize(Utf8JsonWriter json)
    {
        if (json.BytesCommitted + json.BytesPending > WatchBackupLimits.MaximumBytes)
            throw new InvalidOperationException("The watch backup exceeds its file bound.");
    }

    /// <summary>Parses one whole file. Every refusal is a <see cref="WatchBackupFormatException"/> with a fixed reason.</summary>
    public static WatchBackupDocument Parse(ReadOnlyMemory<byte> content)
    {
        if (content.Length > WatchBackupLimits.MaximumBytes) throw Reject(WatchBackupRejection.TooLarge);
        // Accept the byte-order mark some editors add; nothing else precedes the object.
        if (content.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) content = content[3..];
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                MaxDepth = WatchBackupLimits.MaximumDepth, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false,
            });
        }
        catch (JsonException) { throw Reject(WatchBackupRejection.Malformed); }
        using (json)
        {
            try { return ParseRoot(json.RootElement); }
            catch (InvalidOperationException) { throw Reject(WatchBackupRejection.Malformed); } // For example, invalid UTF-8 text.
        }
    }

    private static WatchBackupDocument ParseRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw Reject(WatchBackupRejection.Malformed);
        // Identify the file before judging the rest, so another program's JSON reads as "not a backup".
        if (!TryUniqueProperty(root, "format", out var format) || format.ValueKind != JsonValueKind.String
            || format.GetString() != WatchBackupLimits.FormatId) throw Reject(WatchBackupRejection.UnknownFormat);
        if (!TryUniqueProperty(root, "version", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var number)) throw Reject(WatchBackupRejection.Malformed);
        if (number != WatchBackupLimits.Version) throw Reject(WatchBackupRejection.UnsupportedVersion);
        var properties = Properties(root, RootProperties, WatchBackupRejection.Malformed);
        var applicationText = Text(properties["applicationVersion"], WatchBackupRejection.Malformed);
        if (applicationText.Length > 64 || !Version.TryParse(applicationText, out var application)
            || application.ToString() != applicationText) throw Reject(WatchBackupRejection.Malformed);
        if (properties["exportedAtUtc"].ValueKind != JsonValueKind.String
            || !properties["exportedAtUtc"].TryGetDateTimeOffset(out var exported)) throw Reject(WatchBackupRejection.Malformed);
        var watches = properties["watches"];
        if (watches.ValueKind != JsonValueKind.Array) throw Reject(WatchBackupRejection.Malformed);
        if (watches.GetArrayLength() > WatchBackupLimits.MaximumWatches) throw Reject(WatchBackupRejection.TooManyWatches);
        var entries = new List<WatchBackupEntry>(watches.GetArrayLength());
        var ids = new HashSet<Guid>();
        foreach (var element in watches.EnumerateArray())
        {
            var entry = ParseWatch(element);
            if (!ids.Add(entry.Id)) throw Reject(WatchBackupRejection.DuplicateWatch);
            entries.Add(entry);
        }
        return new(application, exported, entries);
    }

    private static WatchBackupEntry ParseWatch(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Reject(WatchBackupRejection.InvalidWatch);
        var properties = Properties(element, WatchProperties, WatchBackupRejection.InvalidWatch);
        var idText = Text(properties["id"], WatchBackupRejection.InvalidWatch);
        if (idText.Length != 36 || !Guid.TryParseExact(idText, "D", out var id)) throw Reject(WatchBackupRejection.InvalidWatch);
        var label = Text(properties["label"], WatchBackupRejection.InvalidWatch);
        var kind = Text(properties["kind"], WatchBackupRejection.InvalidWatch) switch
        {
            "section" => SubscriptionKind.Section,
            "group" => SubscriptionKind.Group,
            _ => throw Reject(WatchBackupRejection.InvalidWatch),
        };
        var sections = properties["sections"];
        if (sections.ValueKind != JsonValueKind.Array || sections.GetArrayLength() > PersistenceLimits.MaxSections)
            throw Reject(WatchBackupRejection.InvalidWatch);
        var keys = sections.EnumerateArray().Select(ParseSection).ToList();
        var notice = properties["initialNotice"].ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Reject(WatchBackupRejection.InvalidWatch),
        };
        DateOnly? expiry = null;
        if (properties["expiresOn"].ValueKind != JsonValueKind.Null)
        {
            if (!DateOnly.TryParseExact(Text(properties["expiresOn"], WatchBackupRejection.InvalidWatch), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) throw Reject(WatchBackupRejection.InvalidWatch);
            expiry = date;
        }
        var status = Text(properties["status"], WatchBackupRejection.InvalidWatch) switch
        {
            "active" => WatchBackupStatus.Active,
            "paused" => WatchBackupStatus.Paused,
            "expired" => WatchBackupStatus.Expired,
            _ => throw Reject(WatchBackupRejection.InvalidWatch),
        };
        try { return new(id, label, kind, keys, notice, expiry, status); }
        catch (ArgumentException) { throw Reject(WatchBackupRejection.InvalidWatch); }
    }

    private static SectionKey ParseSection(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Reject(WatchBackupRejection.InvalidWatch);
        var properties = Properties(element, SectionProperties, WatchBackupRejection.InvalidWatch);
        var year = Text(properties["year"], WatchBackupRejection.InvalidWatch);
        // Exactly four ASCII digits; the identity rule itself checks the range.
        if (year.Length != 4 || !year.All(char.IsAsciiDigit)) throw Reject(WatchBackupRejection.InvalidWatch);
        try
        {
            return new(int.Parse(year, NumberStyles.None, CultureInfo.InvariantCulture),
                Text(properties["semester"], WatchBackupRejection.InvalidWatch),
                Text(properties["detailSemester"], WatchBackupRejection.InvalidWatch),
                Text(properties["courseCode"], WatchBackupRejection.InvalidWatch),
                Text(properties["section"], WatchBackupRejection.InvalidWatch),
                Text(properties["subsubject"], WatchBackupRejection.InvalidWatch));
        }
        catch (ArgumentException) { throw Reject(WatchBackupRejection.InvalidWatch); }
    }

    /// <summary>Exactly the named properties, each once.</summary>
    private static Dictionary<string, JsonElement> Properties(JsonElement element, string[] names, WatchBackupRejection rejection)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (Array.IndexOf(names, property.Name) < 0 || !result.TryAdd(property.Name, property.Value)) throw Reject(rejection);
        }
        if (result.Count != names.Length) throw Reject(rejection);
        return result;
    }

    private static bool TryUniqueProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name != name) continue;
            if (found) return false;
            value = property.Value; found = true;
        }
        return found;
    }

    private static string Text(JsonElement element, WatchBackupRejection rejection) =>
        element.ValueKind == JsonValueKind.String ? element.GetString()! : throw Reject(rejection);

    private static WatchBackupFormatException Reject(WatchBackupRejection rejection) => new(rejection);
}
