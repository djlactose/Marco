# Marco — Agentless Network Inventory

[![Buy Me a Coffee](https://img.shields.io/badge/☕_Buy_me_a_coffee-djlactose-yellow)](https://buymeacoffee.com/djlactose)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

Marco is a standalone Windows desktop tool for **agentless** discovery and deep hardware/software inventory of
Windows machines on networks you are **authorized to administer**. It scans IP ranges, classifies live devices
(Windows PC/server, printer, network gear, Unix/Linux), and for reachable Windows hosts pulls a detailed
inventory over authenticated WMI/CIM (DCOM) and the remote registry, using credentials you supply. Results show
in a sortable, filterable grid and export to CSV and JSON.

> **Authorization.** This is an administrative tool. Use it only on networks and machines you are authorized to
> manage. It uses only standard, authenticated Windows management interfaces — it never exploits vulnerabilities,
> never guesses or sprays credentials, and only ever uses credentials you explicitly provide.

---

## What it collects

- **Discovery:** liveness (ICMP + TCP fallback), reverse DNS / NBNS naming, ARP MAC + OUI vendor, device type.
- **Inventory (Windows hosts, over WMI/DCOM):** system (make/model/serial/chassis/BIOS/motherboard), OS
  (edition/version/build/arch/install date/uptime), current-or-last logged-on user, CPU(s), memory (total,
  per-module type/speed/form factor such as "DDR4 · 3200 MHz · SODIMM", slots used of total, and the platform
  maximum the firmware reports), storage (physical disks with SSD/HDD/NVMe type, bus, health, SMART, temperature
  and wear where the system exposes them; logical volumes), a best-effort **drive-expansion estimate** (chassis
  type + free board slots + internal disk count — Windows does not report physical bays, so it is always labelled
  an estimate), network adapters (IP/MAC/speed/DHCP/DNS/gateway, Ethernet/Wi-Fi/cellular type, PCI or USB attachment,
  and physical cards that are unplugged or have no IP configuration), and
  **installed software** from the registry uninstall keys (64-bit, 32-bit, per-user), deduplicated to match
  Programs and Features. Software reads use the SMB/Remote-Registry path when available and fall back to
  StdRegProv-over-WMI when it isn't (e.g. over a VPN, or when the Remote Registry service is off). The
  fallback is slower and cannot see key timestamps, so some install dates stay blank.
  - **Updates & servicing:** installed hotfixes, feature release (22H2/24H2…) and full build incl. UBR,
    pending-reboot flags (servicing stack, Windows Update, file renames, computer rename, domain join), WSUS /
    Automatic Updates policy.
  - **Security posture:** antivirus / antispyware / firewall products (Security Center) and Defender status
    (real-time protection, signature age, last scan, tamper protection), firewall profiles, BitLocker per volume,
    TPM version, Secure Boot and UEFI/BIOS, UAC, Remote Desktop + NLA, SMB1 / signing / encryption,
    virtualization-based security (Credential Guard, HVCI), and whether LAPS manages the machine (never the
    password). Everything is read-only, and a value that could not be determined stays blank rather than "off".
  - **Users:** local accounts, members of the local Administrators group, user profiles on disk with last use,
    every interactive / RDP session (not just the console user), per-account last logon.
  - **Services & startup:** Windows services (state, start mode, run-as account, path) with an "automatic but
    stopped" count, startup items, and — off by default — non-Microsoft scheduled tasks.
  - **Peripherals:** monitors with EDID make/model/**serial**/size and connection (HDMI, DisplayPort, DVI, VGA,
    internal; USB-C displays report as DisplayPort), GPUs (VRAM, driver), **PCI/PCIe cards and controllers** (kind,
    PCIe generation and lanes in use vs supported on Windows 10 and later, and whether each looks plugged in or built
    in, which is inferred and says "Likely" because Windows does not report it), printers (with the TCP/IP
    port address), attached USB devices, battery health (full-charge vs design capacity, cycles), ACPI thermal
    zone, and — off by default — the USB storage devices ever connected.
- **Inventory (Linux/Unix hosts, over SSH):** OS (distro/version/kernel/arch), hostname, CPU, memory, storage
  (lsblk + df, with SSD/HDD and NVMe/SATA/USB from ROTA/TRAN), network adapters, current/last login, and
  installed packages (dpkg / rpm / apk). Password auth;
  the runner routes by device type automatically (Windows→WMI, Linux→SSH, printers and network devices→SNMP/IPP).
- **Inventory (printers, over SNMP + IPP):** the standard **Printer MIB / Host Resources MIB** every major brand
  implements (HP, Brother, Canon, Epson, Kyocera, Xerox, Lexmark, Ricoh, Konica Minolta, Sharp…) — make, model,
  serial (with Entity-MIB and HP/Brother private-OID fallbacks), **status** (idle / printing / sleep / down) and
  **error flags** (paper jam, door open, out of paper, low/out of toner, service requested…), **supply levels** for
  every toner / ink / drum / fuser / waste container with percentages where the engine reports them ("some
  remaining" where it only reports a flag, as Brother does), **page counter**, paper trays with fill level, front-panel
  text, alerts and covers, firmware, uptime, location/contact, interfaces and MAC. Over **IPP (port 631, no
  credentials)** it also reads the printer's own **queue** (`queued-job-count` and the pending jobs with user and
  page count), IPP state/reasons, and supply levels as a fallback when SNMP is off — which is the default on newer
  HP FutureSmart firmware. Windows print servers are tied in too: each inventoried Windows host now reports the
  **jobs waiting in each of its print queues**, and the printer's detail shows "Queues on print servers" with those
  counts (linked by the queue's TCP/IP port address).
- **Inventory (switches / APs / NAS, over SNMP):** sysName, description, location, contact, uptime, firmware and
  serial (Entity-MIB), interface table (name, MAC, speed, up/total) — and if the Host Resources MIB says a
  "network device" is really a printer (e.g. an HP with port 9100 closed), it is re-classified and gets the
  printer groups.

SNMP is v1/v2c with a read-only **community string**, entered as a credential of kind *Printer / switch (SNMP)*.
Marco tries `public` by default (every printer ships with it) until you add your own; passwords of Windows/Linux
credentials are never sent as communities. A wrong community gets no reply at all — that is how SNMP works — so
the prerequisite doctor distinguishes "UDP 161 refused" (SNMP switched off on the device) from silence (wrong
community or firewall) and tells you where in the device's web admin to enable it. No dependencies: the SNMP and
IPP clients are hand-written over `UdpClient` / `HttpClient`. Not yet: SNMPv3, IPP over HTTPS, Brother/Epson
private-MIB exact levels.

Each collector can be switched on or off in the left panel ("Inventory collectors"); the choice persists and is
recorded in the run log. Heavier or audit-oriented collectors (scheduled tasks, USB history) default off. Sources
that only exist on some SKUs — Security Center on client Windows, BitLocker on Pro/Enterprise, the Storage
Management classes on Windows 8 / Server 2012 and later — are reported as "not available" notes rather than
failures.

## Beyond a single scan

Marco keeps and reasons about scans, not just runs them:

- **Scan history & compare** — every completed run is auto-saved (gzipped) to the `scans\` folder and listed in
  the left panel. **Compare…** diffs the current grid against an earlier run by serial/MAC (so DHCP churn reads as
  an address change, not a new machine), flagging software added/removed, security posture regressions, new local
  admins, hardware swaps, and — for printers — supplies crossing into low/empty (or replaced) and jams/doors/down
  appearing or clearing; a toner level drifting a few percent is deliberately not a change.
- **Compliance & fleet health** — ~24 opinionated rules over the collected posture (BitLocker, SMB1, firewall,
  RDP+NLA, Secure Boot, TPM 2.0, LAPS, patch age, OS end-of-support, printer supplies above threshold, printer free
  of blocking errors…) give a per-host score and a fleet rollup. Computer rules are *not applicable* to printers
  and vice versa. Null inputs read *unknown*, never *fail*. Extend or retune with your own JSON packs in
  `Marco.Data\compliance\`.
- **Lifecycle / EOL** — a bundled table flags operating systems past or nearing end of support, plus approximate
  hardware age from the BIOS date (refresh with `build\refresh-eol.ps1`).
- **Hardware spec lookup** — a bundled vendor spec-sheet table (Dell OptiPlex/Latitude/Precision/Vostro/PowerEdge,
  HP EliteDesk/ProDesk/Elite/Pro/Z2/EliteBook/ProBook/ZBook, Lenovo ThinkCentre/ThinkStation/ThinkPad, Surface)
  keyed by make + model tells you what the model *line* supports: memory type, slot count, platform maximum, and
  internal drive bays / M.2 slots. Where a model is known, the detail pane and report use the spec-sheet maximum
  (noting the firmware's figure when it differs) and replace the bay *estimate* with a real count — which is also
  how Linux hosts, whose SMBIOS tables need root, get RAM specs. Add or correct models in `hardware-specs.json`
  beside `settings.json` (Marco writes a commented starter file on first run; restart after editing). Entries
  transcribed from vendor manuals are marked "verified" in their `Source`.
- **Known-device baseline** — bless a scan as the set of known devices; later scans flag anything new (a rogue
  Raspberry Pi jumps out), with a *NEW?* state for Wi-Fi MAC randomization that inventory resolves.
- **Prerequisite doctor** — when inventory fails, a per-host "why" with a copy-paste fix, and a fleet rollup
  grouping hosts by cause (firewall, token filtering, Remote Registry, SSH, SNMP switched off / no SNMP response…).
  Emits text only, never runs it.
- **Client profiles** — bundle an engagement's targets, scoped credentials, and report branding; sharable as a
  `.marcoclient.json` that never carries credentials.
- **Per-host actions & Wake-on-LAN** — right-click for RDP/SSH/web-admin/C$/ping (only where the evidence fits),
  and wake asleep hosts by MAC before a scan.
- **Branded assessment report** — one-click client-ready HTML (executive summary, compliance donut, prioritized
  findings, asset appendix plus a hardware table with RAM type/max, disk types and the expansion estimate, a cards and connections table, and a
  printers table with supplies, pages and queue depth); medium-severity advisories flag mechanical internal
  drives, RAM with no headroom and low consumables; empty supplies, jams and down printers are high; print to PDF.
- **Headless CLI** — `Marco.exe scan …` for Task Scheduler (see *Scheduled / headless scans* below).

---

## Finding an installed application

"Which PCs have Acme Reader, and what version?" is a cross-machine question, so it gets its own window —
**Search apps…** in the toolbar, or Ctrl+Shift+F. Type part of the name as it appears in Programs and Features
(case-insensitive substring), optionally narrow by publisher, and optionally filter on version — `< 120` answers
"who is still on an old build". Results are one row per install: machine, address, application, version,
publisher, install date, source and which scan it came from. Double-click a row to jump to that machine.
The hit list exports to CSV and JSON.

Three places to search:

- **Current results** — the machines in the main window. No network traffic.
- **Saved scan history** — every saved run in the scans folder, read from disk one at a time. Answers "who had it
  last month" without rescanning.
- **Scan now** — a real scan of the targets you give it that collects *only* installed software, then searches
  the result. It replaces the main window's results (and asks first), and it is saved to history tagged
  **Software** so it is never mistaken for a full inventory.

Two details that keep the answer honest. Version comparison is numeric and component-wise, and it is lenient about
the junk real version strings carry (`11.0.23.4 (x64)`, `2019.1`, `1.2.3.4-r2`); an entry whose version isn't a
version is *excluded and counted*, not silently dropped. And the summary line reports how many of the machines
searched actually had installed-software data — a host where the collector never ran is not evidence the
application is absent.

SQLite export and AD browse remain planned for later phases.

---

## Portability — one file you can send

Marco publishes as a **single, self-contained `Marco.exe`** (~138 MB) with the .NET runtime embedded. No .NET
install is required on your machine, and **nothing is installed on the targets** (it is agentless). It runs
unelevated (`asInvoker`) — the admin rights it needs live on the *remote* targets, not locally.

Data (settings, logs, the run log, credential profiles, saved scans) is written **portable-first**: to a
`Marco.Data\` folder beside the exe when that location is writable (USB stick, unzipped folder), otherwise to
`%LOCALAPPDATA%\Marco\`. The current location is shown in the app header.

> **Credential profiles do not travel.** Credential profiles are saved automatically (`credentials.dat`),
> encrypted with Windows DPAPI scoped to *your* account. A profile saved on one machine/account will **not**
> decrypt on another — that is the intended security property, not a bug. Re-enter credentials on the new machine.

Scan options (targets, discovery toggles, concurrency, the beta-updates choice) persist in `settings.json` in the
same data folder. Concurrency is capped automatically at what the machine can sustain — derived from its logical
processors and the ephemeral TCP port range, since each in-flight host opens up to 11 TCP probes at once. The cap is
shown beside the box, and an out-of-range value (typed, or loaded from a `settings.json` saved on a bigger machine)
snaps to it.

---

## Build & run

Requires the **.NET 8 SDK**.

```powershell
# Restore, build, test
dotnet test Marco.sln

# Run from source
dotnet run --project Marco.App

# Publish the single portable exe  ->  artifacts\publish\Marco.exe (+ .sha256)
pwsh build\publish.ps1

# Sign it for distribution (see "EDR / code signing" below)
pwsh build\sign.ps1 -CertThumbprint <your-cert-thumbprint>
```

`build\publish.ps1 -NoExtract` produces the multi-file folder variant (exe + WPF native DLLs beside it, no
runtime extraction) instead of the single self-extracting exe.

---

## Using it

1. **Targets** — enter CIDR (`10.0.0.0/24`), ranges (`10.0.0.1-50`), single IPs, or hostnames (one per line, or
   comma/space-separated on a line), or load a host file. Several networks can go in one scan. Expansions over
   65,536 addresses ask for confirmation.
2. **Discovery** — click **Start**. The grid fills as hosts respond, in numeric address order (the **Address**
   column sorts numerically, so 10.0.0.2 comes before 10.0.0.10), with one collapsible section per IP block you
   entered (each CIDR/range; single IPs and hostnames share an "Individual hosts" section) — untick **Group by IP
   block** for a flat list. **Pause** parks new hosts (hosts already mid-probe finish — the status shows how many
   are still "in flight"); **Cancel** stops within about a second and the status reads "Cancelling…" until the last
   in-flight probes have drained. Both also work during inventory.
3. **Credentials** — add one or more credential sets (left panel): Windows (WMI), Linux (SSH) or an SNMP community
   string for printers and network devices. They are tried in order per host; the first that authenticates is
   remembered for that host. With none configured, Marco uses your current session token for Windows hosts and
   the `public` community for printers / network devices. **Test on host** probes a printer over SNMP live.
4. **Inventory** — select a host and **Inventory selected**, or **Inventory alive** for every live host (Windows,
   Linux, printers and network devices each go to their own runner). The detail pane shows the full inventory —
   for a printer: status, supply bars, pages, the printer's queue and jobs, queues on print servers, trays, alerts —
   and the grid's **Printer** column summarises it ("Idle · K 8% · C 80% · 45,210 pages · 5 queued", orange when a
   supply is low, red when the printer needs a person). Per-collector status is listed at the bottom.
5. **Export** — **Export CSV** (a `machines.csv` plus keyed `software.csv` / `disks.csv` / `adapters.csv` / `cards.csv`, and
   `printer-devices.csv` / `printer-supplies.csv` for printers) or
   **Export JSON** (the full nested structure). Exports respect the current filter and include scan metadata
   (including the app version that produced them). **Open scan…** loads a previously exported JSON scan back
   into the grid.
6. **Multiple windows** — open Marco again to scan another network side by side; each window's title shows its
   targets. All windows share the same data folder: `settings.json` is whatever the last-closed window saved,
   credential edits made in one window are picked up by the others before they save, and run-log lines carry the
   writing process's `pid`.

---

## Scheduled / headless scans

The same executable runs a scan from the command line — no window — when the first argument is `scan`:

```
Marco.exe scan --targets <file|token[,token...]> [--out <path.json>]
          [--csv <dir>] [--collectors Name,Name] [--concurrency N]
          [--no-inventory] [--credential-label <label>] [--client <name>]
          [--quiet] [--log <path>]
```

At least one of `--out` / `--csv` is required. `--targets` accepts a host-file path or inline tokens; `--client`
loads a saved client profile's targets and credential scope. The run is also copied into the scan history, so an
interactive Marco sees it. Exit codes: `0` ok, `1` usage error, `2` scan failed, `3` output write failed,
**`4` credentials could not be decrypted**.

**Credentials come from the saved store** (DPAPI, bound to the Windows user who saved them). Marco never accepts a
plaintext password on the command line. This has one hard consequence for Task Scheduler: the task must run **as
that same user, with a stored password** — "Run whether user is logged on or not" *with* the password saved, not
an S4U logon (which cannot unlock the DPAPI key). Exit code `4` means exactly this mismatch.

Create a nightly task (run once, from an elevated prompt, adjusting paths and the account):

```
schtasks /Create /TN "Marco nightly" /SC DAILY /ST 02:00 /RU DOMAIN\svc-marco /RP * ^
  /TR "\"C:\Tools\Marco.exe\" scan --targets \"C:\Tools\targets.txt\" --out \"C:\Tools\scans\nightly.json\" --quiet"
```

The CLI path never touches the auto-update pipeline, so a scheduled scan can never swap the exe under a running
interactive instance.

---

## Target prerequisites

For authenticated inventory, each **target** needs:

| Requirement | Why | Port/Service |
|---|---|---|
| DCOM / WMI reachable | remote WMI queries | TCP **135** + dynamic RPC |
| File & Printer Sharing (SMB) | remote registry session (`IPC$`) | TCP **445** |
| Remote Registry service | installed-software enumeration | service (trigger-started; may be disabled in hardened builds) |
| Windows Firewall rules | allow "Windows Management Instrumentation (WMI)" and "Remote Event Log Management" | — |

## Credentials & the two classic gotchas

- **Cross-domain / workgroup — `runas /netonly`.** To supply different network credentials than your logon
  without joining the domain, launch Marco with:
  ```
  runas /netonly /user:TARGETDOMAIN\admin "C:\path\to\Marco.exe"
  ```
  Then choose *current session token* (no credential set), or add explicit sets in the UI.

- **Local admin denied over the network — `LocalAccountTokenFilterPolicy`.** Using a **local** administrator
  account (not a domain account), WMI/registry access can be denied even with correct credentials, because UAC
  remote token filtering strips the admin token over the network. Marco detects this case and tells you exactly
  this. Fix on the **target**:
  ```
  reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System `
    /v LocalAccountTokenFilterPolicy /t REG_DWORD /d 1 /f
  ```
  (Or use a domain account, which is not subject to this filtering.)

---

## Releases, versioning & auto-update

Releases are built by GitHub Actions from two branches:

- **`develop` → beta pre-releases.** Every push publishes a pre-release tagged `vX.Y.Z-beta.N` (N = the CI run
  number). Only the newest five betas are kept.
- **`main` → stable releases.** A push publishes a release tagged with the `<Version>` from
  `Directory.Build.props` — the single source of truth for Marco's version. The workflow refuses to re-release
  an existing tag, so bump `<Version>` on develop right after each stable release.

Each release carries `Marco.exe`, its `Marco.exe.sha256`, and a **build provenance attestation** — anyone can
verify an exe traces to this repository's CI with `gh attestation verify Marco.exe --repo djlactose/Marco`.

**Auto-update.** On launch (and every 12 hours) Marco checks GitHub Releases. When a newer version exists it
**asks** — a dialog names the version and offers to download and install it now (if a scan is running, the
question waits until it finishes). *Yes* downloads the exe with progress in the header, verifies its SHA-256
against the published checksum, swaps it in and restarts Marco. *No* leaves a header link ("Update vX available
— download and install") for later and asks again at the next launch; a background check never asks twice for the
same version in one session, while **Check for updates now** always does. Nothing is downloaded until you say
yes; a download that completed but wasn't applied (Marco was closed first) is applied automatically at the next
launch. A failed update rolls back automatically (crash-loop sentinel + the kept `.old` exe), and every step is
recorded in the run log. The **Include beta (pre-release) updates** checkbox (left panel, "About & updates")
selects the channel; by default a beta build follows betas and a stable build follows stable. Set the environment
variable **`MARCO_NO_UPDATE=1`** to disable the updater entirely (e.g. via GPO/SCCM for managed fleets).

With several Marco windows open, the steps that touch the exe (apply at startup, rollback, "restart to apply")
are serialised across windows through a short-lived gate, and only one window downloads a given release (the
others report "another Marco window is downloading this update" and pick up the staged file on their next
check). After one window applies an update, a window still running the previous version keeps running from
`Marco.exe.old` until it is closed; its "restart to apply" link then says the update was applied elsewhere.

---

## EDR / code signing

An unsigned executable that prompts for admin credentials and sweeps a subnet is, behaviorally, indistinguishable
from malware — EDR products will quarantine it, and single-file .NET self-extraction is itself a common heuristic
trigger. **Sign the release** (`build\sign.ps1`, timestamped) with a certificate from a reputable CA. Each release
ships a `Marco.exe.sha256` for verification. If your org's tooling still flags the signed binary, add an EDR
exclusion for it by path/hash.

CI builds are currently **unsigned**: the release workflows contain a dormant signing step that activates when
the `CODESIGN_PFX_B64` / `CODESIGN_PFX_PASSWORD` repository secrets are added (base64-encoded PFX + password).
Once the project has published releases, [SignPath Foundation](https://signpath.org) offers free Authenticode
signing for open-source projects and is the intended path to signed CI builds. Until then, the SHA-256 checksums
and provenance attestations are the verification story.

---

## Security posture

- Authenticated access only. No exploitation, no credential guessing/spraying, no brute force.
- No agents, no persistence, no data exfiltration — inventory data is read and displayed locally.
- Credentials live in memory as `SecureString`, are persisted only under DPAPI (your account) if you opt in, and
  are **never** written to disk in plaintext, to logs, or to exports.
- Outbound (internet) calls: on launch and every 12 hours Marco checks
  `api.github.com/repos/djlactose/Marco` for a newer release over HTTPS and, when one exists, downloads it from
  GitHub and verifies it against the published SHA-256 before it is ever run. **No scan or inventory data is
  sent anywhere** — the request carries only a `Marco/<version>` user agent. Failures are silent (logged to the
  run log) so blocked networks lose nothing. Set `MARCO_NO_UPDATE=1` to disable all outbound calls.
- A local **run log** (`Marco.Data\logs\runlog.jsonl`) records targets, timestamps, operator, and success/failure
  counts for access attribution — never credentials. For each inventoried host it also records how long the
  connection and each collector took, and how the registry was read (`smb`, `local`, or the slower `wmi` fallback), so
  a slow host can be explained afterwards.

---

## Project layout

```
Marco.Core/         domain model, ScanController, InventoryRunner, auto-update pipeline, all interfaces (BCL only)
Marco.Discovery/    liveness, DNS/NBNS naming, ARP, OUI table, device classifier
Marco.Inventory/    IWmiSession (System.Management), collectors, remote registry
Marco.Credentials/  credential sets, DPAPI persistence, per-host mapping
Marco.Export/       CSV / JSON writers + reopenable scan document
Marco.App/          WPF UI (MVVM)
Marco.Tests/        xUnit
build/              publish.ps1, sign.ps1, refresh-oui.ps1
.github/            CI: PR tests, beta releases (develop), stable releases (main), dependabot
```
