# DVRTool installer (MSI)

One per-machine MSI carries both front ends: the GUI (`DVRTool.exe`) and the CLI
(`dvrtool.exe`), each published **self-contained win-x64** — target machines need no
.NET runtime. The WiX toolset is pulled as a NuGet SDK; the only build prerequisite
is the .NET SDK this repo already requires.

## Building

From the repo root:

```powershell
.\build-installer.ps1                 # -> artifacts\installer\DVRTool-1.0.0.msi
.\build-installer.ps1 -Version 1.2.0
.\build-installer.ps1 -SkipPublish    # repackage without re-publishing the apps
```

The script is a thin wrapper — the whole pipeline (publish both apps, link the MSI)
lives in [installer/DVRTool.Installer.wixproj](../installer/DVRTool.Installer.wixproj),
so this is equivalent:

```powershell
dotnet build installer\DVRTool.Installer.wixproj -c Release -p:ProductVersion=1.2.0
```

**From Visual Studio:** run either command in the built-in terminal
(View → Terminal). To build it as a project inside VS instead, install the free
[HeatWave for VS2022](https://www.firegiant.com/heatwave/) extension and add
`installer\DVRTool.Installer.wixproj` to the solution. The project is deliberately
**not** in `DVRTool.slnx`: without HeatWave VS can't load it, and a normal solution
build should not re-publish two self-contained apps every time.

## What it installs

| Piece | Where |
| --- | --- |
| GUI | `C:\Program Files\DVRTool\app\DVRTool.exe` |
| CLI | `C:\Program Files\DVRTool\cli\dvrtool.exe` |
| Start-menu shortcut | always |
| Public-desktop shortcut (`C:\Users\Public\Desktop`) | default on; `DESKTOP_SHORTCUT=0` skips it |
| System `PATH` | `...\DVRTool\cli` appended (so `dvrtool` works in any shell); removed on uninstall |
| Registry | `HKLM\SOFTWARE\DVRTool` — see below |
| Update policy | `HKLM\SOFTWARE\DVRTool\Updates\Enabled` = `UPDATES` (default 1); `UPDATES=0` disables self-update on this machine — see [updates.md](updates.md) |
| Automatic updates | off by default; `AUTOUPDATE=1` turns them on (SYSTEM scheduled task "DVRTool Automatic Update" + `Auto` under `...\Updates`), `AUTOUPDATE=0` turns them off, unset leaves the machine's choice alone. Done by the `dvrtool setup post-install` / `pre-uninstall` custom actions (deferred, SYSTEM, `Return="ignore"`) — see [updates.md](updates.md#automatic-updates) |

| Site server (optional) | **not installed by the MSI.** One PC per site runs `dvrtool server install` (or *Home → Site server…* in the app), which creates the `DVRToolSiteServer` service (LocalService), its data folder under `C:\ProgramData\DVRTool\site-server` and one firewall rule. The MSI only looks after it: a `ServiceControl` element stops it before files are replaced (deliberately no `Start` — a machine without the service must not fail the install), `dvrtool setup post-install` starts it again, and `setup pre-uninstall` removes the service and the rule. **The data folder is never deleted.** See [site-server.md](site-server.md) |

Discovery key for scripts and other programs (64-bit view):

```
HKLM\SOFTWARE\DVRTool
  InstallDir  REG_SZ  C:\Program Files\DVRTool\
  GuiExe      REG_SZ  C:\Program Files\DVRTool\app\DVRTool.exe
  CliExe      REG_SZ  C:\Program Files\DVRTool\cli\dvrtool.exe
  Version     REG_SZ  1.0.0
```

The Hikvision HCNetSDK native DLLs are **not** bundled (vendor-licensed); as always
the SDK folder is found at runtime via `--sdk-dir` / `OCB_SDK_DIR` / `DVR_SDK_DIR`
or probing of the usual iVMS/HikCentral install paths.

## Installing

```powershell
# Interactive (progress UI, no wizard)
msiexec /i DVRTool-1.0.0.msi

# Fully silent (needs an elevated shell — it's a per-machine install)
msiexec /i DVRTool-1.0.0.msi /qn

# Silent, no desktop shortcut, custom folder, with a log
msiexec /i DVRTool-1.0.0.msi /qn DESKTOP_SHORTCUT=0 INSTALLFOLDER="D:\Tools\DVRTool" /l*v install.log
```

Upgrades are major-upgrade in place: installing a higher `-Version` MSI replaces the
old one (same `UpgradeCode`); installing an older version over a newer one is
refused. This is also exactly what the built-in updater does ([updates.md](updates.md)):
it downloads the next release's MSI, verifies it against a signed manifest, and runs
`msiexec /i … /passive /norestart MSIFASTINSTALL=1`. The MSI authors `MSIFASTINSTALL=1`
itself as well, so **no install path creates a System Restore point**: the VSS snapshot behind
that checkpoint deadlocked a machine mid-upgrade on 2026-10-05 (updates.md). Silent uninstall:

```powershell
msiexec /x DVRTool-1.0.0.msi /qn        # or /x {ProductCode} without the file
```

Note the `PATH` change reaches new shells only — already-open terminals (and
services) keep their old environment until restarted.

## Maintenance notes

- `UpgradeCode` in [installer/Package.wxs](../installer/Package.wxs) is the product's
  permanent identity — **never change it**, or upgrades stop replacing old installs.
- `ProductVersion` must be numeric `x.y.z` (MSI limit: 255.255.65535). It defaults to
  `<Version>` in the root `Directory.Build.props`, which `release.ps1` bumps; bump at
  least the third field for every shipped build, or Windows treats it as the same product.
- The component GUIDs on the PATH/registry/shortcut components are likewise stable
  on purpose; only new components need new GUIDs.
- **LibVLC plugin cache** (2026-12-07): the GUI publish writes
  `libvlc\win-x64\plugins\plugins.dat` (`tools\vlc-plugin-cache.ps1`, run by the
  `VlcPluginCachePublish` target in `DVRTool.App.csproj`). Without it every launch loads all
  ~320 plugin DLLs; a cold start measured 10.3 s to first paint without the cache and 1.4 s
  with it, almost all of the difference AV-scanning those DLLs. The cache is keyed by each
  plugin's path, size and mtime, and MSI keeps the cabinet's file mtimes, so the one built in
  the publish folder is still valid once installed. A stale entry just costs that plugin's
  load, never a failure. Only x64 LibVLC ships (`VlcWindowsX86Enabled=false`, −96 MB), and the
  GUI publish is ReadyToRun (cold 1.6 s → 1.2 s).
