# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.9] - 2026-07-12

### Fixed
- Extension failed to load when installed from the GitHub Actions build (`FileNotFoundException` for `Newtonsoft.Json, Version=13.0.0.0`). The CI build compiled against a different Newtonsoft.Json version than Playnite ships; `Newtonsoft.Json.dll` is now bundled inside the package so it always resolves.

## [1.0.7] - 2026-07-12

### Fixed
- After switching accounts, the game auto-starts again: `StartGame` is deferred until `OnGameStarting` has fully exited (Playnite ignores relaunch calls made inside that handler).
- Adds a configurable post-login settle delay (default 8s) before auto-play.

## [1.0.6] - 2026-07-12

### Fixed
- Ownership auto-tagging no longer treats “not in secondary library” as main-owned (that mis-tagged secondary-only / borrowable games to the primary account).
- Loads **main and secondary** owned-game lists; auto-links only on positive ownership:
  - main-only → main
  - secondary-only → that secondary
  - owned by both / family-shared / unknown → prompt

## [1.0.5] - 2026-07-12

### Fixed
- Ownership refresh click handler no longer touches disk/network/dialogs on the UI thread (was freezing the modal settings window).
- Uses timed HTTP requests; skips broken Steam community XML fallback; requires a pasted API key.
- Result is shown via Playnite notification + status text instead of a blocking message box.

## [1.0.4] - 2026-07-12

### Fixed
- Ownership refresh no longer deadlocks/freezes the settings window — runs fully async in the background and reports status when finished.

## [1.0.3] - 2026-07-12

### Fixed
- Removing a `[Steam Account]` tag now clears the link — the next launch prompts again (tag is the source of truth).
- Refresh ownership cache no longer freezes the settings UI (runs under Playnite's progress dialog).

## [1.0.2] - 2026-07-12

### Fixed
- Account picker now always shows `DisplayName (username)` so accounts that share a persona name are distinguishable.
- Account switching now checks Steam's **active** user (`ActiveProcess\ActiveUser`), not only `AutoLoginUser`, so launches no longer skip the switch when the wrong account is already signed in.
- Account switch runs silently (no progress dialog); errors still surface if the switch fails.
- Tag resolution accepts username, `Persona (username)`, or an unambiguous persona name.

## [1.0.1] - 2026-07-12

### Fixed
- Auto-import of all Playnite Steam **Additional accounts** SteamID64 values (multiple supported).
- Clear messaging that Playnite encrypts API keys in `keys.dat`, so keys must be pasted into this extension for ownership detection.
- Support for multiple API keys via `SteamID64=APIKEY` lines.
- Account selection dialog now uses Playnite theme `TextBrush` so headers are readable on dark themes.

### Changed
- Settings: multiline secondary SteamID64 list; clearer import/refresh messaging.

## [1.0.0] - 2026-07-12

### Added
- First launch prompt to link a Steam game to a Steam account, with options for a specific account, Always ask, or Whichever is logged in.
- Automatic Steam account switching (shutdown → update `loginusers.vdf` + `AutoLoginUser` → relaunch) before starting a linked game.
- Ownership auto-tagging using the secondary account Steam Web API key (main-only games are auto-linked).
- Library refresh re-evaluation that clears auto-tags when the secondary account later owns a previously main-only game.
- Game context menu actions to set/change/clear account links (manual links are never auto-overridden).
- Settings for Steam path override, timeouts, prompting, ownership detection, and API key import from Playnite Steam settings.
- Timestamped `.bak` backups of `loginusers.vdf` before edits and atomic writes.
