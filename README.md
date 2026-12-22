<div align="center">

<p>
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/readme/hero-dark.png">
  <img src="docs/assets/readme/hero-light.png" width="100%" alt="SNU Watcher: watch the courses you want, hear when a seat opens. My watches shows one watch for the 2026 Winter Semester. A Windows notification shows 24 seats available for 200.105 (001), with 76 of 100 seats filled at the KST check time.">
</picture>
</p>

<a href="https://github.com/DuckFard/SNU-watcher/releases/tag/v1.1.0"><img src="https://img.shields.io/badge/Download-1.1.0-376DC8?style=for-the-badge" alt="Download 1.1.0"></a>
<a href="https://github.com/DuckFard/SNU-watcher/actions/workflows/foundation.yml?query=branch%3Amain"><img src="https://img.shields.io/github/actions/workflow/status/DuckFard/SNU-watcher/foundation.yml?branch=main&style=for-the-badge&label=checks" alt="Windows foundation checks on main"></a>
<img src="https://img.shields.io/badge/Windows_11-x64-4A5568?style=for-the-badge" alt="Windows 11 x64">
<a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-4A5568?style=for-the-badge" alt="MIT License"></a>

**English** · [한국어](README.ko.md)

**[Download](#download)** · [How it works](#how-it-works) · [Screens](#a-look-inside) · [Privacy](docs/privacy.md) · [Develop](#develop-locally)

</div>

SNU Watcher is a Windows desktop app for Seoul National University students who are waiting for a place in a full class. It checks the sections you choose, alerts you when a seat becomes available, and takes you to the official SNU registration page so you can try to register.

> [!NOTE]
> **[SNU Watcher 1.1.0](https://github.com/DuckFard/SNU-watcher/releases/tag/v1.1.0) is available for Windows 11 x64.** Back up and restore your watches, manage several watches at once, and add sections to an existing group. Find courses retries the current term after you reconnect, and new-version notices show a short excerpt from the release notes. The installer is unsigned. See the release notes for limitations and [development progress](docs/PROGRESS.md) for qualification evidence.

## What it does

<table>
<tr>
<td width="33%" valign="top">
<img src="docs/assets/readme/icon-find.svg" width="40" height="40" alt=""><br>
<b>Find courses</b><br>
Search the current term by course name or keyword, or open Advanced search for code, section, instructor, college, department, grade or degree program. Search with nothing entered to list every course in the term, page by page.
</td>
<td width="33%" valign="top">
<img src="docs/assets/readme/icon-compare.svg" width="40" height="40" alt=""><br>
<b>Compare sections</b><br>
View instructors, schedules, locations, enrollment, capacity, and available seats.
</td>
<td width="33%" valign="top">
<img src="docs/assets/readme/icon-watchlist.svg" width="40" height="40" alt=""><br>
<b>Build a watchlist</b><br>
Watch one exact section or group several sections under a course, such as any selected section of College Writing.
Open a saved group in My watches and choose **Add sections** to search the group's term and confirm more sections.
</td>
</tr>
<tr>
<td valign="top">
<img src="docs/assets/readme/icon-alerts.svg" width="40" height="40" alt=""><br>
<b>Get seat alerts</b><br>
Receive a Windows popup identifying the course and section, with a shortcut to official SNU registration.
</td>
<td valign="top">
<img src="docs/assets/readme/icon-manage.svg" width="40" height="40" alt=""><br>
<b>Manage your watches</b><br>
Add, pause, resume, or remove watches, choose when they expire, and let SNU Watcher start in the tray when you sign in to Windows. Mark several watches on the current page to pause, resume, or remove them together. You can watch up to 2,000 distinct sections at once, and a section shared by several active watches counts once. There is a separate cap of 2,000 saved watch entries, including removed watches. Use **Settings > Back up watches** to save them to an unencrypted file and restore them on another PC. The restore preview and result list the names and sections of watches skipped because they were removed in this app. To watch those sections again, find them in **Find courses** and add them as a new watch.
</td>
<td valign="top">
<img src="docs/assets/readme/icon-freshness.svg" width="40" height="40" alt=""><br>
<b>Check data freshness</b><br>
See the last successful check and clear status messages when information is delayed or unavailable.
</td>
</tr>
<tr>
<td valign="top">
<img src="docs/assets/readme/icon-history.svg" width="40" height="40" alt=""><br>
<b>Review alerts</b><br>
Browse saved opening events and delivery status, test Windows notifications, and choose whether alerts make a sound.
</td>
<td valign="top">
<img src="docs/assets/readme/icon-explore.svg" width="40" height="40" alt=""><br>
<b>Explore further</b><br>
Open SNU Genie in your browser for additional course information.
</td>
<td valign="top">
<img src="docs/assets/readme/icon-health.svg" width="40" height="40" alt=""><br>
<b>Check local health</b><br>
Read cached notification/source status and storage sizes, and export a small privacy-safe diagnostic summary locally.
</td>
</tr>
</table>

## A look inside

<table>
<tr>
<td colspan="2"><img src="docs/assets/readme/screen-find-courses-ko.png" width="100%" alt="Find courses in Korean with live data. The term, 2026 겨울학기, is shown above the search box, Advanced search is open with grade, degree program, college, department, course code, section and instructor fields, and the results show 279 sections and the search completion time in KST."></td>
</tr>
<tr>
<td colspan="2" align="center"><sub><b>Find courses</b>, here in Korean: the term is shown above the search box, and Advanced search adds the detailed filters.</sub></td>
</tr>
<tr>
<td width="50%"><img src="docs/assets/readme/screen-alerts.png" width="100%" alt="Alerts in English shows one opening for 200.105 (001) with 24 seats available. Windows accepted the notification, timestamps are in KST, and buttons open official registration or copy the course and section."></td>
<td width="50%"><img src="docs/assets/readme/screen-settings.png" width="100%" alt="Settings in English: language, target refresh interval, notification sound, what closing the window does, and Start with Windows turned off."></td>
</tr>
<tr>
<td align="center" valign="top"><sub><b>Alerts</b> keep each opening and its delivery status.</sub></td>
<td align="center" valign="top"><sub><b>Settings</b> cover language, check interval, sound and the tray.</sub></td>
</tr>
</table>

<sub>These screens show live data from the official registration site, captured on a test PC; course and instructor names are as SNU publishes them.</sub>

## How it works

1. **Find the course you want.** SNU Watcher reads the current term from the registration site and shows it above the search box, so there is no term to select. If it can't be read, for example when the computer starts without a connection, it is read again by itself when Windows reports the connection is back or a watch check reaches the site. If the connection returns while the lookup is still running, the app waits for that lookup to finish and retries once if it fails and the computer is still online and awake. Use "KR | EN" at the top right to switch language.
2. **Add a section, or a group of acceptable sections,** to your watchlist.
3. **Keep SNU Watcher running** while it checks for availability changes, or turn on Start with Windows in Settings.
4. **When a seat opens,** click the notification to open the [official SNU registration site](https://sugang.snu.ac.kr/sugang/co/co010.action) and register yourself.

> [!IMPORTANT]
> **An alert does not reserve a seat.** Another student may register first, and registration restrictions still apply. SNU Watcher leaves registration to you on the official site.

SNU Watcher is an independent project and is not affiliated with or endorsed by Seoul National University.

## Download

SNU Watcher targets **Windows 11 x64**. The installer includes its runtimes, so no development tools are needed.

1. Download `SnuCourseWatcher-1.1.0-windows-x64-Setup.exe` from the [1.1.0 release](https://github.com/DuckFard/SNU-watcher/releases/tag/v1.1.0).
2. Run the installer and launch SNU Watcher.

**Upgrading from 1.0.0?** Quit SNU Watcher, including any copy in the tray, then run the new installer. It installs to the same per-user folder and keeps your watches, settings and alert history. If you use a preview older than 0.1.0-preview.4, check the Releases page for updates.

**Start with Windows** is off until you turn it on in Settings. When it is on, SNU Watcher starts in the tray after you sign in, so your watches keep running after a restart.

**Edge download warnings.** Use only this repository's [release files](https://github.com/DuckFard/SNU-watcher/releases). Edge may warn before Windows does. If the download list says the file **isn't commonly downloaded**, open the file's **More actions (...)** menu and choose **Keep**. If Edge then asks you to make sure you trust the file before opening it and shows an unknown publisher, select the small arrow on the **Delete** button and choose **Keep anyway**. Pressing **Delete** itself removes the download.

The installer is **not code-signed**, so Windows may show publisher or reputation warnings. Use only this repository's release assets. Dependency notices, a scoped SBOM and build metadata accompany the installer. See the [code signing policy](docs/code-signing-policy.md).

**Smart App Control:** on a PC where it is turned on (Windows Security > App & browser control), Windows blocks unsigned apps and offers no "Run anyway", so SNU Watcher cannot start there.

The app checks GitHub for a new version once a day and shows a notice with a link to its release page and a short excerpt when release notes are available; installing it stays manual (turn the check off in Settings > New versions). Automatic installation of updates, automatic alert history pruning, and background discovery of new group sections are deferred. The app removes eligible check and source request records older than seven days and keeps watches, settings and alert history. The local storage warning is set at 256 MiB and is independent of routine cleanup and does not impose a hard limit. See [privacy and local data](docs/privacy.md) and [diagnostics](docs/diagnostics.md).

The earlier command-line prototype is preserved in [legacy/python-watcher](legacy/python-watcher/), along with its setup instructions and known limitations.

## Develop locally

The desktop uses **C# / .NET 10 and WPF**, with native Windows notifications and SQLite for local watches and delivery records. Search, watch management and English/Korean settings use owned asynchronous controllers; availability and the last successful check remain separate from loading and error states. The notification integration records Windows acceptance separately from a student's confirmation that a test banner appeared. Installed-app qualification for each published release is recorded in [native validation](docs/native-validation.md).

The **2026-11-02** live recheck passed catalog, two-page search, exact section details and previous-year metadata through the production gateway. The adapter now follows SNU's observed catalog initialization flow and validates source-reported academic years. Unsupported responses still produce unavailable data rather than invented availability. See the [integration evidence](docs/integrations/snu.md); these reads do not establish an institution-approved polling rate.

The desktop app is on the `main` branch. On Windows 11 x64, install the exact .NET SDK version pinned in [global.json](global.json), then run:

```powershell
git clone https://github.com/DuckFard/SNU-watcher.git
cd SNU-watcher
.\scripts\Test-Foundation.ps1
```

The script restores locked dependencies, builds the solution, and runs the offline foundation tests with an 80% line and branch coverage requirement. These tests do not log into SNU, submit registrations, or send Windows notifications.

See [native validation](docs/native-validation.md) for instructions to build the current test app and installer. Installer builds also require Inno Setup.

## Project documentation

- [Development progress](docs/PROGRESS.md) — implemented work, test evidence, and open milestones.
- [Implementation plan](docs/DESKTOP_APP_PLAN.md) — feature scope, monitoring behavior, and release requirements.
- [Architecture](docs/architecture.md) — application structure and design decisions.
- [SNU integration](docs/integrations/snu.md) — data sources, verified behavior, and limitations.
- [Testing](docs/testing.md) — automated checks and coverage requirements.
- [Privacy](docs/privacy.md) and [security policy](SECURITY.md) — local data, diagnostic sharing and vulnerability reporting.
- [Releases](docs/releases.md) — unsigned packaging, verification, manual upgrade and recovery limits.
- [Code signing policy](docs/code-signing-policy.md) — unsigned releases and Windows download warnings.

## License

Original project code and documentation are licensed under the [MIT License](LICENSE), copyright 2026 DuckFard. Third-party dependencies, SNU data, branding, and other external content retain their respective terms.
