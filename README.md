# DVRTool

DVRTool is an in-house **Windows desktop application** for Key Information Solutions:
view live cameras, search / play / export recorded footage across a multi-vendor NVR
fleet, audit NVR accounts, and review door-access rosters — talking directly to the
recordings stored on each NVR's own hard drives (the thing SmartPSS makes painful and
third-party VMSes can't do at all). A command-line tool (`dvrtool`) ships alongside for
automation and scripting, headless or remote runs, and power operations such as the gated
door-access writes.

## Vendor support

| Vendor | Protocol | Status |
|---|---|---|
| Hikvision (incl. LT Security OEM) | ISAPI over HTTP (digest) + RTSP | In progress — first target |
| Dahua / Amcrest | CGI over HTTP (digest) + RTSP | Device info, channels, recording search, the Storage tab and recording schedules live-verified on a DH-NVR608H; download and bitrate writes not yet |
| Hikvision live video without RTSP | HCNetSDK `RealPlay_V40` over the SDK port (P/Invoke) | Live-verified on a DS-7716NI |
| Hikvision access control (DS-K / OEM "OCB") | HCNetSDK over the SDK port (P/Invoke) | Reads and writes live-verified |
| DW Spectrum / Nx Witness | Nx REST v3 (bearer-token sessions) + RTSP, all on 7001; or the DW Cloud relay with no port forward | Storage tab and `dvrtool storage` (`--vendor nx`) live-verified on a DW Blackjack E-Rack through the DW Cloud relay (info, channels, disks, retention, recording schedules, dry-run plan); the schedule-bitrate write is not yet fired; no live view through the relay (HTTPS only) |
| UniFi Protect | Private `/api/video/export` | Planned |

## Layout

- `src/DVRTool.App` — the WPF desktop app operators use day to day (LibVLCSharp video
  panes); the primary product
- `src/DVRTool.Cli` — the `dvrtool` automation / scripting CLI, and the headless test
  harness
- `src/DVRTool.Core` — the shared engine both front ends ride: vendor-neutral contracts
  (`INvrClient`), models, digest HTTP, the ffmpeg remux helper, atomic download, and the
  cardholder identity map
- `src/DVRTool.Vendors.Hikvision` — ISAPI driver (search / download / live + playback RTSP URIs)
- `src/DVRTool.Vendors.Dahua` — CGI driver (`mediaFileFind` / `loadfile` / RTSP by time)
- `src/DVRTool.Vendors.NxWitness` — Nx Witness / DW Spectrum driver (REST v3 sessions,
  storage volumes and schedules for the Storage tab, footage periods, `/media/` export,
  RTSP on the server port)
- `src/DVRTool.Vendors.HikvisionSdk` — every HCNetSDK P/Invoke, the reference-counted SDK
  runtime, and SDK live video (`RealPlay_V40` over the SDK port, for sites with no RTSP)
- `src/DVRTool.Vendors.HikvisionAccess` — door-panel driver, riding the SDK project above
  (no HTTP: these controllers run no web server)
- `src/DVRTool.Vendors.HikvisionIvms` — one-way iVMS → DVRTool name-enrichment reader (SQLCipher)
- `src/DVRTool.Server` — the optional on-site server (Kestrel inside `dvrtool server run`) that
  shares people's names, door names and door groups between workstations; see
  [docs/site-server.md](docs/site-server.md)
- `tests/DVRTool.Tests` — unit tests against canned NVR responses

## The desktop app

`DVRTool.App` is the everyday operator surface. It opens on **Home**, a page of tasks to click:
*Cameras* (Live view, Recording playback & download, Camera users), *Access control* (Door codes &
fobs, Door groups) and *Setup & maintenance*. The left panel lists the saved recorders and door
panels and, below them, the channels of whichever recorder is selected; the tabs along the top —
**Home**, **Live view**, **Playback & download**, **Camera users**, **Door codes & fobs**,
**Door groups**, **Storage**, **Camera settings**, **Recorder settings** and **IP filter** — go to
the same places as the Home tiles.

Door panels store fob numbers and nothing else, so the names of people and doors, and the door
groups, are kept by DVRTool — on this computer, or on a **site server** every workstation at the
site shares (*Home → Site server…*). [docs/site-server.md](docs/site-server.md) covers the server,
the door groups and their rules.

Every export, remux,
overwrite check and name-enrichment step runs through the same `DVRTool.Core` engine the
CLI uses, so the behavior is identical whichever front end you reach for — the app is not
a lesser path.

### Devices

**Add NVR…** opens a dialog for the name, vendor, host/IP, the HTTP, RTSP and SDK ports,
credentials, and an optional **Use HTTPS** (which pins the self-signed cert trust-on-first-
use, exactly as the CLI does).

The third port row follows the **vendor** you pick, because the two vendors do not agree on
it: Hikvision answers its HCNetSDK on the **SDK port** it calls the "Server Port" (8000),
while Dahua answers DHNetSDK on the **TCP port** (37777). The row retitles itself to match
the label on the device's own network page, and switching vendors re-defaults the number —
but only if the box still holds the other vendor's factory value, so a port read off a
recorder is never silently renumbered. Either way it is changeable from the recorder, so it
is recorded per NVR rather than assumed.

On **Hikvision** that port is load-bearing: the Live tab can stream over it, which is the
route that works when RTSP is closed — so getting it right matters. On **Dahua** nothing in
DVRTool dials it, and the port check is pure recon: whether SmartPSS / DSS could reach the
box from here. The hint under the box says which of the two you are looking at. (The Access
tab's SDK port is a third thing again — a different field for different hardware: door
panels, on their own address list.) See [docs/device-ports.md](docs/device-ports.md) for the
full per-vendor matrix, including why Dahua's UDP port and Hikvision's Enhanced SDK port are
deliberately absent.

**Test connection** checks all three ports at once, one line each, filled in as they
answer:

* **web** — a real API call, so a pass also proves TLS (including the pinned certificate)
  and the credentials, and reports the model, serial and firmware;
* **RTSP** — `OPTIONS`, then a digest-authenticated `DESCRIBE` of channel 1's live URL, so
  a pass means the stream is genuinely serveable rather than just the port being open.
  Note that Hikvision firmware answers `404` to an `OPTIONS` on `/` and is perfectly
  healthy — any well-formed RTSP status line proves the service, so the code is reported,
  never used to fail the port;
* **SDK** / **TCP** — a TCP connect only. Both vendors' SDK ports speak a proprietary
  binary protocol, so this reports a listener, never a working login.

The web line does one more thing: it says **which** recorder answered, and refuses one that
is not the one this record means — see *Which system am I talking to?* below.

Silence is the only real *port* failure: a refused, dropped or unroutable port is red, while
anything that *answered* — an error reply, a rejected password, the wrong protocol — is
amber, because the port is demonstrably open and the fix is on the device rather than the
firewall. A closing line names the consequence, since which port fell short decides which
feature breaks: nothing works without the web port, playback and export need RTSP, and a
dead SDK port costs Hikvision live view over the SDK transport (plus iVMS-4200 reaching the
box) while costing a Dahua recorder nothing DVRTool does. A partial pass does not block **Save**.

**On-site IP** (optional, recorders only) is a second route to the same recorder — its LAN
address and LAN ports (blank = factory ports), for a site with no hairpin NAT where the WAN
address does not work from inside. DVRTool tries it first with a short TCP connect and falls
over to **Host / IP** when it does not answer, so on site you get a direct LAN connection and
anywhere else the WAN one, with nothing to switch; the choice is remembered until this PC's
network changes, and the status bar says `via on-site 192.168.1.64` when it is in use. The
record's serial binding still applies, so the same private address at another customer is
skipped rather than used. **Test connection** tests both routes and flags two that reach
different recorders.

**Save** adds the NVR to the list. Saved NVRs
persist to `%APPDATA%\DVRTool\devices.json`, and each password is **DPAPI-protected for
the current Windows user** (`ProtectedData.Protect`, `CurrentUser` scope) — it cannot be
read back from the file by another Windows user or on another machine. This is the
primary, more-secure config path; the CLI's plaintext `.env` (below) is the automation
alternative. **Edit…** (or a double-click in the list) reopens the dialog on the selected
NVR; leaving the password blank keeps the stored one. **Remove** drops the selected NVR
after a confirmation.

### Which system am I talking to?

Sites routinely put several systems behind one address, separated only by forwarded port,
all sharing one account — so authenticating proves the password is good *somewhere*, not
that the recorder on the far end is the one you meant. A port typed as `8081` instead of
`8082` logs in cleanly, lists channels, plays a stream, and hands back a three-hour export
filed under the wrong site's name.

So the first successful connection to a `host:port` records the device's **serial number**,
and every later one must present the same serial: trust-on-first-use, exactly like the
certificate pin, in `%APPDATA%\DVRTool\identities.json`. A saved NVR is bound to its serial
too (`ExpectedSerial` in `devices.json`) — the record is what an export is filed under, so
the record is what has to mean one specific box. Selecting a device that answers with a
different serial refuses the connection outright rather than loading its channels, and the
Users tab identifies both sides before comparing accounts.

The **Edit NVR** dialog shows the binding and can release it — **Unbind** — for the one case
where a mismatch is legitimate: the recorder was physically replaced. Adding two records on
the identical host *and* port is refused (they cannot both be right, and with a shared
password both would connect); adding a second record on the same host with a *different*
port is normal, and the dialog says so. If two records turn out to be the same recorder — the
same serial at two addresses — **Test connection** says that too.

The CLI does the same, with `--expect-serial <s>` to assert one in a script and
`--trust-new-device` to accept and re-pin a replacement. Full rationale and the deliberate
limits — including why RTSP and the SDK port are not separately pinned, and why this is a
defence against misconfiguration rather than against an attacker on the path — are in
[docs/device-identity.md](docs/device-identity.md).

### Live

Pick a channel, choose **Main** or **Sub**, and **▶ Play** opens the stream in the embedded
player; **⏹ Stop** ends it.

Selecting a Hikvision recorder selects the **SDK** transport with it, because that is the port
most sites forward — a Dahua or Nx recorder, and any machine without `HCNetSDK.dll`, gets RTSP,
which is then the only route there is. The dropdown changes it per device, and is labelled with
this device's own port numbers:

* **RTSP `<port>`** — the standard route. Credentials are handed to libVLC as stream options
  rather than embedded in the URL, so the password never appears in the stream MRL or the
  player's logs.
* **SDK `<port>`** — Hikvision's private protocol, which brings the video back over the same
  port it logs in on. **This is the one that works when RTSP is closed**, which on our
  installed base is most sites: RTSP is forwarded at 3 of 17, the SDK port at 14 of 17. It
  is what iVMS-4200 does. Hikvision/OEM only, and it needs `HCNetSDK.dll` (iVMS-4200 or
  HikCentral installs it).

Either way the picture goes through the same player, so nothing else about the tab changes.
The SDK route holds one of the recorder's stream slots while it runs, so **⏹ Stop**, a device
switch and closing the app all release it. Full details, including the channel-numbering trap
and how identity is checked over a port the web pin does not cover, are in
[docs/hikvision-sdk-live.md](docs/hikvision-sdk-live.md).

### Playback / Export

Enter a time window, **Search**, and the results grid lists the recording segments in
range. **▶ Play selected** streams one segment into the player; **⬇ Download selected…**
saves that segment; **Export range…** saves the whole window as one file. **Remux to a
playable file** governs both the download and the export buttons and is **on by default**
— the copies that leave this tool should play on the machine they are going to (the remux
explanation under CLI automation covers what that does and why).

The desktop app and the CLI export through the same `AtomicDownload` and remux pipeline,
so the atomic-promote and refuse-to-overwrite guarantees described below hold identically
here. What the app adds on top is a Save-As dialog that handles the naming and the consent:

The Save-As dialog suggests a name for what the file will actually be: `.mp4` with
remuxing on, and otherwise the container the device really sends (`.mpg` for Hikvision,
`.dav` for Dahua) rather than the `.mp4` the device implies. Choose an `.mkv` name and
the remux writes Matroska. With remuxing off, the download is sniffed once it lands and
a warning names the mismatch if the bytes contradict the name you chose.

The Save dialog's own "replace this file?" prompt is the permission to overwrite —
answering yes there is the GUI's `--force`. That permission is bound to the exact name
the dialog showed: leave the extension off and the remux supplies one, and the export
lands somewhere you were never asked about, so it is refused rather than written.

For a remuxed export, a file that appears at the target *while* the download is running
was never offered either — it is refused and the raw download kept, exactly as the CLI
does. A raw export has no such second check: it streams onto the destination and the
promotion overwrites, the same single-check window the CLI has for `--out` without
`--remux`. Both come from `AtomicDownload`, which both front ends share.

If the name you choose contradicts what the remux writes — `case.dav` with remuxing on
produces MP4 — the app says so and asks before the transfer starts, rather than handing
you an MP4 called `.dav`. The CLI warns about the same thing after the fact.

Cancelling during a download saves nothing. Cancelling during the remux keeps the raw
download and says where it is: it is minutes of transfer, and VLC opens it.

### Users

Pick one or more recorders and **Load** reads the account list from each: a row per
account, a column per recorder, and a status (on all, missing on some, level differs).
An unreadable recorder shows **?** rather than a blank, and is left out of every row's
status — an account on a recorder that did not answer is unknown, not absent. Reading
users opens its own short-lived connections, so it never disturbs the Live or Playback
session on the selected device.

**Add user…** creates one account on every selected recorder that does not already have
it. The recorders are re-read first, the confirmation names each one and defaults to No,
and every write is read back and reported. It is **add-only**: a recorder that already
has the name is left exactly as it is, even if its level differs, and there is no undo
here — removing an account is done on the recorder itself. Hikvision only; the button
says which recorder is in the way when it is disabled. The password is typed at write
time and never stored.

The same thing from the CLI is `dvrtool users list` and `dvrtool users add`, where the
write needs `--force` and the password is prompted rather than passed as a flag. See
`docs/user-management.md`.

### Access

The **Access** tab reads door-access panels rather than video recorders. Enter the panel
addresses (comma-separated), the panel username and password, the SDK port (8000 by
default) and, if it can't be auto-located, the SDK directory; **Load roster** shows every
fob and the doors it opens, one row per fob per panel, **read-only**. Because door rights are
per-panel — a fob on one controller says nothing about the others — every panel is read,
and a panel that cannot be reached marks the whole view **PARTIAL** in a warning of its
own: a fob may still be active on it, so "no access found" is not a safe conclusion.

These panels store **no cardholder names**, so the **Card** / **Doors** / **Valid**
columns come straight off the hardware while the **Name** column is filled from a
cardholder map imported one-way from iVMS. The **Cardholder names (from iVMS)** group does
that import: point it at the iVMS person database (blank auto-discovers the local install)
and supply the per-install database key (blank uses the `IVMS_DB_KEY` environment variable
or the key cached for this install; **Cache key** stores it, and DVRTool never derives or
displays it). **Import CSV…** reads the supported iVMS Person export — the complete path.
**Import from iVMS database** reads the live database and binds names to fobs by unique
expiry — a deliberately partial path, and the app says so each time. **Clear map** drops
the cached names.

**Revoking a fob** is the one write the tab makes, and it is gated the way the CLI's
`--force` gates it. Select a roster row (or type a fob number) and press **Revoke…**: the
panels are re-read first, so the confirmation names the doors that exist now rather than the
ones the grid was showing; the dialog lists every panel and door the write would close and
defaults to No; each write is then **read back** and reported, because a write the SDK
acknowledged is not proof the door changed. A panel that could not be read is not written to,
and the tab says so — the fob may still be active there, and "access removed" is a
conclusion only a complete read supports.

Granting stays in the CLI. A grant needs a door set, a validity window and a right plan, and
getting the door/right-plan pairing wrong silently produces a card that opens nothing — a
toolbar is the wrong place for that. Nothing here writes back toward iVMS.

## CLI automation

`dvrtool` is the headless, scriptable surface: the same engine as the app, driven from a
shell for batch jobs, remote or unattended runs, and the higher-stakes operations the app
deliberately doesn't expose (the door-access writes below). It doubles as the project's
test harness, and it is what gets published self-contained (win-x64) to run live against
door panels on a machine with network access to them.

Credentials come from a `.env` file in the working directory (or `--env <path>`), or
an interactive prompt when neither `--pass` nor `DVR_PASS` is set. Avoid `--pass` on
the command line — it persists in shell history and process-audit logs. The `.env`
holds the admin password in **plaintext**: it is gitignored, and must never sit in a
footage/export folder that gets zipped up and shared. (The desktop app avoids this
plaintext caveat entirely — its device store keeps passwords DPAPI-protected per Windows
user.)

```
DVR_HOST=192.0.2.10
DVR_USER=admin
DVR_PASS=...
DVR_SDK_PORT=8000      # only when the recorder's SDK port was moved off the default
DVR_SDK_DIR=...        # folder holding HCNetSDK.dll; only `dvrtool live` needs it
```

```
dvrtool info                                   # device model / serial / firmware
dvrtool channels                               # list channels
dvrtool search   --channel 3 --start "2026-07-21 00:00" --end "2026-07-22 00:00"
dvrtool download --channel 3 --start "2026-07-21 08:00" --end "2026-07-21 08:05" --out clip.mp4 --remux
dvrtool live     --channel 3 --seconds 30 --out clip.mp4 --remux  # over the SDK port, no RTSP
dvrtool live-url --channel 3 [--stream sub] [--with-creds]     # paste into VLC
dvrtool playback-url --channel 3 --start ... --end ... [--with-creds]
dvrtool config audit --all-saved                # every saved recorder's clock, and which are wrong
dvrtool config show                             # this recorder's clock, NTP, ports, LAN address
dvrtool config set --ntp-server time.windows.com --force
```

Add `--vendor dahua` for Dahua units (default is hikvision). `--tls` switches the
HTTP API to HTTPS — port 443 unless you say otherwise, and plenty of NVRs don't use
443 (our DS-7716NI serves HTTPS on 8443), so give the port on the host:
`--host 192.0.2.10:8443` (or `DVR_HOST=192.0.2.10:8443`). NVR certs are
self-signed, so the cert is pinned trust-on-first-use into
`%APPDATA%\DVRTool\pins.json` and a later mismatch fails loudly. Note RTSP (live view
/ playback / the URL commands) stays cleartext regardless — only the HTTP API and
downloads are encrypted.

`--vendor nx` is a DW Spectrum / Nx Witness media server. Its defaults differ: HTTPS is
always on, the API and RTSP share port **7001**, and there is no SDK port (`dvrtool test`
probes two ports, not three). Channel numbers there are positions in the camera list sorted
by name — `dvrtool channels` shows the numbering — because Nx addresses cameras by id. The
Storage tab and `dvrtool storage` work the same as on the recorders, with one difference the
report spells out: Nx archives each camera's secondary (low-quality) stream alongside the
main one, and the retention totals include it.

### Clocks

Every export DVRTool writes is named from the recorder's own wall clock, and so are footage
search and the playback timeline — so a recorder whose clock is wrong quietly stamps the wrong
time onto everything it records. `dvrtool config audit --all-saved` and the **Config** tab's
Fleet-clocks panel read the clock and the time source of every saved recorder and say which ones
are out, with the cause where the vendor exposes one (an hour out with NTP syncing and daylight
saving switched off is the common one). The same tab shows one recorder's clock, NTP servers,
service ports with the ranges the firmware declares, and its LAN addressing, and can change the
time source, the zone, the DST switch and the device name — reads and reversible writes only.
Changing a LAN address or a service port is deliberately not offered: it cannot be verified on
the connection that issued it, and through a port forward it is unrecoverable. See
[docs/device-config.md](docs/device-config.md).

Every vendor's Storage report also shows each camera's **recording mode** — the Storage tab's
Recording column (hover for the week laid out and what is in effect now), the RECORDING column
of `dvrtool storage retention`, and `dvrtool storage schedule` for the whole week per camera.
The words are the recorder's own: Hikvision's Continuous / Motion / Alarm / "Motion | Alarm" and
the rest of its event vocabulary, Dahua's General (shown as Continuous) / Motion / Alarm /
MD&Alarm / Intel / POS checkboxes, and DW Spectrum's Always (Continuous) / Motion / "Motion +
low-res always". A camera that only records on events is called out under the retention
estimate, because the worst-case estimate assumes it records around the clock and it will
therefore hold more than the estimate says.

A site that never forwarded 7001 is still reachable if it is enrolled in DW Cloud: give the
**cloud relay** as the host — `--host <cloud system id>.relay.vmsproxy.com` (the id is the
last part of the site's URL in the DW Cloud portal, or `cloudSystemId` in
`https://<server>:7001/api/moduleInformation` on the LAN). Port 443 and HTTPS are implied,
the same local account logs in, and the desktop dialog does the same when it sees such a
host. The relay carries HTTPS only, so storage, search and export work through it and live
view / playback do not. See [docs/nx-witness-storage.md](docs/nx-witness-storage.md).

`--sdk-port <n>` (or `DVR_SDK_PORT`) sets the vendor SDK port, the same field the desktop
app's Add-NVR dialog records. Its default follows `--vendor` — 8000 for Hikvision's
HCNetSDK, 37777 for Dahua's DHNetSDK — and neither is assumed: the port is changeable from
the recorder itself, and a moved port has to be given here to match. On Hikvision it is what
`dvrtool live` streams over; on Dahua only `dvrtool test` reads it. See
[docs/device-ports.md](docs/device-ports.md).

`dvrtool live` records live video **over the SDK port instead of RTSP**, which is how you get
a picture from a site that never forwarded 554:

```
dvrtool live --channel 3 --seconds 30 --out clip.mp4 --remux
dvrtool live --channel 3 --stream sub --seconds 10        # auto-named, raw MPEG-PS
```

It is Hikvision-only (Dahua's `dhnetsdk.dll` is not linked), Windows x64 only, and needs
`HCNetSDK.dll` — found via `--sdk-dir` / `DVR_SDK_DIR`, or the usual iVMS-4200 / HikCentral
install paths. It writes a file rather than to stdout on purpose: the SDK's preview plugins
print banners to stdout, which would end up spliced into a piped stream. `--seconds` defaults
to 10 and caps at 3600. Everything else behaves like `download` — `--remux`, `--force`, the
overwrite refusal and the container sniffing are the same code. `--trust-new-device` is
refused here; re-pin with `dvrtool info --trust-new-device` first, because re-pinning a
replaced recorder is a deliberate act and not a side effect of watching video. See
[docs/hikvision-sdk-live.md](docs/hikvision-sdk-live.md).

Downloads and exports go through the shared `AtomicDownload` engine, so these guarantees
hold whichever front end wrote the file. A download streams to a `.part` file and is
renamed into place only on success, so a dropped connection or Ctrl+C never leaves a
truncated clip that looks complete.

An export never overwrites a file that is already there. A `download` whose target
exists is refused — before the transfer starts, not after you have waited out a long
one — naming the path it would have replaced. Pass `--force` to replace it deliberately.
A second run onto a name you already handed to a client is far more often a mistake
than an intention.

The target is checked again immediately before the finished file is moved into place,
because a download and remux take minutes and something can land there in between — a
second operator exporting to the same case name, a backup job, someone's script. That
refusal exits non-zero and says so plainly: the export was produced but not promoted,
and the raw download is still on disk.

### `--remux` — get a file that actually plays

Hikvision NVRs (and OEM derivatives such as LT Security) hand back an **MPEG program
stream** for an ISAPI download no matter what the file is called — a known defect of
the platform, not of this tool. VLC sniffs the content and plays it; Windows Photos,
QuickTime, browsers and most evidence-review software look at the extension, decide
it's an MP4, and refuse. Dahua has the same problem in a different shape: its exports
are `.dav` (DHAV), which almost nothing but SmartPSS opens.

`--remux` fixes that with a **stream copy** — ffmpeg rebuilds the container around the
untouched bitstream. Nothing is re-encoded, so the footage is bit-identical evidence
and the remux takes a second or two:

```
dvrtool download --channel 3 --start "2026-07-21 08:00" --end "2026-07-21 08:05" \
    --out clip.mp4 --remux           # MP4, the default
dvrtool download ... --out clip.mkv --remux        # Matroska, inferred from the name
dvrtool download ... --out clip     --remux mkv    # Matroska, asked for outright
```

MP4 is the default because it is the copy most likely to play on an unprepared
Windows machine — which is what matters when footage goes to a client, an insurer or
law enforcement. HEVC in MP4 gets the `hvc1` codec tag (ffmpeg's default `hev1` is
exactly what Photos and iOS reject) and `+faststart` so the index sits at the front of
the file. Matroska is there for codec and audio combinations MP4 cannot carry.

The raw download goes to a `.raw` sibling of the target and is deleted once the remux
succeeds. ffmpeg writes to a second sibling, `.remux.part`, which is renamed onto the
target only after it exits cleanly — ffmpeg truncates its output the moment the muxer
opens it, so pointing it straight at the target would mean a killed process leaves a
truncated file under the finished export's name. That rename is refused (without
`--force`) if the target exists by then, and the `.remux.part` is discarded rather than
left lying around. If ffmpeg fails or isn't installed, the `.raw` file is kept and its
path printed — it is the footage, and VLC opens it; nothing is left at the target.

Giving `--remux` an explicit container that disagrees with the `--out` name — say
`--out clip.mkv --remux mp4` — writes what you asked for and warns, rather than
renaming a file you named yourself. Plain `--remux` can't hit this: with no value the
`--out` extension picks the container.

Without `--remux`, an auto-named download is named after the container the device
actually sent (an `.mpg` for the Hikvision case above), and an `--out` name that
contradicts the bytes gets a warning rather than a silent rename — you named the
file, so we don't second-guess it.

ffmpeg must be on `PATH`.

### Access control (door panels)

Hikvision DS-K door controllers (including OEM rebrands like the "OCB" DS-K2604) are a
separate device class, not NVRs: they run no web server at all, so the ISAPI driver cannot
reach them. They speak only Hikvision's private SDK on its **SDK port** (8000 by default),
which means access control — the app's Access tab and the `access` command group alike —
needs **Windows, a 64-bit process, and HCNetSDK.dll**. Installing iVMS-4200 or HikCentral
Lite provides it, and it is found automatically (override with `--sdk-dir` or `OCB_SDK_DIR`).

Panels have their own credentials, kept alongside the NVR ones in `.env`:

```
OCB_PANELS=192.0.2.221,192.0.2.222,192.0.2.223
OCB_USER=admin
OCB_PASS=...
```

An entry may carry its own port (`OCB_PANELS=203.0.113.9,203.0.113.9:8001`) for a site that
forwards several controllers through one address; `--port` / `OCB_SDK_PORT` is then just the
default for entries without one. Give each its own port and mean it: with one account across
the fleet, the port is the only thing telling those controllers apart, and a `grant` sent to
the wrong one is a working fob on someone else's building. Every panel is identified by
serial before it is read, and before *both* legs of a write — see
[docs/device-identity.md](docs/device-identity.md).

```
dvrtool access panels                       # model / firmware / doors / fob count per panel
dvrtool access roster                       # every fob and the doors it opens, across all panels
dvrtool access cards   --panel 192.0.2.221
dvrtool access find    --card 2375          # where one fob is provisioned
dvrtool access compare --panel 192.0.2.222 --against 192.0.2.221
dvrtool access export  --out roster.csv
dvrtool access grant   --card 9001 --doors 1,2 --panel 192.0.2.223 --force
dvrtool access revoke  --card 9001 --force
```

The read verbs (`panels`, `roster`, `cards`, `find`, `compare`, `export`) are the same
reads the Access tab surfaces, from a shell instead of a grid; `revoke` is the same write
the tab's **Revoke…** button makes, and `grant` is the one the tab deliberately does not
offer. Cardholder names come in one-way from iVMS
the same way the Access tab imports them — the `access identity` verbs (`--import-csv` for
the supported Person export, `--import-ivms` for the live database, plus `--capture-key`,
`--where`, `--clear`) build a DVRTool-owned map that the read verbs apply automatically.

**These panels store no cardholder names**, and cannot be made to — writing the name field
is accepted and then silently discarded. A credential on a DS-K2604 is a fob number,
the doors it opens, and a validity window — nothing else. The name/employee fields exist in
the wire format but are empty on this firmware, and the card→name lookup is unsupported by
it, so names live only in whatever provisioned the fobs (iVMS-4200). `access find --name`
therefore says so outright instead of returning nothing, because an empty result would read
as "this person has no access" — the wrong conclusion to hand someone doing an offboarding
check. Look fobs up by number.

For the same reason, a panel that could not be reached is reported loudly and the view is
marked **PARTIAL**: a fob may still be active on it, so "no access found" is not a safe
conclusion. `compare` refuses to report drift at all from a partial read. The Access tab
raises the same PARTIAL warning for an unreachable panel.

Access is per-door, not fleet-wide — one panel typically holds the full roster while others
hold subsets — so a thorough check queries every panel, which is the default.

`grant` and `revoke` change **physical door access**, so without `--force` they are a dry
run: they print what they would change and exit non-zero. With `--force` they write and then
**read the fob back**, printing the state the device actually holds — a write the SDK
acknowledged is not proof the door changed. Revoking targets only panels that actually hold
the fob, and a revoke is `byCardValid = 0`, which is the device's own delete mechanism — the
record disappears outright rather than lingering as deactivated. The Access tab's
**Revoke…** button does exactly this, with its confirmation dialog standing in for
`--force`; `grant` has no button, because a door set plus a right plan is not something to
get wrong from a toolbar.

A fob granted without `--valid-until` never expires, so `grant` says so; every fob iVMS
provisioned on these panels carries a window.

Writes are read-modify-write: the existing record is fetched and only the fields being
changed are touched, so week plans, holiday groups, card passwords and lock/room codes
survive instead of being zeroed by a rewrite.

## Conventions

- All timestamps are **NVR-local wall-clock time** (`DateTimeKind.Unspecified`).
  The NVR interprets and returns times in its own clock/timezone; we pass them through
  untouched. Cross-site timezone normalization is a later feature.
- Channel numbers are 1-based display numbers as shown in each vendor's own UI.
