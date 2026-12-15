# DVRTool updates

Every installed DVRTool — the GUI and `dvrtool` alike — can find the newest release, prove it
is ours, and install it in place. The MSI stays the only installer: an update is the next
`DVRTool-x.y.z.msi` run as a major upgrade over the current one (`docs/installer.md`), so the
install dir, PATH entry, `HKLM\SOFTWARE\DVRTool` key and UpgradeCode are exactly what a hand
install leaves. Nothing downloads or installs without a click or a `--yes` — unless an
administrator has turned on [automatic updates](#automatic-updates) for that machine.

Code: `src/DVRTool.Core/Updates/` (all the reasoning), `MainWindow.Updates.cs` +
`UpdateWindow` (GUI), `UpdateCommands.cs` (CLI), `tools/DVRTool.ReleaseSign` and
`release.ps1` (the release side).

## Where releases live

GitHub Releases on `Key-Information-Solutions/DVRtool`. A release is the tag `vX.Y.Z` plus
three assets:

| Asset | What it is |
| --- | --- |
| `DVRTool-X.Y.Z.msi` | the installer `build-installer.ps1` produces |
| `update.json` | the manifest: version, MSI file name, size, SHA-256, notes URL, published time, `keyId` |
| `update.json.sig` | Ed25519 signature over the exact bytes of `update.json`, base64 |

Clients ask `https://api.github.com/repos/Key-Information-Solutions/DVRtool/releases/latest`
anonymously (60 requests/hour per address; a client checks once a day), fetch `update.json` and
`.sig`, verify, compare versions, and only then offer the MSI. `/latest` skips **pre-releases
and drafts**, which is the test path: `release.ps1 -PreRelease` publishes a build no installed
DVRTool will see; install it by hand at one site; promote it with
`gh release edit vX.Y.Z --prerelease=false` when it has earned the fleet.

## Why a release is believed

**GitHub is where a release comes from, not why it is trusted.** The app carries an Ed25519
public key (`UpdateSigning.PublicKeyHex`, key id `a68b6dde`); a manifest that does not verify
against it is refused with a loud "NOT signed by the DVRTool release key" and is never offered,
however it arrived and whatever TLS said. The MSI is then held to the signed manifest's size and
SHA-256 before it is run, and a mismatch deletes the download. So a compromised GitHub account,
a stolen `gh` token or an interposed proxy can at worst make the check fail; none of them can
put code on a workstation.

The private key lives on the release machine only:
`%USERPROFILE%\.dvrtool-release\update-signing.key`, DPAPI-protected to the Windows user that
made it (like the saved device passwords). **Back it up** somewhere that is not that machine:
without it no future release can be signed, and the only recovery is shipping a new key by hand
to every install. It is deliberately **not** in CI: a key in GitHub Actions secrets would make a
GitHub compromise equal to a key compromise, which is the one thing the key exists to prevent.

```powershell
dotnet run --project tools\DVRTool.ReleaseSign -- keygen     # once; refuses to overwrite
dotnet run --project tools\DVRTool.ReleaseSign -- pubkey     # does the key match this build?
dotnet run --project tools\DVRTool.ReleaseSign -- verify --manifest update.json
```

Rotation is designed but not built: `keyId` in every manifest names the key that signed it, so
a future build can carry two keys and a release signed by the old one can introduce the new.
Today exactly one key is accepted. Authenticode code signing is not assumed; if a certificate
is bought it adds on top of this and does not replace it.

## Versioning

One number, `<Version>` in `Directory.Build.props`. Every assembly is stamped with it, and the
installer's `ProductVersion` defaults to it, so the version the running app compares against a
manifest **is** the version the MSI's upgrade logic compares. Numeric `x.y.z` only (the MSI
limit); `ProductVersion.TryParse` refuses a fourth field or any `-pre`/`+sha` suffix. Versions
compare as `System.Version`, never as strings. The numbered line starts at **1.1.0** so that
the first real release is distinguishable from every unversioned `1.0.x` hand-built install,
all of which upgrade cleanly to it.

## Cutting a release

```powershell
.\release.ps1 -Version 1.2.0                 # tests, bump, commit, tag, MSI, sign, publish
.\release.ps1 -Version 1.2.1 -PreRelease     # one-site test build
.\release.ps1 -Version 1.2.0 -NoPublish      # everything but the GitHub release
```

The script refuses a dirty tree, a branch other than `main`, an existing tag, a version not
above the current one, failing tests, and a signing key that does not match the public key
compiled into the build it just made. It commits `Release x.y.z`, tags `vx.y.z`, pushes both,
and creates the release with generated notes (or `-Notes "…"`). Assets are left in
`artifacts\release\<version>\` for a hand publish if `gh` fails.

## What the client does

**GUI.** On startup, if the last check is more than 24 h old, a quiet check runs after the
device list loads. Only an *available* result shows anything: a banner above the tabs —
*What's new* (browser), *Install now*, *Skip this version*, ✕ — that never steals focus from a
live view. *Install now* opens a small window that downloads with progress, verifies, and then
waits for **Install and restart**: msiexec is launched (`/passive /norestart` — a progress bar,
no questions; Windows shows UAC once, naming the MSI), the main window closes through its
normal cleanup, and `cmd.exe` relaunches the new GUI when msiexec exits 0. The `?` at the right
of the status bar is About: version, install dir, last check, release key id, and a manual
check whose every outcome reaches the status bar. A **signature rejection is never quiet**,
even on the automatic check.

**CLI.** The fleet path, scriptable from any remote-management tool:

```
dvrtool --version                 # dvrtool 1.1.0
dvrtool update check [--json]     # exit 0 up to date, 10 newer available, 3 disabled, 1 error
dvrtool update download           # prints the verified path under %LOCALAPPDATA%\DVRTool\updates
dvrtool update install --yes      # download, verify, msiexec /passive; --quiet for /qn
```

`install` without `--yes` refuses, matching the repo's `--force` convention for writes.

**Refusals.** `UpdatePolicy` reads `HKLM\SOFTWARE\DVRTool`. A copy running from outside
`InstallDir` (a dev build in `bin\`, an unzipped folder) reports *not an installed copy* and
never offers — msiexec from it would upgrade some other install and leave the running one
untouched. `HKLM\SOFTWARE\DVRTool\Updates\Enabled = 0`, written when the MSI is installed with
`UPDATES=0`, is the per-machine switch for a locked-down client workstation: the GUI shows
nothing at all and `dvrtool update check` reports the policy (exit 3).

```powershell
msiexec /i DVRTool-1.2.0.msi /qn UPDATES=0     # this machine never checks
```

Per-user state (`%APPDATA%\DVRTool\updates.json`): last check, skipped version, last seen
version, auto-check flag. Losing it costs one extra check and one re-shown banner, so it loads
quietly — unlike the pin files, whose contents guard writes to recorders.

## Automatic updates

Opt-in, per machine, **off by default**. A client workstation run by staff without admin rights
can never take an update through the click path, because the per-machine MSI needs UAC. With
automatic updates on, a SYSTEM scheduled task installs each signed release silently while
DVRTool is closed. With it off, everything above is unchanged. `UPDATES=0` still wins over
everything: the task does nothing (exit 3) and `auto on` is refused.

Code: `AutoUpdateState.cs` (HKLM state + housekeeping), `AutoUpdateTask.cs` (task XML + COM),
`AutoUpdateRun.cs` (the decision, every effect behind `IAutoUpdateHost`), `AutoUpdateRunner.cs`
(the real host, in-use probe, log); `UpdateCommands.cs` / `SetupCommands.cs` (CLI + installer
hooks); `AboutWindow` and `MainWindow.Updates.cs` (GUI); `App.xaml.cs` (startup guard).

**Turning it on.**

```powershell
dvrtool update auto on            # elevated prompt; registers the task, Auto=1
dvrtool update auto off           # elevated; deletes the task, clears the state
dvrtool update auto status [--json]
msiexec /i DVRTool-1.5.0.msi /qn AUTOUPDATE=1    # at install time (0 = off, unset = leave alone)
```

The GUI's About window (`?` in the status bar) has the same switch: it runs
`dvrtool update auto on|off` elevated (`runas`, so Windows asks an administrator once) and then
shows what the machine actually says — a declined prompt leaves the box as it was.

**The task.** `DVRTool Automatic Update` in the root task folder, principal SYSTEM
(`S-1-5-18`, highest), action `"<InstallDir>\cli\dvrtool.exe" update auto-run`, triggers hourly
(indefinitely, first run an hour after registration) and 10 minutes after boot;
`StartWhenAvailable`, runs on battery, `IgnoreNew`, `ExecutionTimeLimit` 1 h. Its security
descriptor `D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)` lets any signed-in user **run** it (not
change it): the action is a fixed command line with no input, so that grant is "check now" and
nothing more, and it is what lets a standard user's GUI start it on close. It is registered
through the Task Scheduler COM API by late binding (`Schedule.Service`, `RegisterTask` with
`TASK_CREATE_OR_UPDATE` and the SDDL) — no schtasks.exe, no temp XML file. The start boundary
is an hour out on purpose: a past one makes `StartWhenAvailable` fire on registration, which
inside the MSI's own post-install step would start a second installer next to the running one.

**One run** (`dvrtool update auto-run [--now]`, `AutoUpdateRun.ExecuteAsync`):

1. Policy disabled → exit 3. `Auto` not 1 → exit 0, nothing done. Not elevated/SYSTEM → exit 2.
2. Housekeeping: an installed version ≥ Pending/Installing clears them (the update landed). An
   `InstallingVersion` older than 30 minutes that has not landed counts one failure against
   that version and is cleared; a younger one means "install in progress" → exit 0.
3. Check when due (the 24 h `UpdateSettings.IsCheckDue`, kept in **SYSTEM's own** profile),
   on `--now`, **or whenever a version is pending** — the staged MSI is never installed on the
   strength of an earlier run: the manifest is re-verified and the file re-hashed first. A
   failed check is not recorded, so a network outage is retried next hour. Per-user *Skip
   this version* does not apply: a machine put on automatic updates takes every signed release.
4. Download + verify with the ordinary `UpdateClient` path, then `PendingVersion` is set.
5. In use? Any other process running from `InstallDir` (the GUI, another `dvrtool.exe`), except
   our own PID and `AutoUpdateRunner.ExcludedProcessIds` (a hook for a service the MSI stops
   and restarts itself). Only names we ship are considered, and one of those whose path cannot
   be read counts as in use. Poll every 2 s for up to 60 s (the GUI starts the task while it
   is exiting); still in use → exit 0, *deferred*, Pending stays.
6. Set `InstallingVersion`/`InstallingSinceUtc`, launch `msiexec /i … /qn /norestart
   MSIFASTINSTALL=1 /l*v "<updates>\msi-<version>.log"` under `cmd.exe`, exit 0 at once — this
   `dvrtool.exe` is one of the files being replaced. The upgrade's own post-install hook then
   re-registers the task from the new build.

Every run appends one line to `<updates>\auto-update.log` (cut to its newest half past
~256 KB); `<updates>` is `%LOCALAPPDATA%\DVRTool\updates` of the account that ran it — for the
task, `C:\Windows\System32\config\systemprofile\AppData\Local\DVRTool\updates`. Nothing
throws out of auto-run; every failure is a log line and exit 1.

**Why the download folder must be admin-only.** msiexec runs the MSI as SYSTEM. If the verified
file sat anywhere a standard user can write, they could swap it between the SHA-256 check and
msiexec opening it, and have their own MSI installed as SYSTEM. Under SYSTEM the download
folder is the system profile's, which only SYSTEM and administrators can touch, and
`AutoUpdateRun` refuses (exit 1) to install a file outside the running account's
LocalApplicationData.

**Three strikes.** An install that has not landed 30 minutes after launch is a failure
(`FailedVersion`/`FailCount`); after **3** that version is given up on until a newer one is
published — never an hourly reinstall loop. `auto status` shows it; the `msi-<version>.log`
files say why.

**State** — `HKLM\SOFTWARE\DVRTool\Updates` (64-bit view, beside the MSI's `Enabled`):

| Value | Type | Meaning |
| --- | --- | --- |
| `Auto` | DWORD | 1 = on |
| `PendingVersion` | SZ | a verified MSI is staged, waiting for DVRTool to close |
| `InstallingVersion`, `InstallingSinceUtc` | SZ, SZ (ISO-8601) | msiexec was launched |
| `FailedVersion`, `FailCount` | SZ, DWORD | three strikes |
| `LastCheckUtc` | SZ (ISO-8601) | last completed automatic check (readable by `auto status` as any user) |

None is authored by the MSI, so major upgrades keep them; `setup pre-uninstall` (a real
uninstall only) removes them and the task. Reading never throws — unreadable reads as off.

**The GUI.** With `Auto` on, the banner reads "DVRTool X is available and will install by
itself the next time DVRTool is closed" (*Install now* still works for an administrator). On
close, if an update was seen this session or one is pending, the GUI starts the task (COM
`Run`, every failure swallowed). On startup, if an install was launched in the last 10 minutes
and the installed `Version` is still older, the GUI does not open — it shows a console line
("finishing an update") and exits, because a GUI holding our files would make the silent MSI
leave a half-replaced install waiting for a reboot. A GUI-triggered run only installs when the
task's own check is due or something is pending; an update this session saw but SYSTEM has not
yet checked for waits for SYSTEM's next due check (at most 24 h).

**Installer hooks.** `dvrtool setup post-install --auto-update "[AUTOUPDATE]"` (deferred,
SYSTEM, after `WriteRegistryValues` so it sees the new `InstallDir`/`CliExe` and the `UPDATES`
policy; install, upgrade, repair) and `dvrtool setup pre-uninstall` (before
`RemoveRegistryValues`, only when `REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE`). Both always
exit 0 and are `Return="ignore"`.

**Clean-up.** An update leaves its verified installer behind (125–150 MB), and an automatic one
also leaves msiexec's verbose log (about 4 MB) — in a folder nobody opens. `StagedDownloads`
(Core, pure `Spent` + best-effort `Sweep`) deletes every `DVRTool-x.y.z.msi` **no newer than what is
installed** and all but the newest three `msi-x.y.z.log`; the staged update (a newer version) and
anything it does not recognise are never touched. The background run sweeps the SYSTEM account's
folder on every run, but only past the "an install is still in progress" return; the GUI's and the
CLI's update check sweep the person's own folder (the first workstation checked held eight
installers, 1.2 GB). Because the updater ignores `DVRTOOL_PROFILE_DIR`, an installed copy started
against a scratch profile still checks — and sweeps — against the real one.

**What status shows.** `update auto status` and the About window show the registry marks as the
next run will tidy them (`Housekeep` against the running version, not written back): an update that
has landed, or that a newer build installed by hand has overtaken, is not reported as pending. A
task that has never run reports its last run as 1999-11-30; that reads "never".

**Verified and not.** Unit-tested: the task XML, every branch of the run, the housekeeping and
three-strikes arithmetic, the in-use filter, the msiexec line, the log trim, the GUI hold rule.
On a Windows 11 workstation (2026-12-15), unelevated: Task Scheduler's own parser accepts the
generated XML for both principals (`ITaskDefinition.XmlText`, read back as two triggers, PT1H /
PT10M, SYSTEM + service-account logon, IgnoreNew, PT1H limit); `Query`/`Run`/`Delete` of a
missing task behave (null / throws / no-op — the runtime maps 0x80070002 to
`FileNotFoundException`, not `COMException`); and `RegisterTask` reaches the service and is
refused with E_ACCESSDENIED — a standard user cannot register even a current-user task in the
root folder on that build, so the throwaway-task probe (registration from XML, and whether a
child the action starts detached outlives the action) needs an elevated session and has **not**
been run. The MSI builds.

**Run for real on a Windows 11 workstation, 2026-12-15** (test builds stamped 1.3.90, 1.4.90 and
1.4.91 around the released 1.4.0; every elevation a consent prompt):

* `msiexec /i … AUTOUPDATE=1` registered the task: SYSTEM, highest, hourly + 10 minutes after
  boot, and a descriptor in which Authenticated Users hold read+execute (`0x1200a9`) and nothing
  more.
* A standard user (filtered token) started it with `schtasks /run`.
* **The whole run as SYSTEM**: 1.3.90 found the released 1.4.0, downloaded and verified it into the
  SYSTEM profile (a folder only SYSTEM and Administrators can open), launched msiexec `/qn` with
  `MSIFASTINSTALL=1` and exited; msiexec outlived the task's action, removed the old product and
  registered the new one. Trigger to landed: about 15 seconds, no window, no reboot.
* An upgrade given no `AUTOUPDATE` property kept `Auto=1` and re-registered the task;
  `update auto off` removed the task and the marks; a real uninstall removed the task and every
  `Updates` value.
* **The About window's box**, ticked through UI Automation: consent prompt, `Auto=1`, task
  registered.
* A run with DVRTool open and no check due exited 0 as `NotDue` and cleared the installed
  1.4.0 installer from the download folder.

**Still not exercised live:** an update arriving while DVRTool is open (the 60-second wait and the
deferral), the GUI's close trigger, the startup hold, three failures of a real installer, the boot
and hourly triggers firing by themselves, and a declined consent prompt.

## Things worth knowing before touching it

- The manifest is verified **as bytes** and parsed only afterwards; `UpdateManifest.Parse` is
  never handed anything unsigned. Keep it that way.
- `UpdateClient.CheckAsync` never throws (every failure is `UpdateCheck.Failed` with one line)
  and has its own 30 s budget; the 30 min `HttpClient` timeout is for the MSI download.
- The Releases API's asset `size` must agree with the signed manifest's, or the release is
  refused before anything large is downloaded.
- `UpdateInstaller` does **not** elevate. msiexec raises UAC itself for a per-machine upgrade,
  so the operator sees a prompt for the MSI rather than for `cmd.exe`. `cmd.exe` is used as the
  relauncher because it is a system binary and survives our own files being replaced.
- **No System Restore point** (2026-10-05, 1.2.1). Windows Installer asks System Restore for a
  checkpoint before a per-machine install, and that checkpoint is a VSS snapshot of C:. The
  1.1.3 → 1.2.0 auto-update on KIS-SHOP26 deadlocked inside that snapshot: the installer and
  the shadow-copy service went silent at 07:14:20, every click then hung while the mouse and
  untouched windows kept working, and the machine needed a hard power-off. The MSI now
  authors `MSIFASTINSTALL=1` and `UpdateInstaller` passes the same on the command line, so
  neither the updater nor a hand-run `msiexec` ever creates one. Keep both: the property in
  the MSI covers an old client's updater, the argument covers an old MSI.
- A dev build (`bin\Debug`) can exercise everything but the offer: it reports *not an installed
  copy*. To test the full path install an MSI and run from `Program Files`.
- `UpdateClientTests` fake the whole channel through `MockHttpHandler` with a per-test key
  passed as `trustedPublicKey`; the shipped key is exercised only by "a random key's signature
  is refused".
