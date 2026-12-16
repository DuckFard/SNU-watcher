namespace SnuWatcher.Infrastructure.Persistence;

/// <summary>The native SQLite build actually executing SQL, rather than its managed package version.</summary>
public sealed record SqliteEngineIdentity(string Version, string SourceId)
{
    /// <summary>The explicitly pinned native package, including the WAL-reset corruption fix.</summary>
    public static SqliteEngineIdentity Expected { get; } = new("3.55.0",
        "2026-12-07 14:18:39 c63252be05c68d554991a6c822b67595ea358916c16f2c27d1c611000e56a985");

    /// <summary>Fail before application database access if packaging selected a different native engine.</summary>
    public SqliteEngineIdentity RequireSupported() => this == Expected
        ? this
        : throw new NotSupportedException("The SQLite native engine does not match this application's supported build. Repair or reinstall SNU Watcher.");
}
