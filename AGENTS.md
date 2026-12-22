# Working on SNU Watcher

This guide is for AI coding agents and other contributors. SNU Watcher is a Windows 11 desktop app that watches Seoul National University course sections and shows a Windows notification when a seat opens. It is written in C# on .NET 10 with WPF and the Windows App SDK (unpackaged), and ships as an unsigned Inno Setup installer.

## Layout

- `src/` has five projects. [docs/architecture.md](docs/architecture.md) describes each one.
  - `SnuWatcher.Core`: domain rules, with no network, storage or Windows code.
  - `SnuWatcher.Application`: ports, watch management, monitoring and delivery.
  - `SnuWatcher.Infrastructure`: the SNU transport and parsers, and SQLite.
  - `SnuWatcher.Windows`: activation, the runtime host and the view models.
  - `SnuWatcher.Desktop`: the WPF app.
- `tests/` has four xUnit suites. `tests/scripts/` holds the publish, UI, installer and packaging checks.
- `scripts/` has `Test-Foundation.ps1` (the main test gate), `Build-Native.ps1` (the installer build) and the release-asset scripts.
- `installer/SnuWatcher.iss` is the Inno Setup script.
- `docs/` covers architecture, testing, privacy, releases and qualification records.
- `legacy/python-watcher/` is the earlier Python prototype. The solution doesn't build it.

## Toolchain

`global.json` pins .NET SDK **10.0.405** with roll-forward disabled, so no other SDK version can build the solution.

On the maintainer's PC, Windows has no .NET SDK installed, and the pinned SDK is in `D:\PROJECTS\SNU-Watcher\work\toolchain\dotnet`. Start each PowerShell session with:

```powershell
$env:DOTNET_ROOT = 'D:\PROJECTS\SNU-Watcher\work\toolchain\dotnet'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
dotnet --version  # must print 10.0.405
```

The Inno Setup 6.7.3 compiler is `D:\PROJECTS\SNU-Watcher\work\toolchain\InnoSetup\ISCC.exe`.

Restore runs in locked mode against the committed `packages.lock.json` files. If you add or update a package, update the lock files in the same change.

## Build and test

Build:

```powershell
dotnet build SnuWatcher.slnx -c Release
```

Before opening a pull request, run the main gate:

```powershell
./scripts/Test-Foundation.ps1
```

It restores in locked mode, builds Release and runs the four offline test suites. It fails if line or branch coverage of any suite's own assembly drops below 80%.

Also run the checks for what you changed. `Test-Foundation.ps1` and the four publish and UI scripts below take `-Dotnet <path>` if `dotnet` on PATH isn't the pinned SDK.

| You changed | Run |
| --- | --- |
| Views, view models, layout or UI text | `./tests/scripts/Test-StudentUi.ps1` |
| Storage or SQLite | `./tests/scripts/Test-PersistencePublish.ps1` |
| Monitoring or delivery | `./tests/scripts/Test-MonitoringPublish.ps1` |
| App startup or the runtime route | `./tests/scripts/Test-DesktopRuntime.ps1` |
| The installer | `./tests/scripts/Test-InstallerRecovery.ps1 -IsccPath <ISCC.exe>` |
| Packaging or release scripts | `./tests/scripts/Test-NativeBuildOutput.ps1` and `./tests/scripts/Test-ReleaseAssets.ps1` |
| The notification launcher | `powershell -NoProfile -File ./tests/scripts/Test-InstalledNativeDelivery.ps1` (Windows PowerShell 5.1) |

`Test-StudentUi.ps1` drives a real window and checks keyboard focus. Run it one at a time and leave the window alone while it runs. CI ([foundation.yml](.github/workflows/foundation.yml)) runs every check above except this UI journey on each push and pull request, so run the journey yourself whenever you touch the interface. [docs/testing.md](docs/testing.md) explains each check in detail.

Test output goes to the ignored `artifacts/` folder and grows fast: one UI journey run is about 350 MB. Delete `artifacts/` when you're done, and always before removing a worktree. Some paths inside it are longer than Windows' 260-character limit, and `git worktree remove` fails on them.

## Rules

- Keep automated checks offline. Don't send requests to SNU (`sugang.snu.ac.kr`), don't show real Windows notifications, and don't open the real profile in `%LOCALAPPDATA%\DuckFard\SnuWatcher`. The test scripts use private profiles and scripted sources for this reason. Live checks against SNU are the maintainer's job.
- Don't install, uninstall or run SNU Watcher on the maintainer's PC outside the test scripts. Clean-machine checks run in the maintainer's VM ([docs/native-validation.md](docs/native-validation.md)).
- When you fix a bug, add a test that fails before your change and passes after it.
- Work on a branch and open a pull request into `main`. Don't push to `main`, merge, tag, publish a release, change the version in `release.json` or sign anything. The maintainer does those ([docs/releases.md](docs/releases.md)).
- Dependabot opens dependency pull requests. Don't edit them, merge them, or base a branch on them.
- Write commit subjects as `type: what changed` in plain lower-case words, with `fix:`, `feat:`, `test:`, `docs:` or `release:`. Don't add AI attribution or co-author lines to commits or pull requests.
- Keep personal data out of the repo: no real watch databases, logs, screenshots with personal details, or paths that contain a user name.
- Don't write passwords, tokens or other secrets to files, in the repo or anywhere else on the maintainer's PC. If a step needs one, ask the maintainer.

## When pull requests overlap

- If your branch is built on another open branch, say so in your pull request and name the one that has to merge first.
- Before you say several pull requests can be merged in a given order, merge them in that order on a scratch branch from `main`. If that hits conflicts, fix them there, push that combined branch, and open it as one pull request into `main`. Its description lists the pull requests it contains and the files where you fixed conflicts. It also asks for a merge commit, not a squash, so that GitHub marks the included pull requests as merged.

## Reporting your work

- For every test, VM or live result you report, give the commit it ran on. Credit a result to a pull request only if it ran on that pull request's own commit.
- Push every branch your report depends on. Work that exists only on your machine isn't ready for review.
