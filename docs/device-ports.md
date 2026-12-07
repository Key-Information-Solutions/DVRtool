# Device ports — what DVRTool carries, and what it deliberately doesn't

**Established:** 2026-08-24, prompted by the Dahua driver's arrival: the Add-NVR dialog was
built around Hikvision's port layout and quietly applied it to Dahua too.

**Revised:** 2026-08-24, when SDK live view landed. §2 used to say the recorder's SDK port
drove no DVRTool feature at all. That is no longer true on Hikvision — it is now the port
live video comes over when RTSP is closed, which on our fleet is most sites. See
[hikvision-sdk-live.md](hikvision-sdk-live.md).

This doc exists to answer one recurring question — *"there's a port field on the device I
don't see in DVRTool, is that a gap?"* — without having to re-derive the answer each time.
The short version: the SDK port is now vendor-aware, and Hikvision's Enhanced SDK (TLS)
port is a flag on it (§3), and the one port still missing (Dahua UDP) is missing on purpose.

## 0. TL;DR

- **Dahua's SDK port is 37777, not 8000.** This was a real bug: every Dahua NVR added
  before 2026-08-24 got Hikvision's 8000, and **Test connection** reported a perfectly
  healthy recorder's SDK port as dead. Fixed — `VendorPorts.Sdk(vendor)` in
  `DVRTool.Core`, honoured by the GUI dialog, the CLI's `--sdk-port` default, and a
  one-time correction of saved Dahua entries.
- **Dahua's UDP port (37778) is not needed.** It serves DHNetSDK's datagram login mode and
  broadcast device discovery. DVRTool drives Dahua over HTTP CGI + RTSP and does neither.
- **Hikvision's Enhanced SDK port (8443) is an option on the SDK port** (2026-12-07): a
  TLS flag beside it, `--sdk-tls` in the CLI. It encrypts the login and session; the
  *video* only when the recorder's own "stream over TLS" switch is on. See §3.
- **The NVR SDK port is now load-bearing on Hikvision, and still recon on Dahua.** The
  Live tab's SDK transport and `dvrtool live` stream over it — the route that works where
  RTSP is closed. On Dahua nothing dials it, and the port check is exactly what it always
  was: whether SmartPSS / DSS could reach the box from here. Either way it is not the
  Access tab's port — that talks to door panels, on its own address list and its own port
  box.

## 1. The port matrix

| Port | Hikvision / LTS | Dahua / Amcrest | Does DVRTool use it? |
|---|---|---|---|
| HTTP API | 80 | 80 | **Yes** — ISAPI / the CGI tree. Everything depends on it. |
| HTTPS | 443 (our DS-7716NI: **8443**) | 443 | **Yes**, with `--tls` / **Use HTTPS**. Cert pinned trust-on-first-use. |
| RTSP | 554 | 554 | **Yes** — live view, playback-by-time, and the URL commands. |
| Vendor SDK | **8000** — "Server Port" (HCNetSDK) | **37777** — "TCP Port" (DHNetSDK) | **Yes** on Hikvision recorders — live view (§2). **No** on Dahua recorders, where the port check only reports it. **Yes** on door panels (§2). |
| SDK, datagram | — | 37778 — "UDP Port" | **No** — §4. |
| Enhanced SDK | 8443 — SDK over TLS | — | **Yes**, as the SDK port with the TLS flag — §3. |

**Nx Witness / DW Spectrum** (added 2026-09-02) is deliberately not a column: it has one
port. The media server listens on **7001** and sniffs the protocol, so HTTPS (the REST API,
`/media/` exports), plain HTTP and RTSP all arrive there — an Nx record's web port and RTSP
port are the same number, TLS is on by default (self-signed cert, pinned like every other
vendor's), and there is **no vendor SDK port at all**. `VendorPorts.HasSdkPort` is false for
it, the record carries `SdkPort` 0, the Add-NVR dialog hides the row, and `dvrtool test`
probes two ports instead of three. Verified on a DW Blackjack E-Rack: an RTSP `OPTIONS` to
`rtsp://198.51.100.10:7001/` answers `RTSP/1.0 307` with `Server: DW Spectrum/6.1.1.42624`.
And a cloud-connected Nx site needs **no forwarded port at all**: the DW Cloud relay
(`<cloudSystemId>.relay.vmsproxy.com`, HTTPS 443) proxies the API to the server — the
route a relay-only site is reached by, since its router forwards nothing. HTTPS only: no RTSP, so a
relay record has one port to probe and no live view. See `docs/nx-witness-storage.md`.

The vendors' own labels are in the table on purpose, and the GUI dialog now uses them: an
installer reading numbers off a recorder's network page should be matching labels, not
translating them.

Note the **8443 collision** in the Hikvision column. 8443 is both the Enhanced SDK service
default *and* where our DS-7716NI was moved to serve HTTPS. They cannot both be on it, which
is why the Enhanced SDK is a flag on the SDK port (§3) and never inferred from the HTTPS
port. (The lab DS-7716NI today: 443 closed, 8443 = the Enhanced SDK listener.)

## 2. Who consumes the recorder's SDK port

`NvrConnection.SdkPort` has three readers now, and they differ by vendor:

| Reader | Vendor | What it does |
|---|---|---|
| `HikvisionSdkSession` | Hikvision | logs in and streams live video over it |
| `ConnectivityProbe.ProbeSdkAsync` | both | TCP connect, for the port check |
| — | Dahua | nothing dials it |

**On Hikvision the number now matters.** `NET_DVR_RealPlay_V40` with `dwLinkMode = 0` brings
the media back over the same session it logged in on, so live view works with nothing but
this port open. On our installed base that is the difference between live view working at 3
sites and at 14, because the SDK port is the one that got forwarded for iVMS-4200. The Live
tab has it as a transport in its dropdown and the CLI has `dvrtool live`; the details, the
channel-numbering trap and the identity story are in
[hikvision-sdk-live.md](hikvision-sdk-live.md).

**On Dahua it is still pure recon.** DVRTool's Dahua driver is HTTP CGI plus RTSP and does
not link `dhnetsdk.dll`, so `CLIENT_RealPlayEx` is not available and the field configures
nothing but the port check. That is worth keeping, because "can SmartPSS / DSS reach this
recorder from where I am standing?" is a question installers genuinely ask and a TCP connect
answers it for free.

**Neither is the Access tab's port.** This is the misreading the section originally existed
to head off, and it still applies: the Access tab and the `access` CLI verbs use a vendor
SDK port, but a *different* one, on different hardware. `AccessPanelConnection` is a
deliberately separate record with its own `SdkPort`.

This section used to end "a DS-K2604 is not in `devices.json` and never will be", and that
changed on 2026-08-26: panels can now be saved (`SavedDevice.Kind = "panel"`), because
retyping the fleet's addresses every session was the real cost. What the old rule was
protecting survives the change — a panel record carries **only** an SDK port (the dialog's
HTTP/RTSP/TLS rows disappear for it), connects with its own credentials, and never feeds a
recorder's `SdkPort` or vice versa. The Access tab's own port box remains, as the default
for *ad-hoc* addresses typed alongside the saved panels (`OCB_SDK_PORT` still prefills it).

The consequence messaging in both front ends is vendor-split to match. A dead SDK port on
Hikvision now reads *"that costs SDK live view — the route that works when RTSP is closed —
and iVMS-4200 / HikCentral cannot reach this recorder from here either"*; on Dahua it still
reads *"no DVRTool feature needs it on Dahua"*. And `dvrtool test` gained the inverse note:
when RTSP is dead but the SDK port answers on a Hikvision unit, it says outright that live
view still works and how.

One thing that did **not** change: `dvrtool test`'s exit code still tracks only the web and
RTSP ports. A script gating a download on it should not fail over a port no download
touches, and SDK live view is not an export.

## 3. Hikvision Enhanced SDK service (8443) — an option on the SDK port

**Implemented 2026-12-07.** Until then this section explained why it was missing.

Newer Hikvision firmware exposes two SDK listeners under Network → Advanced → More
settings (`/ISAPI/Security/adminAccesses` ids 4 and 7):

- **SDK Service** (`DEV_MANAGE`) — port 8000, the legacy listener. Only the login is
  protected (RSA); the session and the video are not in TLS.
- **Enhanced SDK Service** (`SDK_OVER_TLS`) — port 8443, the same private protocol inside
  TLS. A secure replacement, not an extension: either can be enabled without the other, and
  neither answers the other's login.

### What DVRTool carries

One flag, `SdkTls`, on everything that carries an SDK port: `NvrConnection`,
`AccessPanelConnection`, `SavedDevice` and each `DeviceEndpoint` (per endpoint, because a
site can forward only one of the two listeners outside while the LAN reaches both). The
record still holds **one** SDK port; the flag says which listener it is. It is never
inferred from the port number or from `UseTls` (the 8443 collision above).

- **GUI:** Add/Edit device → **TLS (Enhanced SDK)** beside the SDK port, and a **TLS** box
  beside the on-site SDK port. Hikvision recorders and door panels only. Ticking it swaps a
  factory 8000 for 8443 and back, the way *Use HTTPS* swaps 80 and 443; a typed port is
  left alone. The Live tab names the route `SDK 8443 (TLS)`.
- **CLI:** `--sdk-tls` (or `DVR_SDK_TLS=1`), default `--sdk-port` 8443; `access … --sdk-tls`
  (or `OCB_SDK_TLS=1`) for a panel fleet.
- **Port check:** with the flag set, `ConnectivityProbe.ProbeSdkAsync` does a TLS handshake
  after the TCP connect. A port that is open but does not answer it is `WrongService`
  ("not the Enhanced SDK listener"), with its own 3 s deadline — the plain port simply
  says nothing to a ClientHello, and that must not be reported as a firewall. No login is
  sent, and the certificate is not judged.
- **Config tab:** the saved port is compared against `SDK_OVER_TLS` when the flag is set,
  `DEV_MANAGE` when it is not.

### How the login works

`HcNetSdk.Login` is the one login both SDK consumers call. Plain stays on
`NET_DVR_Login_V30`, unchanged. TLS is `NET_DVR_Login_V40` with `byHttps = 1` and
`byLoginMode = 0` (private protocol — never 2/"adaptive", which retries another way on
failure, and a second attempt is how an account gets locked). The login struct is built
as a raw 416-byte buffer (x64 offsets: address 0, port 130, user 132, password 196,
`byLoginMode` 286, `byHttps` 287) and zeroed afterwards. `NET_DVR_DEVICEINFO_V40` begins
with a `NET_DVR_DEVICEINFO_V30`, so the serial and channel offsets do not move.

### Three things to know before relying on it

1. **A TLS login does not put the video in TLS.** Each preview is its own TCP connection,
   and the recorder decides where it goes: with `streamOverTls` **false** (the default,
   and what the lab recorder has) the login is on 8443 and the media connection is to
   **8000, in the clear**. Measured: one connection to each port during a `--sdk-tls`
   live view. So a site that forwards only 8443 logs in and then fails to start video,
   and `HikvisionLiveStream.Start` says why. The switch is `<streamOverTls>` on
   `adminAccesses` id 7; DVRTool does not write it. **With it on, the video moves into
   TLS** — verified 2026-12-07 on the lab recorder, which has been left on: a
   `--sdk-tls` live view then held two connections to 8443 and none to 8000, and plain
   8000 live view kept working beside it. The write is a PUT of the id-7 element to
   `/ISAPI/Security/adminAccesses/7`; the recorder answers 200 with `statusCode 7`
   "Reboot Required", but the read-back showed `true` and the next preview already used
   8443 **without a reboot**.
2. **The certificate is not verified** (`byVerifyMode = 0`). Every recorder's is
   self-signed. The session is encrypted against someone listening on the path; *which*
   device answered is settled as for every other transport, by the serial pin straight
   after login — but the password has been sent by then. Pinning the SDK certificate
   (`NET_SDK_LOCAL_CFG_CERTIFICATION` and its callback) is the follow-up if that matters.
3. **A panel's label includes its port**, and the label keys its roster, the policy and
   every card. Moving a saved panel from 8000 to 8443 therefore renames it. No panel has
   been tested: all three OCB panels have 8443 closed.

**Verified live 2026-12-07** on the lab recorder (DS-7716NI-I4/16P(B), V4.61.030, HCNetSDK
6.1.11.10 from iVMS-4200): TLS login on 8443 in 0.14 s with the same serial and channel map
as the plain login; `dvrtool test --sdk-tls` (handshake Tls12); `--sdk-tls --sdk-port 8000`
reported as the wrong listener without a login; `dvrtool live --sdk-tls` recorded video;
plain 8000 unchanged; then the same with `streamOverTls` on (point 1). Not exercised: the
GUI dialog and Live tab by hand, any customer recorder, any panel.

## 4. Dahua UDP port (37778) — not needed

Dahua's network page lists TCP 37777 and UDP 37778 side by side, which makes the UDP one
look like half of a pair DVRTool is missing. It isn't:

- 37778 carries DHNetSDK's **datagram login/transport mode** and Dahua's **broadcast
  device discovery** (the "search for devices on the LAN" sweep in SmartPSS/ConfigTool).
- DVRTool's Dahua driver is HTTP CGI plus RTSP. It does not link DHNetSDK at all — there
  is no `DHNetSDK.dll` P/Invoke anywhere in the tree — and it has no discovery feature:
  devices are entered by address.

So there is nothing for the field to configure. A probe would also be close to worthless
even as recon: a UDP "connect" completes locally without a handshake, so an open port and
a firewalled one are indistinguishable without speaking the protocol — the row would pass
on a dead port and teach an installer to ignore it.

If LAN discovery is ever built, that is when 37778 acquires a purpose, and it should arrive
with the feature that uses it.

## 5. Open item: Dahua is still not live-verified

Worth stating alongside the port fixes, because it is the larger Dahua gap. The numbers
here are firmware defaults, and the driver's channel-numbering convention carries its own
`LIVE-TEST ITEM` note at the top of `DahuaClient.cs`: `mediaFileFind`'s
`condition.Channel` base is documented inconsistently by Dahua and Amcrest, and the driver
follows the field-proven 0-based convention rather than the doc's 1-based one.
Doc-conformant firmware would search one channel low. Both that and 37777 want a real
Dahua unit in front of them; the Hikvision paths have hardware behind them and the Dahua
ones do not yet.
