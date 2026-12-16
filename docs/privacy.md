# Privacy and local data

SNU Watcher is an independent desktop companion. The preview does not ask for SNU credentials, import browser cookies, log in, submit registrations, or reserve seats. Registration and SNU Genie links open in your normal browser, where those services apply their own policies.

## Network use

The app sends anonymous course-catalog, search and detail requests to the official SNU registration service. Requests include selected academic terms, course identifiers and search filters. SNU and the network provider can observe these requests and the connection's IP address. A fresh anonymous HTTP session can keep service-issued cookies in memory; the app does not import an authenticated browser session or retain those cookies as a login.

When you choose **Add sections**, the app searches for the group's course codes in its saved term. Only sections you select and confirm join the locally saved group.

The preview has no project-operated server, analytics or automatic crash reporting. It does not upload your watchlist or database. Manual links to GitHub Releases and SNU/Genie use your browser and those sites' normal network behavior.

The installed app also checks for a new version, about a minute after it starts and then at most once a day while it runs. It asks GitHub's public API for this repository's release list (`api.github.com/repos/DuckFard/SNU-watcher/releases`). The request has no account, cookies or watch data; it carries only GitHub's required User-Agent, `SnuWatcher/<version>`. GitHub sees the request and your IP address. When a check finds a newer release, the app shows a short plain-text excerpt if release notes are available. The notice has a button that opens the release page for manual installation. Turn the check off in Settings > New versions. The app keeps release notes in memory for the current session. The switch, the time of the last successful check and any version it found are kept in `HKCU\Software\DuckFard\SnuWatcher`, which uninstall removes.

## Files on your computer

Watches, section identities, historical availability, delivery records and preferences are stored in SQLite under `%LOCALAPPDATA%\DuckFard\SnuWatcher`. Schema upgrades can create a verified local backup beside the database. These files contain personal course choices. Protect them as you would your timetable; they are not encrypted by the app and are protected by normal Windows user permissions.

Settings > **Back up watches** saves a local UTF-8 JSON file with the app version and export time, plus the ID, label, kind, exact section identities, initial-notice choice, Korea-local end date and status for each non-removed watch. The file contains your course choices and is unencrypted. Keep it private. SNU Watcher never uploads it. The file excludes seat counts, observations, alert history, delivery records, preferences, paths, cookies and term caches.

Restore shows a preview before it adds any watches. It skips expired watches and leaves watches with matching IDs as they are. When a matching ID belongs to a removed watch, the preview and result list the label and sections from the backup file. The result uses the watches that were removed when you confirmed the restore. To watch those sections again, find them in **Find courses** and add them as a new watch. If adding an active watch would exceed the section limit, restore reports it and continues with the rest. Restore itself does not contact SNU. The saved identities come from the catalog checks originally used to create the watches. At the first check after restore, the app reads each section again. If SNU no longer lists a section, the app shows its existing not-found or unavailable state.

Uninstall preserves local data by default. Quit the app, including its tray owner, before making an offline backup or managing its files. Do not remove a live SQLite WAL or shared-memory file. Do not overwrite a newer live database with an older backup to downgrade an app.

After startup recovery and about once a day while it runs, the app removes individual check and source request records older than seven days when saved state and live work no longer rely on them. It keeps watches, settings, current counts, alert history and delivery records. SQLite reuses freed pages for later writes. Automatic cleanup does not run `VACUUM` or shrink the database file. Storage reporting warns at 256 MiB without imposing a hard cap. Pause watches or quit to stop collecting new check records.

## Notifications and diagnostics

Windows notifications can display course identifiers, counts and observation times on the desktop, lock screen or notification center according to your Windows settings. Windows acceptance does not establish that a banner was shown. A notification's direct browser action does not give the app a reliable click receipt. Seen/NotSeen answers for test notifications record only your own answer about that test.

Diagnostic export is opt-in and local. Its bounded summary is limited to app/runtime versions, fixed health/readiness/preferences facts and storage byte sizes. It excludes database contents, course identifiers, watch names, account names, file paths, cookies, raw server responses and exception text. Review any file before sharing it. No export is uploaded automatically.

Development validation profiles and screenshots contain explicitly marked fixture data and remain separate from the normal profile. Maintainers must not attach personal databases, credentials, real watch exports or unreviewed logs to GitHub issues or releases.
