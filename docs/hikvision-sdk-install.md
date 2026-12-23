# Hikvision SDK: finding it, and fetching it only when it is missing

DVRTool needs Hikvision's Device Network SDK (`HCNetSDK.dll` + its `HCNetSDKCom` plugins) for
SDK live view and for door panels. It does **not** ship in the MSI: Hikvision's licence restricts
redistribution and our releases are on a public repo. Most of our PCs already carry it inside
iVMS-4200 or HikCentral Lite; a fresh PC can fetch Hikvision's own package on request.

Code: `src/DVRTool.Vendors.HikvisionSdk/SdkInstall.cs` (`SdkLocator`, `SdkValidator`,
`SdkInstaller`, `SdkPackage`), used by `SdkRuntime` in `HcNetSdk.cs`; CLI `dvrtool sdk status |
install | remove` (`SdkCommands.cs`); GUI "Get SDK…" on the Live toolbar (`MainWindow.Sdk.cs`).
Tests: `SdkInstallTests.cs`.

## Where the SDK is looked for (`SdkLocator.Candidates`)

1. `--sdk-dir`, else `OCB_SDK_DIR` — **exclusive**: when given, it is the only candidate, and an
   unusable one is an error naming that folder, never a silent fall-through to another copy.
2. DVRTool's own copy: `%LOCALAPPDATA%\DVRTool\HikvisionSdk\<version>\`, newest first.
3. Hikvision clients: `Program Files` and `Program Files (x86)`, plus every `InstallLocation`
   (and its parent) from an Uninstall entry whose name contains `iVMS` or `HikCentral`, each
   combined with the known client subfolders (`iVMS-4200 Site\iVMS-4200 Client\Client`,
   `iVMS-4200\iVMS-4200 Client\Client`, `HikCentral Lite\Client`, …). iVMS-4200 records only
   `C:\Program Files (x86)` as its InstallLocation, which is why the subfolders are still needed.

`dvrtool sdk status` prints every folder looked at, with why it was or was not usable.

## "Valid" (`SdkValidator.Problem`)

`HCNetSDK.dll` and `HCCore.dll` present, an `HCNetSDKCom` folder, and `HCNetSDK.dll`'s PE header
says **x64** (0x8664) — a 32-bit SDK in this 64-bit process is the classic `LoadLibrary` failure.
DVRTool's own copy must additionally have its `dvrtool-sdk.json` manifest (written last, so its
absence means an interrupted install) with every listed file present at the recorded size.
`SdkRuntime.IsInstalled` is "a valid candidate exists", cached per process; `SdkRuntime.Refresh()`
clears it after DVRTool installs one.

## Fetching (`SdkInstaller.InstallAsync`)

- **Nothing is downloaded when a valid copy exists anywhere** (unless `--force`). This is checked
  again inside the installer, not only by the caller.
- The package is **pinned in code** (`SdkPackage.Current`: URL, size, SHA-256, archive prefix).
  Hikvision does not Authenticode-sign these DLLs (6.1.11.40: only Intel's `libmmd.dll` is
  signed), so the pin is the whole trust root — the same stance as the update manifest key.
  A mismatch deletes the download and installs nothing.
- `assets.hikvision.com` answers **403 without a `hikvision.com` Referer**; the User-Agent can
  be our own `DVRTool/x.y.z`.
- The zip is ~300 MB (demos and PDFs); only `<root>/lib/` is unpacked (~50 MB), minus
  `ClientDemoEn.exe`, `*.lib` and `ClientDemoDll\`. Entries that would land outside the target
  folder are refused. Unpacking goes to a `.staging-*` folder, then a rename. The rename is retried
  for ~15 s (2026-12-23): antivirus scanning the new DLLs holds the folder, and Windows refuses it.
- Per-user, under `%LOCALAPPDATA%` — **no elevation**, in keeping with the updater.
- The zip sits in `.download\` until unpacking succeeds, so a failed unpack retries without
  re-downloading; it is deleted after.
- `dvrtool sdk remove --yes` deletes only DVRTool's folder, never a Hikvision client's.

**When Hikvision replaces the build**, the pinned URL starts failing (or the hash stops
matching): update `SdkPackage.Current` from the HiTools page
(`https://www.hikvision.com/en/support/tools/hitools/`, "Device Network SDK (for Windows
64-bit)"), re-hash, re-test live, release. The pin was last refreshed 2026-12-07 (V6.1.11.40
build 20260922, 312,302,044 bytes).

## 🪤 SDK console chatter and stdout

HCNetSDK and its plugins link the C runtime statically, so each module captures the process's
stdout handle at load time and prints to it: older builds print "Load OpenAL32.dll success!",
**6.1.11.40 prints `skip 127.0.0.1 or 0.0.0.0` on every connection** (27 lines in a 3-second
live view). `SdkRuntime` therefore points stdout at stderr for the duration of the module loads
and `NET_DVR_Init` (`StdoutToStderr`); the modules keep stderr for life, DVRTool's own
`Console.Out` keeps the real stdout. Verified: `dvrtool live` stdout has zero chatter lines with
both the 6.1.11.40 download and iVMS's 6.1.11.10; the downloaded build's lines appear on stderr.

## Verified 2026-12-07 (SHOP26, lab recorder KISFL)

- With iVMS-4200 Site installed: `sdk status` finds it; `sdk install --yes` downloads nothing.
- `sdk install --yes --force`: 312 MB downloaded in ~2.5 min, pin verified, 54 MB kept, zip
  removed; `sdk status` then lists the managed copy first.
- `dvrtool live` through the downloaded 6.1.11.40 copy: login, channel map (33…) and video.

## Verified 2026-12-07 (Joshua's home PC, released 1.4.0)

- A PC whose only Hikvision software is a **32-bit iVMS-4200**: its `HCNetSDK.dll` is present but
  unloadable here, the x64 check rejected it, so the Live tab offered "Get SDK…". The button
  downloaded and installed the SDK, and live view then played through the downloaded copy. This is
  the case the PE-machine check exists for: a "file exists" test would have called that PC
  installed and never offered the download.

Not yet exercised: door panels through the downloaded copy, and a PC with no Hikvision client at all.
