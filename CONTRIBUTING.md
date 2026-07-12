# Contributing

Thanks for your interest in improving Steam Account Switcher!

## Development setup

1. Install [.NET SDK](https://dotnet.microsoft.com/download) (6+ is fine for building `net462` projects).
2. Install [Playnite](https://playnite.link/) (the build references `%LOCALAPPDATA%\Playnite\Playnite.SDK.dll` by default).
3. Clone this repository and build:

```powershell
dotnet build -c Release
```

4. In Playnite: **Settings → For developers → External extensions** → add:

`D:\path\to\PlayNiteSteamAccountSwitcher\bin\Release`

5. Restart Playnite.

Optional: set `PlayniteDir` if Playnite is not in the default location:

```powershell
dotnet build -c Release -p:PlayniteDir="C:\Path\To\Playnite"
```

## Packaging a `.pext`

```powershell
& "$env:LOCALAPPDATA\Playnite\Toolbox.exe" pack .\bin\Release .\dist
```

## Reporting bugs

Please include:

- Playnite version
- Extension version
- A short description of the accounts setup (main auth / secondary API key)
- Playnite **diagnostics ID** (Help → Create diagnostics package)
- Whether verbose logging was enabled (extension settings)

Do **not** paste Steam API keys or passwords into issues.
