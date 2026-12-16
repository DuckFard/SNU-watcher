# Persistence dependencies and SQLite runtime identity

Verified on 2026-12-16 with the pinned .NET SDK and the win-x64 native package.

| Component | Pin | License |
| --- | --- | --- |
| Microsoft.Data.Sqlite.Core | 10.0.16 | [MIT notice](third-party/Microsoft.Data.Sqlite-LICENSE.txt) |
| SQLitePCLRaw.bundle_e_sqlite3 and its core/config/provider | 3.0.5 | [Apache-2.0 license](third-party/SQLitePCLRaw-LICENSE.txt) |
| SQLite native package | 3.55.0 | [Public domain](https://www.nuget.org/packages/SQLite/3.55.0/License) |
| Tomlyn (legacy TOML reader) | 2.11.1 | [BSD-2-Clause notice](third-party/Tomlyn-LICENSE.txt) |

Microsoft's [custom-version guidance](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/custom-versions) supports using `.Core` with an explicitly selected native provider. The [bundle dependency graph](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/3.0.5) permits native SQLite 3.53.4. The direct pin and lock files select 3.55.0.

The win-x64 package reports `3.55.0` from `sqlite_version()` and the following source ID from `sqlite_source_id()`.

```text
2026-12-07 14:18:39 c63252be05c68d554991a6c822b67595ea358916c16f2c27d1c611000e56a985
```

This matches the [official release](https://www.sqlite.org/releaselog/3_55_0.html) and includes the [WAL-reset fix](https://www.sqlite.org/wal.html). The package's win-x64 `e_sqlite3.dll` has SHA-256 `5B003F2BDA18EDBF84CEC3C0A8DEB2A1B3B7BD1A045937C77F6E698C8B705BB4`.

The production factory verifies this native version and source ID in memory before opening the application file. Connections use private cache, foreign keys, a five-second timeout and no pooling. The factory does not change journal mode or schema. The store must first recognize its schema before enabling WAL. Database work runs as whole synchronous operations on a bounded background lane because [the driver's asynchronous methods execute synchronously](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async).

`tests/scripts/Test-PersistencePublish.ps1` additionally verifies the actual production factory/store/preparer/owner helper in a self-contained win-x64 executable. It passes with app-local native loading, one persisted event across reopen/replay, a zero child exit and no stderr. This published-code test is separate from qualification of a later installed desktop build.

The notice files preserve the [driver's exact tagged license](https://raw.githubusercontent.com/dotnet/efcore/v10.0.16/LICENSE.txt) and [SQLitePCLRaw's exact tagged license](https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/LICENSE.TXT). A desktop distribution that includes these libraries must carry those licenses and applicable notices. The MIT license for SNU Watcher's own code does not replace dependency licenses; the full distribution notice review remains part of packaging acceptance.

The optional legacy import reader uses [Tomlyn 2.11.1](https://www.nuget.org/packages/Tomlyn/2.11.1) with bounded input and nesting. Its [tagged BSD-2-Clause license](https://raw.githubusercontent.com/xoofx/Tomlyn/2.11.1/license.txt) is preserved above. It parses explicitly selected local configuration; it does not execute the old watcher or resolve its environment variables.
