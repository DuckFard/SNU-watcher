using System.Collections.Immutable;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Core;

namespace SnuWatcher.Application.Watches.Backup;

/// <summary>
/// Fixed bounds for one watch backup file. A file is read whole, so its size is limited before parsing.
/// The watch count matches the store's own subscription bound.
/// Labels and sections use <see cref="PersistenceLimits"/> through the normal watch validation.
/// </summary>
public static class WatchBackupLimits
{
    /// <summary>The fixed format identity written as <c>"format"</c>.</summary>
    public const string FormatId = "snu-watcher-watches";
    /// <summary>The only supported format version.</summary>
    public const int Version = 1;
    /// <summary>Largest accepted or written file: 4 MiB.</summary>
    public const int MaximumBytes = 4 * 1024 * 1024;
    /// <summary>Most watches one file may contain.</summary>
    public const int MaximumWatches = PersistenceLimits.MaxSections;
    /// <summary>Maximum nesting allowed by the JSON reader.</summary>
    internal const int MaximumDepth = 8;
}

/// <summary>The saved lifecycle of one watch. Removed watches are never written.</summary>
public enum WatchBackupStatus { Active, Paused, Expired }

/// <summary>Why a file was refused. Every case leaves the app unchanged and shows one fixed message.</summary>
public enum WatchBackupRejection { TooLarge, Malformed, UnknownFormat, UnsupportedVersion, TooManyWatches, DuplicateWatch, InvalidWatch }

/// <summary>A refused backup file. The message is fixed; file contents and paths never enter it.</summary>
public sealed class WatchBackupFormatException : FormatException
{
    public WatchBackupFormatException(WatchBackupRejection rejection)
        : base("The file is not a valid SNU Watcher watch backup.") =>
        Rejection = Enum.IsDefined(rejection) ? rejection : throw new ArgumentOutOfRangeException(nameof(rejection));

    public WatchBackupRejection Rejection { get; }
}

/// <summary>
/// One saved watch: identity, label, kind, exact member identities, initial-notice choice, Korea-local end date
/// and lifecycle. Validation is the same as for a new watch; duplicate members are refused, not merged.
/// </summary>
public sealed record WatchBackupEntry
{
    public WatchBackupEntry(Guid id, string label, SubscriptionKind kind, IEnumerable<SectionKey> sections,
        bool initialNoticeEnabled, DateOnly? expiryDate, WatchBackupStatus status)
    {
        Id = PersistenceValidation.Id(id, nameof(id));
        ArgumentNullException.ThrowIfNull(label);
        // Saved labels are already trimmed; a file that differs is not one this app wrote.
        if (PersistenceValidation.Label(label) != label) throw new ArgumentException("A saved label has no surrounding spaces.", nameof(label));
        Label = label;
        Kind = PersistenceValidation.Defined(kind, nameof(kind));
        var members = PersistenceValidation.Snapshot(sections, PersistenceLimits.MaxSections, nameof(sections));
        if (PersistenceValidation.Sections(members).Length != members.Length)
            throw new ArgumentException("A watch lists each section once.", nameof(sections));
        if (kind == SubscriptionKind.Section && members.Length != 1)
            throw new ArgumentException("A section watch has exactly one member.", nameof(sections));
        Sections = members;
        InitialNoticeEnabled = initialNoticeEnabled;
        if (expiryDate == DateOnly.MaxValue) throw new ArgumentOutOfRangeException(nameof(expiryDate));
        ExpiryDate = expiryDate;
        Status = PersistenceValidation.Defined(status, nameof(status));
    }

    public Guid Id { get; }
    public string Label { get; }
    public SubscriptionKind Kind { get; }
    /// <summary>Members in their saved order, each with all six identity fields exactly as stored.</summary>
    public ImmutableArray<SectionKey> Sections { get; }
    public bool InitialNoticeEnabled { get; }
    /// <summary>The last watched day in Korea, or null for no end date.</summary>
    public DateOnly? ExpiryDate { get; }
    public WatchBackupStatus Status { get; }

    /// <summary>True when the entry was saved as expired or its last day has already ended in Korea.</summary>
    public bool IsExpiredAt(DateTimeOffset nowUtc) => Status == WatchBackupStatus.Expired
        || ExpiryDate is { } date && WatchExpiry.FromLocalDate(date).IsExpiredAt(nowUtc);

    /// <summary>The ordinary new-watch command for this entry; its creation time is the restore time.</summary>
    public NewSubscription ToNewSubscription(DateTimeOffset createdAtUtc) => new(Id, Label, Kind, Sections, InitialNoticeEnabled,
        ExpiryDate is { } date ? WatchExpiry.FromLocalDate(date) : null, createdAtUtc);
}

/// <summary>One whole backup: the app version and time it was saved, and every watch that was not removed.</summary>
public sealed record WatchBackupDocument
{
    public WatchBackupDocument(Version applicationVersion, DateTimeOffset exportedAtUtc, IEnumerable<WatchBackupEntry> watches)
    {
        ArgumentNullException.ThrowIfNull(applicationVersion);
        ApplicationVersion = applicationVersion;
        ExportedAtUtc = exportedAtUtc.ToUniversalTime();
        Watches = PersistenceValidation.Snapshot(watches, WatchBackupLimits.MaximumWatches, nameof(watches));
        if (Watches.Select(watch => watch.Id).Distinct().Count() != Watches.Length)
            throw new ArgumentException("Each watch appears once.", nameof(watches));
    }

    public Version ApplicationVersion { get; }
    public DateTimeOffset ExportedAtUtc { get; }
    public ImmutableArray<WatchBackupEntry> Watches { get; }

    /// <summary>
    /// Projects saved watches. Removed watches are left out; a watch whose end date has passed is written as expired.
    /// Counts, observations, history, delivery records and preferences are not part of a subscription snapshot.
    /// </summary>
    public static WatchBackupDocument FromSubscriptions(IEnumerable<SubscriptionSnapshot> subscriptions, Version applicationVersion,
        DateTimeOffset exportedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(subscriptions);
        var entries = new List<WatchBackupEntry>();
        foreach (var watch in subscriptions)
        {
            ArgumentNullException.ThrowIfNull(watch, nameof(subscriptions));
            if (watch.Status == WatchStatus.Removed) continue;
            var expired = watch.Status == WatchStatus.Expired || watch.Expiry?.IsExpiredAt(exportedAtUtc) == true;
            var status = expired ? WatchBackupStatus.Expired : watch.Status == WatchStatus.Paused ? WatchBackupStatus.Paused : WatchBackupStatus.Active;
            entries.Add(new(watch.Id, watch.Label, watch.Kind, watch.Members.Select(member => member.Key),
                watch.InitialNoticeEnabled, watch.Expiry?.LocalDate, status));
        }
        return new(applicationVersion, exportedAtUtc, entries);
    }
}

/// <summary>Result of an explicit save. A dialog stays owned until dismissed; a completed write survives late cancellation.</summary>
public enum WatchBackupSaveOutcome { Saved, Canceled }

/// <summary>Student-chosen backup files. Implementations never replace an existing file and read at most <see cref="WatchBackupLimits.MaximumBytes"/>.</summary>
public interface IWatchBackupFileAction
{
    /// <summary>Asks for a new destination and writes the bytes there, create-new only.</summary>
    Task<WatchBackupSaveOutcome> SaveAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);
    /// <summary>Asks for a file and returns its bytes, or null when the student cancels. A larger file is refused as <see cref="WatchBackupRejection.TooLarge"/>.</summary>
    Task<ReadOnlyMemory<byte>?> OpenAsync(CancellationToken cancellationToken = default);
}
