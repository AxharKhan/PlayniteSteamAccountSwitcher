# Steam Account Switcher for Playnite

A Playnite extension that links each Steam game to a Steam account, then makes sure the right account is logged in before the game starts. (Mostly vibe coded.)

Works in **Desktop** and **Fullscreen** mode.

## Features

- **First-launch prompt** for Steam games without a linked account:
  1. Account A / Account B / …
  2. Always ask
  3. Whichever account is currently logged in
- **Remembers the choice** as a Playnite tag (`[Steam Account] …`)
- **Auto-switches Steam** when the linked account is not the one currently logged in (closes Steam, updates login files, relaunches Steam, then starts the game)
- **Ownership auto-tagging** (optional): games owned only by your main account are auto-linked; if your secondary account later buys the same game, the auto-link is cleared so you get prompted again
- **Manual management** via the game context menu (single or multi-select). Manual links are never changed by auto-tagging
- Friendly progress UI and error handling throughout

## Prerequisites

1. [Playnite](https://playnite.link/) 10+ (SDK 6.x)
2. Steam installed on Windows
3. Each Steam account signed in **at least once** on this PC with **Remember password** enabled  
   (this extension never handles passwords or 2FA — it only flips which saved account is active)
4. For ownership auto-tagging: your secondary Steam account API key (the same one used in Playnite → Steam → Additional accounts)

## Install

### From a release `.pext` (recommended)

1. Download the latest `.pext` from [Releases](https://github.com/AxharKhan/PlayniteSteamAccountSwitcher/releases)
2. Drag the file onto the Playnite window, or use **Add-ons → Install from file**
3. Restart Playnite

### From source (developers)

```powershell
git clone https://github.com/AxharKhan/PlayniteSteamAccountSwitcher.git
cd PlayniteSteamAccountSwitcher
dotnet build -c Release
```

Then in Playnite: **Settings → For developers → External extensions** → add the `bin\Release` folder → restart Playnite.

If Playnite is not under `%LOCALAPPDATA%\Playnite`:

```powershell
dotnet build -c Release -p:PlayniteDir="C:\Path\To\Playnite"
```

### Package a `.pext` yourself

```powershell
dotnet build -c Release
New-Item -ItemType Directory -Force .\dist | Out-Null
& "$env:LOCALAPPDATA\Playnite\Toolbox.exe" pack .\bin\Release .\dist
```

## Usage

1. Launch a Steam game from Playnite
2. If it has no link yet, pick an account (or let ownership auto-tag skip the prompt for main-only games)
3. On later launches, the extension switches Steam when needed and then starts the game

### Manual per-game management

Right-click one or more Steam games → **Steam Account Switcher**:

- **Set Steam account for launch…**
- **Clear account link**

You can also filter/group by the `[Steam Account] …` tags in Playnite’s normal tag UI.

### Ownership auto-tagging

Designed for the common Playnite setup:

- **Main account** connected with Steam web authentication
- **One or more additional accounts** under Steam → Additional accounts

**Important:** Playnite stores Steam API keys encrypted in `keys.dat`, so this extension can auto-import Account IDs but **not** the API keys. Paste key(s) in this extension's settings:

```
YOUR_STEAM_ID=YOUR_API_KEY_HERE
```

Multiple additional accounts are supported (one SteamID64 / key pair per line). Ownership uses **positive checks** on main and secondary libraries:

| Situation | Behavior |
| --- | --- |
| Owned only by main | Auto-link to main |
| Owned only by one secondary | Auto-link to that secondary |
| Owned by both | Prompt |
| Family-shared / borrow / unknown | Prompt (never assumed main) |

Open **Add-ons → Extensions → Steam Account Switcher → Settings** → **Import from Playnite Steam settings** → paste API keys for **main and secondary** → **Refresh ownership cache**.

For best results paste keys as:

```
{YOUR_STEAM_ID}MAINID=MAIN_API_KEY
{YOUR_STEAM_ID}SECONDARYID=SECONDARY_API_KEY
```

## Settings

| Setting | Description |
| --- | --- |
| Steam path override | Optional path if Steam is not detected automatically |
| Shutdown / login timeouts | How long to wait when closing Steam / waiting for login |
| Prompt on first launch | Show the account picker when a game has no link |
| Ownership auto-tagging | Enable/disable the secondary-ownership detection |
| Secondary API key / SteamID64 | Credentials used to query `GetOwnedGames` |
| Verbose logging | Extra detail in Playnite’s log for troubleshooting |

## Privacy & security

- Does **not** store or transmit Steam passwords or 2FA codes
- Only edits Steam’s existing “remembered account” selection (`loginusers.vdf` + `HKCU\Software\Valve\Steam\AutoLoginUser`)
- Writes a timestamped `.bak` of `loginusers.vdf` before every change, using an atomic write
- Never deletes `ssfn*` / credential files
- Your Steam Web API key stays local in this extension’s settings (and/or Playnite’s Steam plugin settings)
- Closing Steam is required to switch accounts — any running Steam game/overlay will be closed

## Troubleshooting

| Problem | What to try |
| --- | --- |
| Prompt never appears | Confirm the game is from the Steam library plugin; check that prompting is enabled |
| Steam asks for password/2FA after switch | Sign into that account once with **Remember password**, and avoid using Steam’s normal “Sign out” |
| Ownership auto-tag does nothing | Import/paste the secondary API key, set SteamID64 if needed, click **Refresh ownership cache** |
| Switch times out | Increase timeouts in settings; close Steam manually and retry |
| Wrong Steam path | Set **Steam path override** in settings |

Logs: Playnite → **Help → Open log directory** (`extensions.log` / `playnite.log`). Enable verbose logging in the extension settings when filing a bug, and include a Playnite diagnostics ID.

## Submitting to the Playnite addon database (optional)

To appear in Playnite’s in-app addon browser, publish a release `.pext`, then submit an addon manifest to the [Playnite addon metadata repository](https://github.com/JosefNemec/PlayniteAddonDatabase) following their contribution guide. Use the stable AddonId from `extension.yaml`: `SteamAccountSwitcher_AxharKhan`.

## License

[MIT](LICENSE)

## Disclaimer

This project is not affiliated with Valve or Playnite. Use at your own risk. Always keep Steam signed in with “Remember password” for accounts you want to switch between.
