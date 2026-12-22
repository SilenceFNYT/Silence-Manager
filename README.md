# Silence Manager

Silence Manager is a Windows desktop mod manager for the **PCVR version of Gorilla Tag**. It uses WPF and .NET 8, and keeps a bundled catalog snapshot from MonkeForge so the library can still be browsed when the catalog service is offline.

> This is an independent community tool. It is not affiliated with, endorsed by, or sponsored by Another Axiom or Gorilla Tag.

## Interface overview

- **Sidebar:** Mods, Installed, Configs, and Settings.
- **Mods:** search, category filter, version/author details, supported loader badges, dependencies disclosed by the supplied catalog, and links to each MonkeForge project/source page.
- **Details panel:** description, release state, access requirements, and install availability for the selected entry.
- **Bottom action bar:** Install / Update Selected, Launch Gorilla Tag, and Open Plugins Folder.
- **Installed:** lists mods installed and tracked by Silence Manager, with enable/disable and uninstall actions.
- **Configs:** lists `.cfg` files beneath `BepInEx/config` and opens the selected file in Notepad.
- **Settings:** auto-detects or manually selects `Gorilla Tag.exe`, and installs/updates the latest stable Windows x64 BepInEx 5 package.

## Catalog

`mods.json` contains the bundled first-page MonkeForge catalog snapshot (`page=1`, `limit=12`, retrieved 2026-12-22). The Mods view includes **Previous / Next** navigation for pages 1–3. Pages 2 and 3 are loaded from the same MonkeForge API on demand; each retrieved page is cached under `%LOCALAPPDATA%\\SilenceManager\\catalog\\page-N.json` so it remains available when MonkeForge is temporarily offline. The page count follows the API's `total` and `limit` fields, with the three requested pages available in the interface.

### Import a local mod collection

Use **＋ Import local ZIP** in the Mods view to import the supplied folder-based mod bundle. The ZIP must contain a `SilenceMods` root folder, with one folder per mod, plus optional `Author.txt` and `Description.txt` files and one or more `.dll` files inside each mod folder. The app reads the author and description text directly from those files.

Each subfolder becomes one catalog card named after the folder. All DLLs within that mod folder are installed together into one directory under `BepInEx/plugins`. For example, Computer Interface installs both `ComputerInterface.BepInEx.dll` and `ComputerInterface.Commands.BepInEx.dll` into `BepInEx/plugins/Computer Interface`. The imported archive is copied to `%LOCALAPPDATA%\\SilenceManager\\LocalMods\\SilenceMods.zip` and loaded again the next time the app starts.

The local ZIP importer currently assigns the Cosmetic category to Gorilla Shirts and Utilities to the other supplied local mods. It does not need a MonkeForge project URL for locally bundled entries.

The included catalog entries are:

| Mod | Author | Version | Category |
|---|---|---:|---|
| MonkeOS | Brady | 2.2.8 | Other |
| BingusNametags++ | sirkingbinx | 1.9.1 | Cosmetic |
| MonkeMessenger | Olibobs | 1.1.0 | Utilities |
| Computer Interface | DecalFree | 2.1.6 | Utilities |
| MonkeFrames | monkeframes | 2.2 | Utilities |
| UltimateMenu | MATTRAX | 1.8.102 | Utilities |
| OculusReportMenu | sirkingbinx | 2.4.0 | Utilities |
| Gorilla Sounds | atp892 | 1.1 | Gameplay |
| BinxWatch | binxutils | 1.0.0 | Cosmetic |
| BinxShaders | binxutils | 1.0.1 | Utilities |
| BinxOS | binxutils | 0.1.2 | Utilities |

The browse response does not include direct release-file URLs. For installation, Silence Manager follows the documented MonkeForge flow: fetch the selected mod's details and stable release, choose the `bepinex5` asset, then download its returned HTTPS URL. It does not guess a GitHub asset URL from a repository name.

## Install behavior and safety checks

- **BepInEx 5:** discovers the latest non-prerelease `v5.*` release from the official BepInEx GitHub Releases API, selects its `win_x64` ZIP, and extracts it into the selected game folder.
- **Mod packages:** supports MonkeForge `dll` and `zip` releases for BepInEx 5, plus imported local mod collections. A local mod folder can contain multiple DLLs; all are unpacked together into that mod folder under `BepInEx/plugins`.
- **Archive safety:** rejects path traversal, unexpected archive sizes, excessive entry counts, and unsupported file types. Download and extraction sizes are capped.
- **Update safety:** refuses to overwrite a plugin folder that is not already tracked by Silence Manager. Existing managed folders are backed up during replacement and restored if the install fails.
- **Game-running checks:** install, update, disable, and uninstall actions stop when the Gorilla Tag process is running.
- **Enable / disable:** renames managed `.dll` files to `.dll.disabled`, and restores their names when re-enabled.
- **Uninstall:** removes only the mod-specific folder created and tracked by Silence Manager. It does not clean up unrelated files or third-party mods.
- **Paid/gated mods:** are not downloaded unless MonkeForge reports the account as owning the item. This release does not implement MonkeForge account sign-in or purchase flows; open the mod page to handle access there.
- **Injector-only mods:** are shown but are not installed by this version. Injector delivery requires a separate account-aware flow that is not implemented here.
- **Dependencies:** only dependencies explicitly present in the supplied catalog descriptions are listed. For example, MonkeOS identifies GorillaLibrary and GorillaLibrary.Wardrobe. Other dependency declarations may need to be checked on the mod's own page.

## Requirements

- Windows 10/11 x64.
- .NET 8 SDK for development/building. The GitHub Actions workflow publishes a self-contained Windows x64 executable.
- Gorilla Tag PCVR installed through Steam or Meta/Oculus PC software.
- Internet access for refreshing MonkeForge metadata and downloading BepInEx/mod releases.

## Build and run

### Visual Studio

1. Install Visual Studio 2022 with the **.NET desktop development** workload and the .NET 8 SDK.
2. Open `SilenceManager.sln`.
3. Set `SilenceManager` as the startup project.
4. Build and run with `F5`.

### .NET CLI

```powershell
dotnet restore .\SilenceManager.sln
dotnet build .\SilenceManager.sln -c Release
dotnet run --project .\src\SilenceManager\SilenceManager.csproj
```

### Publish a standalone EXE

```powershell
dotnet publish .\src\SilenceManager\SilenceManager.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true `
  -o .\artifacts\SilenceManager
```

The self-contained executable is written to `artifacts/SilenceManager/SilenceManager.exe`.

## Data locations

- Application settings: `%LOCALAPPDATA%\SilenceManager\settings.json`
- Installed-mod tracking: `%LOCALAPPDATA%\SilenceManager\installed.json`
- Bundled catalog: `mods.json` beside the application.
- Additional catalog pages: `%LOCALAPPDATA%\\SilenceManager\\catalog\\page-2.json` and `page-3.json`.
- Mod files: `<Gorilla Tag>\BepInEx\plugins\<mod-guid>\`
- Mod configs: `<Gorilla Tag>\BepInEx\config\`

## Verified service references

- MonkeForge API endpoint docs: <https://monkeforge.org/docs/api/endpoints>
- MonkeForge browse endpoint: <https://monkeforge.org/api/v1/mods?sort=newest&page=1&limit=12>
- MonkeModManager (Avalonia reference): <https://github.com/arielthemonke/MonkeModManager>
- BepInEx 5 releases: <https://github.com/BepInEx/BepInEx/releases>
- Gorilla Tag modding guide: <https://github.com/burritosoftware/GorillaTag-Modding-Guide>

## Known limitations

- Windows/WPF only; Steam and Meta/Oculus PCVR paths are supported. Quest standalone is not supported.
- Silence Manager targets BepInEx 5 for one-click mod installs. Although some catalog records advertise other loaders, they are not installed through this BepInEx 5 workflow.
- It does not implement BepInEx 6, MelonLoader, MonkeForge OAuth/account sign-in, paid purchases, or injector deployment.
- It does not install Utilla or Bepinject automatically. Those libraries are not declared as structured dependencies in the supplied first-page catalog response.
- The bundled snapshot contains page 1 records from 2026-12-22. Pages 2 and 3 are retrieved from the live MonkeForge API when opened, then cached locally; an initial online connection is required to populate those pages.
- No build was run in the authoring environment because the .NET SDK is unavailable there. The included Windows GitHub Actions workflow builds and publishes the project on push; use that result to verify the Windows compile.
