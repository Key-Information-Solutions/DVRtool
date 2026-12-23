# Site data, the site server and door groups

*2026-12-15. Engine in `src/DVRTool.Core/Site/`, server in `src/DVRTool.Server/`, CLI verbs
`dvrtool site …` and `dvrtool server …`, GUI in `MainWindow.Site.cs`, `MainWindow.DoorGroups.cs`,
`MainWindow.Access.cs`, `MainWindow.Home.cs` and `SiteServerWindow`.*

## 1. The problem this solves

A Hikvision door panel stores a credential as **a fob number, a list of door numbers and a validity
window**. It stores no person's name, no door name and no idea of a "group" — iVMS-4200 keeps all of
that in its own database, on the one PC it is installed on. The moment a second computer needs to
manage the doors, it has fob numbers and nothing else.

DVRTool keeps that missing information itself, in one document called the **site data**:

| In the site data | Example |
|---|---|
| People and their fobs | *Alex Rivera — fob 1002003* |
| Door panels and what people call them | *Main building (192.0.2.221), 4 doors* |
| Door names | *Main building, door 3 = "Server room"* |
| Door groups: a set of doors, and who is in it | *Office staff → Front door + Staff entrance* |

The site data lives in one of two places:

* **This computer** (the default): `%LOCALAPPDATA%\DVRTool\site-data.json`. Nothing to set up; other
  computers do not see it.
* **A site server**: one always-on PC at the site runs the *DVRTool Site Server* Windows service, and
  every workstation that is *paired* with it reads and saves the same document.

Both are the same code path (`ISiteStore`: `LocalSiteStore`, `RemoteSiteStore`); the pages never know
which one they are talking to, only whether it can be written right now.

**The server never talks to a door panel and holds no device password.** It stores what the panels
cannot. Each workstation still reads and writes the panels itself, with its own saved panel
credentials — so a workstation that should manage doors needs the door panels saved on it
(*Add a door panel…*), exactly as before.

## 2. Setting it up

### From the app

*Home → Site server…* (also on both door pages).

1. On the PC that will be the server: **Make this computer the site server…**. Windows asks for
   administrator approval once; DVRTool installs the service, pairs this computer with it, and
   offers to upload the names this computer already holds.
2. Still on the server PC: type the other computer's name under **Add another computer** and press
   **Create a pairing code…** (administrator approval again). Copy the code.
3. On the other computer: *Home → Site server…*, paste the code, **Connect**.

Each computer gets **its own** code. Tick *Look only* for a computer that should see names and groups
but not change them.

### From the command line (same thing, scriptable)

```
dvrtool server install --site-name "Main office"     # elevated, on the server PC
dvrtool server pair --name "Front desk"              # elevated; prints a DVRTOOL-SITE-1.… code
dvrtool site connect                                 # on the workstation; asks for the code
dvrtool site push                                    # optional: upload this PC's local names
dvrtool site status
dvrtool server keys | revoke --name "Front desk" | status | uninstall
```

`dvrtool server run --bind 127.0.0.1 --port 47999 --data-dir <dir>` runs it in a console instead of
as a service, for testing; `--bind` keeps it off the network.

The install is done by the CLI rather than by the MSI because it is optional (one machine per site)
and the service is just `dvrtool.exe server run`. The MSI's part is to **stop the service before
replacing files and start it again afterwards** (`ServiceControl` + `dvrtool setup post-install`),
and to remove it on uninstall (`setup pre-uninstall`) — the data folder is never deleted. The
automatic updater does not count the service as "DVRTool is in use".

## 3. What is on disk, and where

| What | Where |
|---|---|
| Local site data (no server) | `%LOCALAPPDATA%\DVRTool\site-data.json` |
| This computer's pairing (server URL, certificate fingerprint, DPAPI-protected key) | `%APPDATA%\DVRTool\site-server.json` |
| Last copy read from the server (for offline viewing) | `%LOCALAPPDATA%\DVRTool\site-cache.json` |
| Server: site data, last 200 revisions, keys, certificate, log | `C:\ProgramData\DVRTool\site-server\` (administrators, SYSTEM and the service only) |

`DVRTOOL_PROFILE_DIR=<dir>` moves every per-user file of both front ends under `<dir>\roaming` and
`<dir>\local` (`AppProfile` in Core). It exists for demos and tests — a clean profile that cannot
touch real devices — and is **not** honoured by the updater or the downloaded SDK.

Back the server up by copying its data folder, or `dvrtool site export --out site.json` from any
paired workstation.

## 4. How the server is secured

* **HTTPS only**, on port **47601** by default, with a self-signed certificate the server makes on
  first run. A pairing code carries that certificate's SHA-256 fingerprint and the workstation
  **pins** it: nothing else is trusted, and no certificate authority is involved.
* **One key per workstation.** The pairing code *is* the key (plus the server's address and
  fingerprint), so it is handled like a password. The server stores only a SHA-256 hash of each key;
  the workstation stores its key DPAPI-protected. `server revoke` cuts off one computer alone.
* **Roles**: `edit`, or `read` (*Look only*). A read-only computer can see names and groups and can
  neither change them nor use **Apply to panels**.
* **Optimistic concurrency.** A save names the revision it was built from (`If-Match`); if another
  workstation saved first, the client re-reads, re-applies the *change* (not its stale copy) and
  tries again. Two people renaming different doors at once both win.
* The service runs as **LocalService**, with write access to its one folder. The installer adds one
  inbound firewall rule for the port.
* It is designed for a **LAN**. Do not forward the port to the internet.

## 5. When the server is away

The pages keep working from the copy this computer saved last, **read-only**, and a red line at the
top of each door page says so. A name typed into a stale copy would be lost or would overwrite a
newer one, and doors applied from stale groups could hand back access somebody was taken out of — so
editing and **Apply to panels** are switched off until the server answers again. The next action
re-checks, so nothing needs to be restarted.

## 6. Door groups

*Door groups* page (`DoorGroupPlan` in Core is the arithmetic; it is pure and tested).

1. **Groups** — New…, Rename…, Delete.
2. **Doors** — every known panel with a tick box per door. The pencil names a door, *Rename…* names a
   panel, **−/+** corrects how many doors a panel drives. Saved door panels appear here on their own.
3. **People** — *Add people…* picks from the names DVRTool already has; *New person…* takes a name
   and the number printed on a fob.
4. **Check against the door panels** — *Compare with panels* reads every saved panel and lists every
   difference; **Apply to panels…** writes them.

Nothing on this page reaches a door until **Apply to panels…**. Apply re-reads the site data and
every saved panel, rebuilds the plan from that fresh read, shows a confirmation that defaults to
**No** and lists the changes that *close* a door first, re-checks each panel's serial number on the
write connection, **reads each card once more and skips any that changed since the comparison**
(`DoorChange.MovedSince` — a fob somebody revoked from another computer while the dialog was open
is not switched back on), writes, **reads every card back**, and then shows what is still
different.

### The rules

* **Only people who are in at least one group are managed.** A fob nobody has put in a group is never
  written. That is what makes it safe to start using groups on a site that was set up in iVMS:
  nothing changes for a person until somebody deliberately puts them in a group.
* **For a person who is in a group, the groups are the whole truth.** Doors they hold that none of
  their groups lists are taken away — on every panel that was read. The confirmation counts these.
* **Taking somebody out of their last group does not take their doors away** — it stops managing
  them. The page says so at that moment. To remove access, open the person on *Door codes &
  fobs* and press **Take away all access…** (or **Turn off a fob or code…** for one number).
  (This is the Door groups page. The Person window no longer saves that state: unticking every
  group there asks whether to delete the person — §7.)
* **Revoking a fob that belongs to a group member also takes the fob off their name** — from the
  app's *Revoke…* and from `dvrtool access revoke` alike (`SiteData.WithFobRevoked`) — so the next
  Apply does not hand it back. If the site data cannot be written at that moment (server away, or a
  look-only computer) the panels are still written and both front ends say, loudly, that the name
  still has to come off. They keep their place in the groups for a replacement fob: open them,
  add the new fob and Save.
* **A panel that could not be read gets no write** — no grant and no revoke — and is named as
  PARTIAL. "In step" is never concluded from a failed read. A panel with doors in a group that is
  not saved on this computer is reported the same way.
* **When no panel answers, nothing is saved** (`AccessRoster.NoneAnswered`, 2026-12-23): a Person
  Save, a delete, *Turn off a fob or code…* and Apply all stop with the reason, and the site data
  keeps what it had. Until then an empty read counted as "no change needed": on a workstation with
  no Hikvision SDK a new person was saved into their group with no code on any panel, and deletes
  took the names off codes that went on opening the door. When only some panels answered and those
  need no change, a Person Save asks first and defaults to No. A workstation without the SDK says
  so on the Door codes & fobs page, with a **Get SDK…** button beside it.
* **A fob whose end date has passed is reported and left alone** — and, when it is live on no panel,
  it is not issued afresh on a panel that does not hold it. Renewing access somebody set to end is a
  decision, not a side effect.
* **A new card copies its validity window from the same fob on another panel**, so a person's fob
  ends on the same day everywhere; a credential new to every panel (a second fob, a door code)
  takes the end date of the person's other credentials, starting now; with none to copy it runs ten years from now
  (`AccessProvisioner.DefaultValidity`). An existing card is written back as it was read, with only
  its doors changed.

### Starting on a site that already has fobs

*Suggest groups from the panels…* reads the panels and offers one group per distinct set of doors
that fobs hold today, with those fob-holders in it. Groups made this way describe the site exactly
as it is, so Compare should report no differences; rename them afterwards. It refuses when any panel
could not be read (a group made from half of somebody's doors would take the other half away), and
an unnamed fob becomes a person called "Fob 12345" until somebody opens it and types the name.

### Bringing the iVMS groups over

`dvrtool access import-groups --policy access-control-policy.json [--rename Employes=Employees] [--force]`
(`IvmsGroupImport` in Core, pure and tested) turns the iVMS policy's groups into door groups in the
site data — this computer's, or the site server's when paired. It reads every panel (`--panels` /
`OCB_PANELS`, as the other `access` verbs) and **never writes one**:

* Each policy group becomes a group of the same name (or its `--rename`), with the policy's doors;
  one that already exists by either name is updated in place, keeping its id. Door names are filled
  in from iVMS (the `_ocbN` suffix and stray spaces removed) only where none is recorded, and panels
  are registered and named as iVMS named them.
* **A member goes in only when the site data knows them by name, holds a fob for them, and that fob
  is live on a panel today.** The policy is known to keep people who left; making them members
  would give their doors back on the next Apply. Everyone left out is listed with the reason.
* The group's membership becomes exactly those live members; groups the policy does not name are
  untouched.
* It refuses if any panel is unreadable or a policy door's panel was not read.
* It prints what **Apply to panels** would then do — on a faithful import, nothing — and saves only
  with `--force`. Schedules are not carried: a non-24/7 iVMS group gets a note saying so.

## 7. Door codes & fobs — one line per person

The old Access tab, made **person-centric** on 2026-12-16 (`PersonAccess` / `PersonEdit` in Core,
`MainWindow.People.cs` + `PersonWindow` in the app). A person carries any number of credentials —
NFC fobs and keypad door codes alike, since a panel holds both as the same thing, a card number —
and the page shows **one line per person**, not one line per fob per panel:

| Column | From |
|---|---|
| Name, Groups | the site data |
| Fobs and codes | every number on the person, spelled as the panels spell it where they hold it |
| Doors they open | the union over all their credentials, panel by panel, with door names |
| Works | `yes`, `partly` (one credential works, another that a panel holds does not), `no — turned off`, `ended`, `not on a panel` |
| Until | the earliest end date among the credentials that work |

A fob nobody has named is a line of its own after the people. **The panels are read by themselves
the first time the page is opened in a session** (2026-12-16, `AutoLoadRosterOnFirstOpen`, only when a
panel is saved); while that read runs, the lines the site data already knows say *Loading doors…* in
the Doors and Works columns. Every read or write the page makes (save, delete, turn off, Door groups
Compare/Apply, the iVMS import) re-reads the panels and redraws, so *Load fobs* is only for a change
made somewhere else. Before any read the list is the site data alone, which still carries leavers. People with no group and no
credential on any panel read (leavers an iVMS import brought along) are hidden unless *Show people
with no access* is ticked.

**Double-click a person** (or *Open…*), or press **Add person…**, for the **Person window**: name,
fobs and door codes (Add / Remove…), and a checkbox per door group with the doors it opens. A line
under the groups says what Save will do: in a group, their credentials open exactly the ticked
groups' doors; in no group, DVRTool leaves their doors alone (a credential added then opens nothing).

**Changing a number** (2026-12-16) — the usual reason to open somebody is a new door code. Select the
number and press **Change…** (or double-click it), type the new digits in the box above the list and
press Enter (Esc or *Don't change* leaves it). There is no *turn it off at the doors?* question: the
old number goes into the turn-off list and the new one into `PersonEdit.Replaces` (new → old; a
number changed twice still replaces the original, and changing it back undoes the swap). On Save
`DoorGroupPlan.ForPerson(…, replaces)` gives the new number the old one's **dates**, and its doors
from the groups for a person in a group — so a group ticked or unticked in the same save is honoured
— or, for somebody in no group, exactly the doors the old card opens on each panel. Grants come
before the old number's revokes, so a write that stops part way leaves a working code. An old number
that has ended is not renewed by changing its digits (a note says so). The save question shows one
line per panel, `1234 → 5678 on Office: the new number opens "Front door"; 1234 is turned off`, and
counts only doors really gained or lost — a plain swap reports none.

**Save** is the door-group Apply narrowed to that one person (`DoorGroupPlan.ForPerson`):

1. The edit is checked against the site data first (digits only, at most 20; a number already on
   somebody else is refused with their name).
2. A **new person whose name matches one existing person** (names compared as imports compare them)
   asks *same person?* — Yes adds the credentials and groups to them, so nobody becomes two people.
3. **No group ticked** (2026-12-16, on a site that has groups): a **new** person is not saved — an OK
   box says to select at least one group and the window stays open, edits intact, with *No groups
   selected, nothing to save.* in red. A person who **was in a group** would lose every door, so Save
   asks the delete question instead (below, opened with that reason, Yes / No); No returns to the
   window with nothing saved. An existing person who was never in a group, and any person on a site
   with no groups, still saves straight to the site data.
4. Otherwise every saved panel is read, and a default-No question lists only what changes: one line
   per fob and panel (a change that both revokes and adds puts the two on their own lines, the revoke
   first), then a count line only when a door is revoked. No = nothing saved, the window stays open
   with the edits.
5. Yes = the site data is saved, then each card is written exactly as Apply writes it (identity
   re-checked on the write connection, `MovedSince`, read back) and the list is re-read. Nobody
   else's card is part of it — fixing other people stays with *Apply to panels*.

**Remove…** on a credential asks whether to **turn it off at the doors too** (Yes: revoked on every
panel where it works, in the Save question) or only take it off the name. **Take away all access…**
turns every credential of the person off everywhere and takes them out of all groups; the numbers
stay on their name so a found fob can still be put to a name.

**Deleting people** (2026-12-16, `PersonRemoval` in Core, `MainWindow.People.cs`,
`RemovePeopleWindow`): right-click a line → *Edit…* / *Delete…*, or the Delete key, or *Delete
person…* in the Person window. With several lines picked (Ctrl/Shift-click) the menu offers only
*Delete N…* — there is no bulk edit. Every saved panel is read afresh, then the question names the
person (or lists *Name - code1, code2* per line, scrollable) and every number that stops working;
only **Confirm** goes ahead — Cancel, Enter, Esc and the X all cancel. Each fob is revoked wherever it
is still switched on (same write path as Apply: identity re-check, `MovedSince`, read back), and only
then are the people taken out of the site data — **except anybody whose revoke did not take**, who
stays listed so a fob that still opens a door keeps its name. A panel that could not be read gets no
write and is named in red in the question. An unnamed fob line can be deleted too (= turned off
everywhere). With no panels saved on the computer the names alone are removed, and the question says
in red that nothing is turned off. Unlike *Take away all access…*, the name and fobs are gone afterwards.

**Turn off a fob or code…** revokes one number by itself, gated as *Revoke…* always was. The iVMS
import and one-off panel addresses are in two expanders at the bottom; an import lands in the site
data, so on a shared site one import serves every computer.

Not exercised against a real panel yet: a Person-window save that writes, or a delete that revokes
(verified on a scratch profile with no panels: list, open, add a code, same-person merge, save without
panels; right-click Edit/Delete, multi-select Delete N, the single and multi questions, X/Esc cancel,
Confirm removing from the site file; and with an unroutable fake panel: auto-load on first open,
*Loading doors…*, the PARTIAL warning).

The identity map file (`identity-map.json`) is still written as a mirror of the names, for scripts
that read it; the site data is the source.

## 8. Home, and the first line of every page

Every page starts with one grey line that says what the page is for and what to press first.

Home is the first tab. *Cameras*: Live view, Recording playback & download, Camera users. *Access control*:
Door codes & fobs, Door groups. *Setup & maintenance*: Add a device, Storage & retention, Camera
settings, Recorder settings, IP filter, Site server, Updates & about. Each tile selects a tab or
opens a dialog that is also reachable elsewhere — nothing lives only on Home.

## 9. Known limits

* **One site per profile.** A technician's workstation that holds several customers' panels pools
  them in one local site-data file. Pair with the customer's site server, or give each customer its
  own profile with `DVRTOOL_PROFILE_DIR`.
* Door groups are edited in the GUI. The CLI's one groups verb is `dvrtool access import-groups`
  (below); `dvrtool site export` reads them. The older `access onboard | offboard | reconcile`
  verbs still work from the policy file and are independent of door groups.
* Groups carry doors, not schedules: every grant is on the panel's 24×7 plan.
* `dvrtool server status | keys | pair` need an administrator prompt: the data folder is closed to
  everybody else, and from an ordinary prompt they say so (status still reports the service).
* The firewall rule is for every network profile, since a workgroup PC's office network is as often
  "Public" as "Private". What keeps strangers out is the key and the pinned certificate, not the
  rule.

### What has been run for real

On a Windows 11 workstation, 2026-12-15, with the installed app under a scratch profile:

* **Home → Site server… → Make this computer the site server…**: one consent prompt, then the
  service existed (LocalService, automatic delayed start, restarts itself after a failure), the
  firewall rule existed (inbound TCP 47601, this program only), the data folder was closed to an
  ordinary user (SYSTEM and Administrators full, LocalService modify), this computer was paired,
  and the names it already had were sent up. About 20 seconds, prompt included.
* **Create a pairing code…**: a second consent prompt, a code on screen, and a second profile that
  joined with it and read the same people, groups and door names.
* Requests with no key or a wrong key got 401 and a "refused" line in `server.log`; plain HTTP got
  no answer.
* **An upgrade installed over the running service**: the installer stopped it, swapped the files
  and `setup post-install` started it again on the new build — unreachable for about 10 seconds, no
  reboot, no file left in use, and the data, the keys and the certificate byte-identical, so the
  paired computers carried on without pairing again.
* **An uninstall with the service running** removed the service and the firewall rule and kept the
  data folder.

**Not yet exercised live:** **Apply to panels** and *Suggest groups* against a real panel; a second
physical computer across the LAN (name resolution and the firewall rule doing their job); a
look-only pairing made from the window; `server revoke` and `server uninstall` by hand; a declined
consent prompt. Verified separately: the planner's rules in unit tests, and the offline copy, the
disconnect and GUI edits over loopback.
