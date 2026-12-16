**MANDATORY:** Workflows are allowed, but they MUST never use Fable unless asked. Opus should be used for implementing, Sonnet used for big research, and Haiku used for small tasks or local searching. Individual agents do not abide by these restrictions. ALWAYS commit changes, even to main, assuming they build and pass tests. Branches and worktrees should merge to main after commit.

**Positioning:** DVRTool is a GUI-first Windows desktop app (`src/DVRTool.App`, WPF) with a `dvrtool`
CLI (`src/DVRTool.Cli`) as its automation/scripting surface; both front ends ride the shared
`src/DVRTool.Core` engine, so export/remux/overwrite and name-enrichment behavior is identical between them.

**Installer:** `build-installer.ps1` (or `dotnet build installer\DVRTool.Installer.wixproj`)
produces a per-machine WiX MSI carrying both front ends self-contained; it installs to
`Program Files\DVRTool` (`app\` GUI, `cli\` CLI), puts `cli\` on the system PATH, writes the
`HKLM\SOFTWARE\DVRTool` discovery key, and supports `msiexec /qn` with `DESKTOP_SHORTCUT=0`.
It authors `MSIFASTINSTALL=1` and the updater passes the same (2026-10-05, 1.2.1): **no
install ever creates a System Restore point**, because that VSS snapshot deadlocked
KIS-SHOP26 mid-update (every click hung, hard power-off). Keep both halves.
The wixproj is deliberately not in `DVRTool.slnx` — see `docs/installer.md` (UpgradeCode and
component GUIDs are permanent; MSI versions are numeric x.y.z).

**Updates** (2026-09-11, `docs/updates.md`): `src/DVRTool.Core/Updates/`, the GUI banner +
About `?` (`MainWindow.Updates.cs`, `UpdateWindow`), `dvrtool update check | download | install
--yes` and `dvrtool --version`. Releases are GitHub Releases on the public repo (tag `vX.Y.Z` +
MSI + `update.json` + `update.json.sig`), cut by `release.ps1`; **the trust root is the Ed25519
key baked into `UpdateSigning.PublicKeyHex`, not github.com** — the private key is DPAPI-held in
`%USERPROFILE%\.dvrtool-release` on the release machine, never in CI or the repo, and the
manifest is verified as bytes before it is parsed. The MSI stays the only installer (msiexec
`/passive` major upgrade, relaunched via `cmd.exe`, **never elevated by us**); the one product
version is `<Version>` in `Directory.Build.props`, numeric x.y.z, compared as `System.Version`.
A copy outside the installer's `InstallDir` never offers; `msiexec … UPDATES=0` writes
`HKLM\SOFTWARE\DVRTool\Updates\Enabled=0` and that machine shows nothing. Nothing downloads or
installs without a click / `--yes`; a signature rejection is the one failure that is never quiet.
**Automatic updates** (2026-12-15, opt-in per machine, off by default; `docs/updates.md`
§Automatic updates): `dvrtool update auto on|off|status` (elevated), the About window's checkbox
(runs that elevated) or `msiexec … AUTOUPDATE=1` registers the SYSTEM task `DVRTool Automatic
Update` (hourly + boot, COM late binding, SDDL lets Authenticated Users only *run* it) whose
`update auto-run` checks, verifies, waits up to 60 s for nothing to run from `InstallDir`
(`AutoUpdateRunner.ExcludedProcessIds` exempts a service the MSI restarts), then launches
msiexec `/qn` with a verbose log and exits; the decision is the pure `AutoUpdateRun` behind
`IAutoUpdateHost`. State is HKLM `…\Updates` values the MSI does not author (`Auto`, `PendingVersion`,
`InstallingVersion`/`InstallingSinceUtc`, `FailedVersion`/`FailCount`, `LastCheckUtc`), so
upgrades keep it; a version that fails 3 times is given up on until a newer one ships. **The
verified MSI must sit in the running account's LocalApplicationData** (SYSTEM's profile —
admin-only), or a user could swap it before msiexec runs it as SYSTEM; the run refuses
otherwise. The GUI refuses to open for 10 minutes after an install it has not seen land, since
holding our files would leave a silent MSI half-applied until reboot. Hidden installer hooks:
`dvrtool setup post-install|pre-uninstall` (`SetupCommands.cs`, always exit 0).
`StagedDownloads` (Core) deletes installers no newer than what is installed and all but three
msiexec logs — the background run sweeps SYSTEM's folder, the GUI/CLI check sweeps the person's
own (**an installed copy run against a scratch profile still checks and sweeps the real one**) —
and `update auto status` / About show the marks as the next run will tidy them. **Run for real
2026-12-15** (`docs/updates.md` §Automatic updates): `AUTOUPDATE=1`, a standard user starting the
task, the whole SYSTEM run (1.3.90 → the released 1.4.0 in ~15 s, silent, no reboot), the choice
surviving an upgrade, the About box through UI Automation, and the uninstall hook. Not yet: an
update arriving while DVRTool is open, the startup hold, three real failures.
Ed25519 comes from BouncyCastle (the net10.0 BCL has only the ML-DSA composites).

**Site data, the site server and door groups** (2026-12-15, `docs/site-server.md`): door panels
hold fob numbers and nothing else, so people's names, panel and door names and **door groups** live
in one immutable document, `SiteData` (`src/DVRTool.Core/Site/`), behind `ISiteStore` — the local
file (`LocalSiteStore`, `%LOCALAPPDATA%\DVRTool\site-data.json`) or the optional on-site server
(`RemoteSiteStore` → `src/DVRTool.Server`, Kestrel inside `dvrtool.exe server run`, Windows service
`DVRToolSiteServer` as LocalService, HTTPS 47601, self-signed cert **pinned by SHA-256 from the
pairing code**, one bearer key per workstation stored hashed, roles `edit`/`read`, saves are
GET → re-apply the *change* → PUT `If-Match`, 200 revisions kept). **The server never talks to a
door panel and holds no device credential**; every workstation still needs the panels saved on it.
CLI: `dvrtool server install | pair | keys | revoke | status | uninstall | run`, `dvrtool site
status | connect | push | disconnect | export`; both front ends pair through `SitePairing`, which
proves a pairing before saving it. The MSI does not install the service — it stops it for the file
swap (`ServiceControl`, no `Start`), `setup post-install` restarts it, `setup pre-uninstall`
removes it, and the data folder is never deleted. GUI: `MainWindow.Site.cs` owns `_site` /
`ChangeSiteAsync(Func<SiteData,SiteData>)` — **always pass a change, never a document**, because
the lambda is re-applied to the server's fresh copy on a conflict — and when the server is away the
pages run **read-only from the cached copy**, with Apply refused. `DoorGroupPlan` (Core, pure) is
the one arithmetic behind the **Door groups** page (`MainWindow.DoorGroups.cs`): **only people in
at least one group are managed**; for them the groups are the whole truth (other doors are
removed); an unreadable panel gets no write; an ended fob is left alone; a new card copies its
window from the same fob elsewhere. Two traps that are handled in the GUI and must stay handled:
taking somebody out of their **last** group stops managing them and does *not* close their doors
(the page says so and points at Revoke), and **revoking a group member's fob also takes the fob off
their name** (`SiteData.WithFobRevoked`, called by the GUI revoke and by `dvrtool access revoke`),
or the next Apply would hand the doors back. *Apply to panels* is
gated like the fob revoke (fresh read, default-No dialog listing closures first, identity re-check
on the write connection, every card read back), plus `DoorChange.MovedSince`: each card is read
again on the write connection and **a card that changed since the comparison is not written** — a
fob revoked elsewhere while the dialog sat open must not be switched back on. The old Access tab is **Door codes & fobs**, **person-centric since
2026-12-16** (`docs/site-server.md` §7): one line per person (`PersonAccess.Rows` in Core — every
fob *and* keypad door code they carry, the panels hold both as a card number; doors are the union
per panel) plus a line per unnamed fob; double-click / *Add person…* opens `PersonWindow`, whose
Save (`MainWindow.People.cs`) is **`DoorGroupPlan.ForPerson`** — the group Apply narrowed to one
person plus revokes for credentials taken off them — read, default-No question, save site data,
write, read back; nobody else's card is ever in it. The question says **only what changes**
(`DescribePersonChange`; a count line only when a door is revoked) and, on a site that has groups,
**Save with no group ticked** never writes that state: a new person is refused in the window (OK
box + red line, edits kept), and somebody who was in a group gets the delete question with a
reason and Yes/No (`RemovePeopleWindow` `lead`) — both decided in `PersonWindow.OnSave`, so *Take
away all access…* (which calls `SaveAsync` directly) is unaffected. `PersonEdit` carries the new person's id from
window open so a re-applied save stays one person; a new person named like exactly one existing
person asks *same person?* and merges. A credential new to every panel takes the person's other
credentials' end date. **Change…** (or double-click a number) swaps a number in place with no
"turn it off?" question: `PersonEdit.Replaces` (new → old) puts the old one in the turn-off list and
`ForPerson(…, replaces)` gives the new one the old one's dates — doors from the groups for a grouped
person (a group change in the same save is honoured), the old card's exact doors per panel for somebody
in no group, grants before revokes; an ended old number is not renewed. The save question shows one
`old → new` line per panel and counts only doors really gained or lost. *Set name…* is gone (the window replaces it); *Revoke…* is *Turn off a fob or
code…*. **Delete** (right-click *Edit…*/*Delete…*, Delete key, Person window *Delete person…*;
`PersonRemoval` in Core, `RemovePeopleWindow`) revokes every fob of the picked people wherever it
works, then removes them from the site data — **except anyone whose revoke did not take**; only
Confirm proceeds. The page **reads the panels by itself on first open** in a session
(*Loading doors…* in the cells meanwhile); every write re-reads, so *Load fobs* is for outside changes. With no panel ticked the page reads **all saved panels**. The window opens on **Home** (`MainWindow.Home.cs`)
— tiles that only select a tab or open a dialog reachable elsewhere; tab code refers to tabs by
`x:Name`, never by index. Every page opens with a one-line `PageIntro` saying what it is for and
what to press first (the Live one is `LiveIntroText`, hidden with the toolbar in fullscreen); keep
those lines true when a button is renamed. `DVRTOOL_PROFILE_DIR` (`AppProfile`) moves every per-user file under
`<dir>\roaming` / `<dir>\local` for demos and tests (not the updater, not the downloaded SDK) —
**use it for any GUI check, since the real profile connects to customer recorders on selection**.
**Run for real 2026-12-15** (`docs/site-server.md` §9): the service installed and paired from the
Site server window, a pairing code made there and used by a second profile, 401 for a missing or
wrong key, an MSI upgrade over the running service (~10 s unreachable, no reboot, data, keys and
certificate untouched) and an uninstall that removed the service and its firewall rule and kept
the data. `server status | keys | pair` need an administrator prompt and say so.
**Not exercised live: Apply and Suggest against a real panel, and a second physical computer
across the LAN.** `dvrtool access import-groups` (`IvmsGroupImport`, 2026-12-16) copies the
iVMS policy's groups in, admitting only members whose fob is live on a panel today (the policy keeps
leavers). One site per profile: a technician PC pools
every saved panel into one local file.

**Device ports:** The three ports an NVR record carries are per-vendor, not universal — the
vendor SDK port is 8000 on Hikvision and **37777** on Dahua (`VendorPorts.Sdk` in
`DVRTool.Core`, honoured by the GUI Add-NVR dialog, `dvrtool --sdk-port` and `dvrtool test`).
Read `docs/device-ports.md` before adding or changing a port field: it records why Dahua's UDP
port is deliberately absent, and which of the three ports each feature actually needs.
**Hikvision's Enhanced SDK Service** (the SDK protocol inside TLS, 8443) is a flag on the SDK
port, not a fourth port (2026-12-07, §3): `SdkTls` on `NvrConnection` / `AccessPanelConnection` /
`SavedDevice` / each `DeviceEndpoint`, `--sdk-tls`, a box beside the SDK port in Add device, and
one shared `HcNetSdk.Login` (`NET_DVR_Login_V40`, `byHttps = 1`, private mode — never adaptive).
Never infer it from the port number or from `UseTls`. **A TLS login does not put the video in
TLS**: with the recorder's `streamOverTls` off (the default) the media connection still goes to
the plain port, so a site forwarding only 8443 logs in and then cannot start video; with it on
(the lab recorder since 2026-12-07) login and video both ride 8443, verified live. The
certificate is not verified, and no panel has been tested (their 8443 is closed). Note the recorder's SDK port is **load-bearing on Hikvision**
(live video, below) and pure recon on Dahua; the Access tab's port is a third field again,
for separate hardware.

**SDK live video:** Hikvision live view does not need RTSP. `NET_DVR_RealPlay_V40` with
`dwLinkMode = 0` brings the media back over the same SDK-port session the login authenticated
on, which across our fleet is the difference between live view working at 3 sites and at 14
(`src/DVRTool.Vendors.HikvisionSdk` — `HikvisionSdkSession`, the GUI Live tab's transport
dropdown, and `dvrtool live`). **The Live tab opens every device on Auto** (2026-12-07,
`LiveRoutePlan` in Core, `PlayAutoAsync` in `MainWindow.Live.cs`): SDK first, RTSP second, the
ports TCP-probed on device selection so a closed one goes to the back, the route that last
worked tried first, and a failed route handing over to the next — except a wrong-device answer,
which stops Auto. SDK is a candidate only for Hikvision on a machine where
`SdkRuntime.IsInstalled` finds a valid 64-bit SDK (`SdkLocator`: iVMS-4200 / HikCentral, or a copy
DVRTool fetched — never in our MSI; **`dvrtool sdk install` / the Live tab's "Get SDK…" download
Hikvision's package only when no valid copy exists**, verified against a SHA-256 pinned in
`SdkPackage.Current` because the DLLs are unsigned; read `docs/hikvision-sdk-install.md`). Grid and
fisheye use Auto's first route without falling over. The HTTP alternative was probed on all 17 recorders and
answered 403 on every one, so do not design around `httpPreview`. Read
`docs/hikvision-sdk-live.md` before touching it — notably: an NVR's **display channel 1 is
device channel 33** and getting it wrong shows no error at all (`SdkChannelMap` reads the
mapping off the login response); the data callback runs on an SDK thread that must never be
blocked, so `SdkMediaStream` drops the oldest bytes rather than applying back-pressure; and
the SDK login is verified against the **web port's** identity pin, which works because the
SDK reports the same serial as ISAPI — *not* always byte-identically (M-series firmware drops
a hyphen), which is why serial comparison strips hyphens. **Every live media gets
`:avcodec-threads=1`** (`MainWindow.AddLiveDecodeOptions`): Hikvision stamps frames with zero
clock lead and LibVLC's frame-threading latency then drops every frame after the first — the
"first frame only" symptom is LibVLC, never the SDK. The Live tab's **Grid** mode
(`MainWindow.LiveGrid.cs`, `LiveGridLayout` in Core) runs one SDK login with a preview per tile,
paged at 16 because independent LibVLC players hit a measured CPU cliff at 21 (a 2×2 / 3×3 /
4×4 picker beside the toggle, snapped to the recorder's fit on every selection, never above 16);
tiles come from the ISAPI channel list, not the SDK channel count. Maximizing a tile keeps its sub stream up
full-size until the main stream has a **displayed picture** (`Media.Statistics` polled; the
hidden big view is `Visibility.Hidden`, never Collapsed, so its window handle exists) and only
then swaps — never a black pane while the main stream warms up. The **footer stats** (codec,
size, fps, bitrate for the selected/maximized camera; `MainWindow.LiveStats.cs`, pure math in
`LiveStats` in Core) are deltas of LibVLC's per-media counters, never its `InputBitrate` — and
VLC 3's `DecodedVideo` counts **twice per frame** (once per packet in, once per picture out),
`DisplayedPictures` counts 80 ms refresh re-renders, and the whole block is a 250 ms snapshot,
so fps is the decoded delta halved over a four-second `LiveStatsWindow`, never a one-second
delta and never the displayed counter; it reads "11/12 fps", measured over the configured rate
the encoder declares in the track header. **Fullscreen and wheel zoom** (2026-09-09,
`MainWindow.LiveFullScreen.cs` / `MainWindow.LiveZoom.cs`, math in `LiveZoom` in Core, docs
`docs/hikvision-sdk-live.md` §8): F11/Esc hides the chrome in place and **never reparents the
video** — a `VideoView` is a hosted child window and moving it destroys the handle LibVLC
renders into — so the tab strip goes away by giving each `TabItem` an empty `ControlTemplate`
(collapsing the items blanks the whole tab, and restoring is `ClearValue`, never
`Template = null`). The zoom is a crop on the decoded picture, and **VLC's documented
`WxH+X+Y` crop form is broken in LibVLC 3.0.21** — it is applied as the four-sided border
form, so a real zoom computes a negative visible size and paints the pane **black**;
`LiveZoom.CropGeometry` therefore emits `left+top+right+bottom` (probed against the shipped
LibVLC; the vout's own `CROPPED … vsz` line is the evidence). One camera is zoomed at a time
and any change of stream drops it, because the crop belongs to the player rather than the
media; the picture size is captured up front because `MediaPlayer.Size` reports the
*cropped* size once a crop is on. The crop window takes the **pane's** shape, not the picture's
(`LiveZoom.VisibleSpan`, 2026-09-10), so a zoom fills the letterbox bars in with picture rather
than magnifying them; a fitted pane is letterboxed as before, the bars close continuously as the
factor comes up, and the crop now depends on the pane, so a resize re-applies it.
**1:1 and Playback zoom** (2026-09-10): the same crop with the
factor solved by `LiveZoom.OneToOne` (DPI-aware, one picture pixel per screen pixel; keeps the
centre); a toggle on both the Live and Playback toolbars that re-solves on pane resize, is
**softly** cancelled by the wheel (button un-presses, picture stays), pends until the first
picture, and cannot shrink. The Playback pane has its own overlay and its own `PaneZoom` state,
dropped on a channel/device/stream change and kept across Stop.

**Device identity:** A successful login proves the credentials, not the hardware. Sites put
several systems behind one address on different forwarded ports, and one shared account logs
into any of them — so DVRTool pins each device's **serial** per `host:port`
(trust-on-first-use, `identities.json`, sibling of the cert pins) and refuses to act when a
different serial answers. `DeviceIdentity.cs` / `DeviceIdentityGuard.cs` in `DVRTool.Core`;
saved GUI devices also carry `ExpectedSerial`; panels are verified before reads and before
both legs of a `grant`/`revoke`; `FleetAudit` catches two records on one address and one
recorder saved twice. Read `docs/device-identity.md` before touching any of it — notably:
a blank serial is *unverifiable*, never a match; `AccessCard.PanelHost` is the
**port-qualified** label, so panel addresses are `ip[:port]` throughout; and
`DeviceIdentityException` is deliberately not an `NvrException`, so per-device "carry on with
the rest" handlers do not swallow it.

**On-site addresses** (2026-12-02, `DeviceEndpoints.cs` in Core): a saved recorder may carry
`AlternateEndpoints` — its own host **and ports** (a LAN rarely shares the WAN forward's
numbers) — for sites with no hairpin NAT. `SavedDevice.ToConnection()` routes through
`EndpointResolver.Shared`: alternates are TCP-probed in order (900 ms, the primary is never
probed — it is the last resort, and from inside a no-hairpin site it hangs or hits the
router), the first that accepts wins, and the choice (including "none answered") is cached
until `NetworkChange` fires or 10 minutes pass. The GUI resolves **async on device selection**
so the sync `ToConnection()` calls behind every tab are cache hits, never a UI-thread wait on a
dead private IP. Safety rests on the identity guard: `DeviceIdentityGuard.Check` calls
`Demote(address)` on **every** mismatch, so a 192.168.1.x that is another customer's box is
skipped until the network changes, and the main window falls over to the primary once instead
of showing the wrong-device dialog. Everything keyed per system — `Address`, identity
binding, channel pins (`MainWindow.CameraSettings` now reads pins by `device.Address`, not by
the connection), `FleetAudit` — stays on the **primary** address. **Panels ignore
alternates**: a panel's address label keys its roster, the policy and every card. Test
connection probes every route in its own block and refuses to bind when two routes report
different serials. An unbound record that first connects via the on-site route binds to what
answered there, exactly as if that IP were its primary. Verified live on the lab recorder:
dead primary + LAN alternate → "via on-site" in 289 ms; dead alternate → primary in ~1 s. Not
exercised live: the wrong-device fallback (needs a second recorder on one shared account).

**User accounts** (2026-09-17, `docs/user-management.md`): the recorders' own login accounts —
the GUI **Users** tab in DVR/NVR mode and `dvrtool users list | add`. Reads are Hikvision and
Dahua; **writes are Hikvision only and add-only**, because creating an account cannot lock
anyone out of a customer recorder and delete/password/level all can. `IUserAdminClient` is a
sibling of `IUserManagementClient` (the `IDeviceConfigWriter` split, for the same reason), and
both front ends ask before offering the button. `UserAddPlan` (Core, pure) is the one piece of
arithmetic both the `--force` prompt and the GUI's default-to-No dialog describe the write from:
a recorder that already holds the name goes to `AlreadyPresent` **with the level it holds** and
is never written — add-only quietly becoming modify is what would hand somebody rights nobody
chose to give them. The password is prompted once per run, applied to every recorder so the
accounts genuinely match, and **never stored** — there is deliberately no `--password` flag.
Read the doc before touching it — notably: the create sends **`<id>0</id>`** as a placeholder
because the device assigns the id; a refused password arrives as **HTTP 200** with a non-1
`statusCode` and `subStatusCode=riskPassword`, so a create that checks only the HTTP status
reports success for an account that was never made (`DescribeRejection` carries the device's
words through verbatim); `/ISAPI/Security/UserPermission/<id>` is deliberately **not** written,
since `userLevel` carries the default permission set and a guessed permission document is the
difference between an account that works and one that silently opens nothing; and there is **no
undo in DVRTool** — an account is removed on the recorder's own web UI, so canaries belong on
the lab recorder. One GUI trap: `ShowFleetMatrix` sets its own summary status, so a status set
before re-rendering the grid is overwritten — render first, then speak. **No real create has
been fired yet**; everything else is verified live on Site A's pair (2026-09-17).

**Access control:** Hikvision/OEM door panels are surfaced primarily in the GUI **Door codes &
fobs** tab (the "Access tab" until 2026-12-15; `src/DVRTool.App`, `MainWindow.Access.cs`) for viewing
rosters and naming cardholders; the
`access` CLI command group provides the same reads **plus** the gated writes (`grant`/`revoke`) for
automation. The tab's per-number write is **Turn off a fob or code…** (the *Revoke…* of 2026-09-15, `CardRevokePlan` in Core): re-read the
fleet, confirm against a dialog that names every panel and door and defaults to No, write, read each
fob back. A bare `grant` stays CLI-only, since the door/right-plan pairing is the trap that silently
makes a card that opens nothing; the GUI's grants come only from door groups — **Door groups → Apply
to panels** (2026-12-15) or a Person-window Save (2026-12-16, above) — which write through the same canaried `UpsertCardAsync`. Panels are saveable devices since 2026-08-26 (`SavedDevice.Kind = "panel"` — SDK port
only, own credentials, serial-bound on first roster read); the Access tab reads saved panels plus
ad-hoc typed addresses, and the GUI **Users tab** has two modes — DVR/NVR login accounts and
Access-control cardholders — each a read-only matrix (row per user/fob, column per selected
device, `FleetMatrix.cs` in Core) where an unreadable device shows "?" and is excluded from row
status, never read as "missing". Both go through `src/DVRTool.Vendors.HikvisionAccess`, which rides the shared
HCNetSDK P/Invoke surface in `src/DVRTool.Vendors.HikvisionSdk` (SDK port, 8000 by default). Reads and writes are both live-verified against Site A's
three OCB panels (writes via an approved canary round trip on a throwaway fob, rolled back
clean; the GUI tab's only write is the revoke, fired live from 1.1.3 on a customer fleet
2026-09-15).
Read `docs/hikvision-access-control-findings.md` before touching it — notably: these panels store **no
cardholder names**, and `dwModifyParamType` plus the door/right-plan pairing are the two traps that
silently produce a card that never opens a door.

**Name enrichment:** Because the panels hold no names, cardholder names are imported **one-way** from
iVMS/NVMS, or typed (the Person window). The import surface is the Door codes & fobs tab's "Bring names
over from iVMS-4200" expander (Import CSV / Import from iVMS database / Cache key / Clear map); the `access identity` verbs are the CLI/automation
equivalent (`src/DVRTool.Vendors.HikvisionIvms`): `--import-csv` (the supported plaintext Person export —
complete path), `--import-ivms` (reads the live SQLCipher DB and decodes each `Card.CardNo` directly to
its fob via `IvmsCardCipher`, falling back to the unique-expiry join only for the rare card that does not
decode — near-complete), `--capture-key`/`--where`/`--clear`. Names land in the **site data** (both
front ends, via `SiteNames` / `ChangeSiteAsync`; `identity-map.json` is now only a mirror of it) and are
applied automatically to the roster/find/export views in both front ends. The per-install SQLCipher key is
supplied by the operator at runtime (flag / `IVMS_DB_KEY` / cached key file) — **never hardcoded**; no key
capture (debugger) or write-back into iVMS is implemented. Read `docs/ivms-integration-findings.md` before
touching it.

**Access provisioning:** DVRTool is the authority for Site A add/remove-user; iVMS is out of the
runtime flow (`docs/hikvision-access-provisioning-handoff.md`). `AccessPolicy` (`DVRTool.Core`) loads the
iVMS-pulled `access-control-policy.json` (kept under gitignored `artifacts/`, never committed) and
`ResolveGrants` unions a person's groups into per-panel door sets; `AccessProvisioner` plans onboards
(physical fob in, bounded validity window, plan-1/24x7 with a warning for any non-24/7 group) and offboards
(name→fob via the identity map, revoke on every panel); `AccessReconciler` is the read-only drift report.
CLI: `access reconcile | onboard | offboard`, `--dry-run` default and `--force` required for any write. **No
live write has been fired** — the `.223`/ocb2 canary is gated on operator go-ahead (handoff §10).

**Fisheye dewarp:** two renderers, and **hardware is the default** — an operator at a
workstation is the ordinary case and headless/RDP is the exception. `DewarpBackendPolicy`
(`FisheyeBackend.cs` in Core) picks; every rule that declines hardware is about whether the pane
can be **presented** (remote session, software compositing, a WARP adapter), not about speed, so
an explicit GPU preference overrides all of them. The accelerated path
(`src/DVRTool.Render.D3D11`, Vortice + a runtime-compiled `Dewarp.hlsl`) has **no
`DewarpMap`**: the projection is evaluated per pixel from 176 bytes of constants, the mip level is
chosen per pixel, and the draw measures **0.02–0.04 ms** — the entire per-frame cost is the 9.8 MB
plane upload, which is why `Upload` is split from `RenderPane` (sixteen panes of one fisheye: 0.62
ms with one upload, 7.1 ms with sixteen). The GUI surface is `DewarpSurface` (`src/DVRTool.App`),
a DXGI swap chain on a hosted child window — so it paints **over** WPF content, like `VideoView` —
that falls back to `CpuDewarpRenderer` live on a device loss. Read
`docs/fisheye-dewarp-acceleration.md` before touching any of it — notably: the HLSL and
`DewarpShaderConstants` are twins that must be edited together (the tests hold the C#
transcription against `DewarpGeometry`, so the HLSL is a transcription of something proven);
`LensProjection`'s **enum ordinals are load-bearing** because the shader switches on them; an
integer source coordinate is a pixel *centre*; a wide rectilinear pane minifies hardest in the
**middle**, not the corners; and `Bilinear = false` does **not** disable mipmapping. The GUI
surface is the Live tab's **◎ Fisheye toggle** (`MainWindow.Dewarp.cs`, its own tab until
2026-09-09): dewarping is a way of looking at a live camera, not a place to go, so it takes over
whichever *single* camera is on screen — the single view, or a maximized grid camera — and
inherits device/channel/stream/transport from the Live toolbar. It is **disabled on a grid page**
because a dewarp wants the full-resolution picture and a page is sixteen sub streams; over a
maximized camera it **borrows the grid's SDK login** (a stream slot, not a session). Toggling
**restarts the picture** — `VideoView` rendering and `vmem` callbacks are different decoders and
one media cannot feed both — and anything that takes that camera off screen (leaving the grid,
Esc, another device) ends the mode, while another *channel* only stops the stream. It feeds from
`VlcFrameSource` — LibVLC 3's video callbacks
(`vmem`) into `DewarpFrameRing` (Core: three pinned I420 slots, newest frame wins, the presented
frame stays valid until the next so a drag redraws with no upload) — and was **verified live on
2026-09-03 on Site C channel 21 (2560×2560 H.265 over SDK 8000): 30 fps decoded, 30 shown, 0
skipped on the GPU, and 30/30 on the CPU renderer too**; the plane upload is ~5 % of a frame
period, not a blocker, and the next performance step is hardware decode (a frame-source change),
never DX12/Vulkan. `vmem` is strictly sequential (lock → copy → unlock → display, one buffer at a
time), which is why three slots suffice; never throw out of a callback. Mouse input reaches the
pane from the swap chain's **child window** (`SwapChainHost.WndProc` answers `HTCLIENT` and
translates the WM_ messages into pane-pixel events; WPF never sees them). Drag is `DewarpDrag`
(Core), a **damped least-squares re-aim**: on a ceiling mount the roll rule pins the nadir to the
pane's vertical centre line, so the exact-centre grab has no sideways solution and plain Newton
flung it; pitch 0 is a **fold** (negative pitch = opposite yaw = a different picture), so it is a
boundary, never a point to difference across. The **Test pattern** button (`FisheyeTestPattern`)
shows a tiled floor through the calibration with no camera. Still missing: per-device calibration
persistence, circle detection, Quad in the GUI, hardware decode.

**Camera settings** (2026-09-17, `docs/hikvision-camera-settings.md`): the per-camera encoder —
resolution, frame rate, codec, CBR/VBR, max bitrate, I-frame interval, audio and the channel's
name — in the GUI **Camera** tab (`MainWindow.CameraSettings.cs`) and `dvrtool camera show |
options | probe | set`. **Hikvision only**; `ICameraSettingsClient`/`ICameraSettingsWriter`
(`CameraSettings.cs` in Core) are a sibling of `IStorageClient` and `IDeviceConfigClient`, not an
extension of either — the three answer "what will this camera write to disk", "what is this
recorder set to" and "what is this camera configured to do". What makes it safe is that
`/ISAPI/Streaming/channels/{track}/capabilities` **self-describes its legal values** (`opt=` on
resolution/rate/quality, `min`/`max` on bitrate and `GovLength`), so both front ends offer what
the camera declares and **a value it never declared is refused, naming the camera's own list,
never clamped** — a camera accepts an unsupported resolution and silently ignores it. Read the
doc before touching it — notably: `maxFrameRate` 0 is **"Full Frame Rate", a choice the firmware
re-resolves per resolution**, so it is its own request field and writing today's resolved number
would pin a camera set to follow; resolutions arrive as **two parallel `opt=` lists** zipped
positionally; the default attribute is spelled **`def=` and `default=` in the same document**
(as in `adminAccesses/capabilities`); bitrate bounds **differ per track** (main 32–16384, sub
32–2048 on the lab recorder); a camera with no audio input carries **no `<Audio>` element at
all**, so "—" there is "nothing to configure", not a failed read; and a channel's **name is not
in the streaming document** — it is in the IP-camera list or the video-input list, found by
reading, because a rename aimed at the wrong one is accepted and does nothing. `GetEncodingAsync`
keeps **every** track while `GetMainStreamsAsync`'s `x01` filter stays exactly where it is, since
sub-stream bitrates in a retention total would flatter every estimate. **`SetMaxBitrateAsync` now
forwards to `SetEncodingAsync`** rather than PUTting the same document with its own inline logic
and no re-read guard — two writers to one document with different safety levels is how one of
them quietly loses what the other has. `CameraSettingsPlan` (Core, pure) is the one piece of
arithmetic the CLI dry run and the GUI dialog both describe the write from, and it honours the
retention planner's **channel pins** — a pin bites on a bitrate change and nothing else.
Live-verified 2026-09-17 on the lab recorder: reads, the enumerations, a refused resolution, a
CLI canary (ch4 GovLength 50→40→50) and **the GUI Apply fired live** (50→45, read back, confirmed
from the CLI, restored). Not yet fired: resolution/codec/quality changes, any rename, any
customer recorder, or an M-series or DVR/hybrid chassis (where the analog name path is
unexercised).

**Storage / retention:** the GUI Storage tab (`MainWindow.Storage.cs`) and `dvrtool storage
disks | retention | schedule | plan | set | pin` cover disk inventory, per-camera
oldest-footage/days-held, the worst-case retention estimate, and the "we need X days" bitrate
planner with its pinned cameras — Hikvision and Dahua,
via `IStorageClient` (`Storage.cs` in Core, `HikvisionClient.Storage.cs`,
`DahuaClient.Storage.cs`; the estimator math is pure and in Core). Read
`docs/hikvision-storage.md` before touching any of it — notably: capacity is
decimal MB and **free space is permanently 0** on a healthy recorder (retention = capacity ÷
max bitrates, never free space); `status=notexist` disk rows are ghosts of removed drives, and
the capabilities hddList `size` is a firmware ceiling, not the chassis bay count; recording
search returns oldest-first, which is what makes per-camera oldest one cheap POST. One
firmware (Site E, DS-7716NI-I4/16P V4.61.030) rejects the everything-window search
with a nonsense 500 every time and fails wide windows intermittently, so on a non-401 failure
`FindOldestRecordingAsync` walks the playback calendar (`dailyDistribution`, per month)
to the earliest recorded day and searches only that day. Writes
(`plan --force`, `set --force`, the GUI Apply button — the deliberate exception to
"GUI writes stay in the CLI", since a bitrate change is reversible from the same tab) do a
full-document PUT, then read back and report what the device kept. Estimates are worst-case on
purpose (validated on Site C: estimated 16.5 days, held 24.1). **Recording mode** (2026-09-02):
`CameraStream.Schedule` (`RecordingSchedule` in Core — spans per weekday with a vendor label and
`RecordingTrigger` flags; `Summary`, `IsEventOnly`, `DescribeNow`, `DescribeWeek`) is the
Storage tab's **Recording** column (tooltip: the week), `retention`'s RECORDING column and
`dvrtool storage schedule`. Hikvision reads it from `GET /ISAPI/ContentMgmt/record/tracks` — a
whole day is written `Monday 00:00 → Tuesday 00:00`, the on/off switch is `enableSchedule` in
the vendor extension and **never the track's `Enable`** (false everywhere); Dahua from
`configManager.cgi?action=getConfig&name=Record` — `TimeSection[day 0–6 Sun–Sat, row 7 =
holiday][n]="mask hh:mm:ss-hh:mm:ss"`, bits 1 regular / 2 motion / 4 alarm / 8 card / 16 Intel /
32 MD&Alarm (inferred from Site B's 39) / 64 POS, `RecordMode` 1 = "Continuous (manual)";
Nx from the schedule cells (`always` / `metadataOnly` / `metadataAndLowQuality` + `metadataTypes`,
`dayOfWeek` 1 = Monday). A camera whose schedule is off or empty leaves the retention total;
`IsEventOnly` cameras earn the "will hold more than the estimate says" caveat in both front ends
(Site E: 13 of 14 on motion; Site D: 48 of 64). **Notation** (2026-09-03, one scheme for
every vendor, legend in `RecordingSchedule.Notation`): `|` joins triggers sharing one span, `+`
joins modes splitting the week, and **`*` marks a mode that does not run the whole week** — so
`Continuous` is 24/7, `Continuous*` has a gap, and `Continuous* + Motion*` is a mix (a mark, not
words, because "Continuous + Motion" is itself a plausible mode name). Starring is **per mode
off the union** of its spans, so overlapping vendor entries cannot inflate past 168 h; every
mode in a mix is therefore starred, which makes "hours when *nothing* records" a separate
question (`HasDeadTime`/`DeadTime`, reported by both front ends). The hours moved to
`HoursText` (GUI Recording tooltip, a line per camera in `storage schedule`); Nx's combined
cell is **"Motion & low-res always"** because a mode name may not carry a `+`. **Pinned
cameras** (2026-09-03, live on the lab recorder): `ChannelPinStore` (`ChannelPins.cs`,
`%APPDATA%\DVRTool\channel-pins.json`, keyed `host:port` like the cert/identity pins) holds the
cameras the planner may not decide for — Pin/Unpin/Clear in the Storage tab, `storage pin` in
the CLI (`plan --ignore-pins` refuses `--force`; `set --pin` moves a pin). A pin names a rate or
says "keep current" (resolved at plan time); pinned rates come off the budget **before** the
split, like Nx secondary streams. A pin records the camera's **name** and the device's
**serial**, and a channel that now answers to a different name (Nx channel numbers are
positional) or a different serial is **reported, not applied**. `BitratePlan.MissReason` blames
the pins before "camera minimums", and an unreadable/corrupt pin file or a failed save is
**loud** — planning refuses rather than treating "no pins" as a fact.

**Dahua storage** (`docs/dahua-storage.md`, verified 2026-09-02 on Site B, a
DH-NVR608H-128-4KS3/I): disks come from `storageDevice.cgi?action=getDeviceAllInfo` as
**float byte counts** summed over `list.info[N].Detail[M]` partitions, with no model/serial/
health over CGI; streams from the 0-based `Encode[ch].MainFormat[t]` table, which lists only
bound channels, and the reported max bitrate is the **highest of General/Motion/Alarm** (`t`
0/1/2) — the write sets all three in one `setConfig`; `RecordMode[ch].Mode=2` marks a channel
as not recording; `encode.cgi?action=getConfigCaps` **ignores its channel parameter** and
returns `caps[N]` for every channel (`BitRateOptions=min,max` kbps). **`mediaFileFind`'s
`condition.Channel` is 1-based** (0 → 400 Bad Request) while `items[].Channel` is 0-based —
this was a live bug in the Dahua search/download path until 2026-09-02; 400 from `findFile`
means "no recordings / no camera", and results are oldest-first so the everything window with
`count=1` is the oldest recording. A 403 `Authority:check failure.` is a per-config permission
denial, not the lockout (that is 403 JSON with `RmLock`). The Dahua bitrate **write has not
been fired live**; Site B2's saved credentials are rejected (401) and it has not been read.

**Nx Witness / DW Spectrum storage** (`src/DVRTool.Vendors.NxWitness`, `docs/nx-witness-storage.md`,
2026-09-02; `Vendor.NxWitness`, `--vendor nx`, "DW Spectrum / Nx Witness" in the Add-NVR dialog):
a software recorder whose REST API (bearer-token sessions from `POST /rest/v3/login/sessions`),
plain HTTP and RTSP all share **port 7001** over a self-signed cert — so the record's web and RTSP
ports are the same number, TLS defaults on, and there is **no SDK port** (`VendorPorts.HasSdkPort`
false, `SdkPort` 0; the dialog hides the row and `dvrtool test` probes two ports). The identity pin
is the server GUID from the anonymous `/api/moduleInformation`, but the login still runs first so a
wrong password is reported as one. Nx has **no channel numbers**: the client numbers the camera list
sorted by name, keeps that list per instance, refuses a write when the list changed between the
read and the write (the GUI reads and writes on different clients), and its URL builders throw
until some call has read the list (`ConnectivityProbe.StartAll` tolerates that; the CLI's URL
commands read channels first). "Disks" are storage volumes: capacity = size − `spaceLimitB`
reserve, and backup / not-used-for-writing volumes are listed but excluded via
`HddInfo.RecordsFootage`. A camera's "max bitrate" is its **busiest schedule cell** — the preset
`bitrateKbps`, or Nx's own quality formula `(0.1+0.9·q/4)·0.009·(w·h)^0.7·fps·codec` (`NxBitrate`) —
and **Nx archives the secondary stream too** unless `dontRecordSecondaryStream`, so
`CameraStream.SecondaryRecordedKbps` / `RecordedBitrateKbps` and `PlanCamera.FixedKbps` (Core) carry
it into every total and the planner spends it before splitting. The write PATCHes every recording
cell to `preset` + the bitrate and **refuses up front** when the site's `cameraSettingsOptimization`
is off or the camera keeps its own profile (`options.isControlEnabled` false), because Nx would then
store the number and never send it to the camera. Times are UTC ms rendered in the operator's zone.
**Verified live 2026-09-02 on Site D** for every read: `mediaStreams` is a bare
array with an `encoderIndex` −1 transcoding pseudo-stream to skip; the "don't record" switches live in
the string-typed `parameters` bag (absent = false); `parameters.space` carries a volume's size;
`schedule.maxArchiveDays` is negative when disabled and becomes `CameraStream.ArchiveCapDays` when
positive; footage `limit=1` answers `[]` so oldest footage is a coarse pass then an exact pass before
it. **The PATCH has not been fired.** The site forwards nothing, so it is reached through the **DW Cloud
relay** (`NxCloudRelay`, `docs/nx-witness-storage.md` §relay): host `<cloudSystemId>.relay.vmsproxy.com`,
HTTPS 443, a 307 to a regional node that `NxRelayHandler` follows once keeping the Authorization
header, chain validation instead of the cert pin (Let's Encrypt wildcard, rotates), the same local
login, **no RTSP** (`GetLiveUri`/`GetPlaybackUri` throw `NotSupportedException` with a message the
front ends show; the dialog and `dvrtool test` skip the RTSP row).

**Which tracks reach the disk** (2026-09-08, `IRecordingOptionsClient` in Core
`RecordingOptions.cs`, `NxWitnessClient.RecordingOptions.cs`, `dvrtool recording show | set`;
Nx only — the appliance vendors' sub-stream is never archived): the per-camera "record the
secondary stream" and audio switches. **Audio is TWO independent switches**:
`options.isAudioEnabled` (General tab "Enable audio" — whether audio is pulled at all, off
unless somebody turned it on) and `parameters.dontRecordAudio` (Expert tab "Do not record
audio" — a *property*, absent by default, and the **durable** one: it keeps audio off the disk
even if capture is later enabled). `AudioReachesDisk` is the conjunction. Capability is
separate and *numeric*, `parameters.isAudioSupported` (1/0), which
`forcedIsAudioSupported` overrides. **On this API "the key is absent" never means "the setting
does not exist"** — every property-bag switch is absent until set, so the audio bar was invisible
in a read of all 64 and was found only by ticking the box in the DW client and diffing the
device document (filter out `bitrateInfos`, `storageInfo`, `deviceAgentManifests`,
`availableProfiles`, `status` — they churn every read, and the diff shows *other people's*
edits too).
`dontRecordSecondaryStream` is a **property, absent on every default camera**, so the write
tries the `parameters` bag (the strings "1"/"0", as the DW client writes them) then `options`
(bool), verifies by read-back,
remembers which bag stuck, and reports **rejected** rather than success if neither did. It is
**not** `isDualStreamingDisabled`: 63 of 64 Site D cameras run
`parameters.motionStream = "secondary"`, so disabling dual streaming would take motion
detection with it — "don't record" keeps the stream pulled and analysed and only off the disk.
The load-bearing rule: a camera on `metadataAndLowQuality` ("Motion & low-res always") records
the **secondary continuously**, so turning it off makes that camera motion-only and empties the
quiet hours — `recording set --secondary off` holds those back unless
`--include-lowres-always`. Fired live on Site D 2026-09-08: **28 changed, 0 failed, 36 held back** —
`parameters` is the bag that takes the property on 6.1.1.42624 (verified by a raw read
independent of the client), worth ~64 GB/day and 28 fewer concurrent archive files on an
IOPS-saturated array. Then `--record-audio off --all`: **63 changed, 0 failed**, giving
`dontRecordAudio` on all 64 (the 64th was the operator's own console tick). Schedules there
move under you: seven cameras changed mode during an 18-minute window
that day, edited from a remote client — re-read modes immediately before any batch.

**Device config / the clock audit** (2026-09-09, `docs/device-config.md`, specced in
`docs/device-config-spec.md` off the observed endpoint set in `docs/device-config-discovery.md`):
the GUI **Config** tab and `dvrtool config show | clock | audit | set` read a recorder's own
settings — clock, time source, service ports, LAN address, device name — for all three vendors
(`IDeviceConfigClient` / `IDeviceConfigWriter` in `DeviceConfig.cs`; `ConfigAudit.cs` holds the
pure audit plus the `ClockSweep` both front ends use). **The product is the fleet clock audit**:
footage search, `TimelineWindow`/`PlaybackClock` and `ExportNaming` all run on NVR-local wall
clock, and the first sweep of the saved fleet (21 recorders, 0 failures) found four wrong clocks —
one Dahua an hour out with NTP syncing and `DSTEnable=false`, one 35 min out with NTP off, two
Hikvision with no time source or minutes of drift. **Drift is a difference of wall-clock digits,
never of instants**: Hikvision reports `localTime` as `-05:00` while standing in `-04:00`, so
`ParseIsapiTime`'s "keep the wall clock" is now load-bearing and must not be "fixed"; a
genuinely-other-zone recorder is handled by `SavedDevice.ExpectedOffsetMinutes` (Add/Edit device →
Clock offset), never by inference. `ClockDrift.Measure` takes both ends of the round trip so the
error bar is real. **Out of scope is not a failed read**: `ConfigScope.ClockOnly` (Nx — a
distributed clock master by GUID, not an NTP client; zone and address belong to Windows) renders
`n/a` + the reason while a failed read renders `?`, and `TimeSourceStatus.NtpEnabled` is null
there rather than false. Hikvision's ports are one document (`/ISAPI/Security/adminAccesses`,
`DEV_MANAGE` = the SDK port, and the default attribute is spelled **`def=` and `default=` in the
same capabilities document**); `time/localTime` is a **plain-text scalar**; network ranges exist
only at the interfaces **list** level. Dahua answers **only RTSP**'s port — every other name
returns a 403 `Authority:check failure.` indistinguishable from a real denial, so **config names
are never guessed at runtime** — declares no ranges (`ServicePortRange.Fallback`, labelled as
ours), keeps the zone in `NTP` not `Locales`, and reports 65535 Mbps for an unconfigured bond.
Writes are **read-modify-write, enforced**: refuse without a prior read, re-read and refuse if the
document moved underneath, then read back and report what the recorder kept (the M-series NTP
document's `portType`/`customPortNo` are why). `--sync-now` is refused on a recorder that syncs
from NTP, and a Dahua `--timezone` given as text is refused because its zone is an index — there
is no IANA mapping on either vendor. **Tier 3 (LAN address and service-port writes) is
deliberately unbuilt** — spec §7 — since a network write cannot be verified on the socket that
issued it. Fired live: the Hikvision NTP-interval write on the lab recorder (30 → read back →
back to 60). Not yet fired: any Dahua write, the Hikvision zone/name/sync-now writes, and the GUI
Apply button. **Restart** (2026-10-22, `IDeviceRebooter` / `RebootWatch` in `DeviceReboot.cs`;
Config tab "Restart recorder…", `dvrtool config reboot --force`): Hikvision only, `PUT
/ISAPI/System/reboot`, verified by watching the recorder go down *then* come back (it keeps
answering for seconds after acknowledging). It is the only PoE power cycle the API has — the
NVR's PoE document has no per-port switch (doc §Reboot). Fired live from the GUI
2026-10-22 on a customer K-series NVR (the unreachable PoE camera came back); CLI `--force` unfired.

**Exception e-mail / the alerting audit** (2026-09-18, `docs/hikvision-exceptions.md`): which
recorders would actually tell somebody when a fault fires — the GUI **Config** tab's *Fleet
e-mail audit* panel (its own exception picker beside the clock audit) and `dvrtool exceptions
show | audit [--type <eventType>] [--all-saved]`. **Read-only and Hikvision-only**;
`IExceptionNotificationClient` (`EventNotification.cs` in Core) is a sibling of
`IDeviceConfigClient`, and the aggregation (`ExceptionAudit.cs`) mirrors `ConfigAudit`/`ClockSweep`
exactly. The product is the **illegal-login sweep**, and what makes it worth building is that the
recorder's own web UI *cannot* answer it: the e-mail tick lives on the Exception page and the SMTP
server two menus away, so a ticked box above a blank mail page looks configured, sends nothing
forever and reports nothing — that is `ExceptionEmailState.GoesNowhere`, and only an outside read
sees it. Three reads per device: `/ISAPI/Event/capabilities` (`isSupportIllAccess` — does the
firmware have it), `/ISAPI/Event/triggers` (**presence is the switch**: a notification that is off
is simply absent, so an empty `EventTriggerNotificationList` means it fires and nothing happens),
and `/ISAPI/System/Network/mailing` (**the firmware ships three empty `<receiver>` slots**, so
counting elements calls every blank mail page configured). Read the doc before touching it —
notably: **a device-level exception is the one with no channel** (camera triggers carry
`dynVideoInputChannelID`/`videoInputChannelID`, alarm inputs `inputIOPortID`), which is a
correctness rule and not just a filter, since one DVR has `email` ticked on a *per-camera*
`videoloss`; `isSupportViException` is deliberately **unpaired** because it reads false on a DVR
that lists a working `badvideo`, so `Exists` is `Declared ?? Listed` and the trigger list is
evidence in its own right; and **a 503 "Device Busy" under `/ISAPI/Event/triggers/` means "no such
trigger"** — a bogus id and `/triggers/capabilities` answer it identically, so the client never
asks for a trigger by id and code that retries that 503 waits forever. Swept live 2026-09-18 over
17 Hikvision recorders, **0 failed reads**: all 17 have the exception, **1 e-mails on it**, 13 have
working mail and the box unticked, 3 have no mail settings at all; the four Dahua/Nx records report
*not implemented*, never "no alerts". No write exists — the fix is a tick on the recorder's own
Exception page.

**IP filter / the recorder's blocklist** (2026-09-29, `docs/hikvision-ip-filter.md`): the GUI
**IP filter** tab (`MainWindow.IpFilter.cs`) and `dvrtool ipfilter show | add | remove | enable |
disable` — read the filter across the fleet, block and unblock addresses; the CLI is the automation
surface (`--ip` repeatable, `--from-file` with `#` comments, dry run by default, `--force`).
**Hikvision only**; `IIpFilterClient`/`IIpFilterWriter` (`IpFilter.cs` in Core) are siblings of
`IDeviceConfigClient`. One document, `/ISAPI/System/Network/ipFilter` (`enabled`, `permissionType`,
`IPFilterAddressList size="32"`, one host per entry — `addressFilterType` `mask` has **no mask
field**, so no ranges or CIDR). Most web UIs never show the page: `isSupportIPFilter` is true on 8
of 17 recorders, and on the other 9 the flag is **absent** and the document 403s/404s — absent flag
+ no document is "no filter", a `true` flag + no document is a failed read. `IpFilterPlan` (Core,
pure) is what both front ends describe a write from, and its rules are the feature: **blocklists
only** — a filter in `allow` mode (only listed addresses may connect), with an unreadable mode, or
mixed entries is refused whole, and the mode is never written, because there any change can lock
out everyone including us; **never** the recorder's own address, **its gateway** (a masquerading
router makes every remote client arrive from it), this workstation's interfaces or a `--protect`
address; a **live session** (`/ISAPI/Security/onlineUser`) and LAN addresses are refused unless
overridden (`--allow-logged-in` is CLI-only; `--allow-lan` / a GUI checkbox); parsing is strict
(`IPAddress.TryParse` reads `"10.1"` as `10.0.0.1`); capacity overflow is refused by name; **a plan
with one refusal writes nothing to that recorder**. This office's public address is invisible from
inside NAT — protect it by naming it. Digest ISAPI requests open no session, so DVRTool never
appears in `onlineUser`. The write rides the Config guard (plan must come from the same client's
latest read, re-read refuses a moved document, read-back compares entry by entry → REJECTED), and
entries are renumbered 1…n. A blocked host's connects to 80/554/8000 **time out** (dropped, not
refused). Verified live 2026-09-29 on the lab recorder from **both** front ends: block a LAN host
+ enable, the host could no longer connect while this workstation kept reading, unblock + disable,
restored. Not yet fired on a customer recorder, with IPv6, or on a full list.

**Recorded playback** (2026-09-04, `docs/playback.md`): the GUI Playback / Export tab is a
day-per-camera **timeline** (`TimelineControl`, geometry in `TimelineWindow`/`FootageCoverage`/
`PlaybackClock` in Core, all tested) — click seeks, drag selects an export range, wheel zooms,
right-drag pans — and the video comes over the **web port, never RTSP**: `IPlaybackClient`
(`*Client.Playback.cs`) hands the export body to LibVLC through **`PlaybackMediaInput`, never
`StreamMediaInput`** — libvlc decides it may pace an input from the sole fact that a seek
callback was registered, so a forward-only body registers one and refuses every seek; without
that libvlc calls the body live, reads it flat out (1.28 GB of a 1.49 GB body in 30 s, measured
2026-09-10), slaves its clock to the arrival rate and shows only the frames that land — footage
**skipping forward** on a continuous camera. Live video keeps `StreamMediaInput`, being
genuinely live. A seek is a new request, pause pauses the download. Hikvision's download body opens with a **64-byte IMKH
envelope** before the first pack header, which VLC's PS demuxer refuses and ffmpeg silently
skips — `SkipTo` drops it. Dahua's `loadfile.cgi` refuses any window **over ~6 h** (400; 6 h
verified, 8 h refused, midnight irrelevant) so `MaxLoadfileWindow` caps requests and the tab
continues from where a body ends; and the shipped LibVLC has **no avformat plugin**, so DHAV
goes through `ContainerPipe` (ffmpeg `-f dhav … -c:v copy -an -f mpegts`, back-pressured end to
end). Nx plays `/media/{id}.mkv` and so works through the DW Cloud relay. **LibVLC's `Time` is the demuxer's read position, not the picture's**, and the body arrives
faster than real time: a window spanning several motion clips is concatenated by the recorder
and the clock jumps minutes per second across the gaps (Site E stairway) — so a body is
requested for **one run of footage at a time** (`FootageCoverage.SpanAt`) and `EndReached`
carries playback to the next run; never compare that clock against the footage map to decide
to skip. Where a finished body resumes is `PlaybackResumePlan` in Core (tested): the next run
only when the body reached its own end, and **where the picture actually got to** when it
stopped early — resuming a cut-short body at the end of its request jumps over everything it
never sent. Every face peeks the
first 16 KB so "accepted, sent nothing" fails up front. `dvrtool footage --probe` opens exactly
the body the GUI plays and reports what arrived; verified 2026-09-04 on Site C, Site B
and Site D (relay). Hikvision SDK playback (`NET_DVR_PlayBackByTime_V40`) is approved but
unbuilt; Dahua export does not chunk past the 6 h ceiling.
