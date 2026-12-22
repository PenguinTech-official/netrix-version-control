# Netrix — Field Technician Multi-Tool: Plan & Recommendations

Status: **Approved 2026-12-20. Phases 1–4 built; see the status notes in section 6.**

## 1. What it is

A Windows desktop tool for CCTV / network / access-control / alarm technicians that:

1. Discovers every device on the wire — **including devices on other IP series/subnets** connected to the same switch.
2. Identifies them in depth: brand, model, MAC, vendor, serial, firmware, open ports, protocol.
3. Detects conflicts: duplicate IPs, duplicate MACs, rogue/second DHCP servers, wrong-subnet and link-local devices.
4. Controls devices: camera live view + settings + firmware upgrade; biometric user/admin management.
5. Organises everything per **site**, with an encrypted vault for device passwords and app passwords.

## 2. Recommended tech stack

| Area | Choice | Why |
|---|---|---|
| App | **C# / .NET 9 + WPF** (MVVM, CommunityToolkit.Mvvm) | Same stack as NETworkManager; .NET 9 SDK already installed here; ZKTeco/eSSL SDK (`zkemkeeper.dll`) is Windows COM — easiest from .NET |
| Raw packets | **SharpPcap + Npcap** | Passive ARP/DHCP/LLDP/CDP/mDNS listening and ARP probing in any subnet — the key to "other series" discovery |
| Camera video | **LibVLCSharp** (RTSP/H.264/H.265) | Robust live view for Hikvision, Dahua, ONVIF and most others |
| Camera control | **ONVIF** (generic) + **Hikvision ISAPI** + **Dahua HTTP API** | ONVIF covers most brands; native APIs give full settings + firmware |
| Biometrics | **ZKTeco SDK (zkemkeeper, TCP 4370)**, later ZK PUSH/ADMS | eSSL is a ZKTeco OEM — same protocol |
| SNMP | Lextm.SharpSnmpLib | Switch port/MAC tables, sysDescr, PoE |
| Storage | **SQLite** (EF Core) | One local file, easy backup |
| Vault | AES-256-GCM per secret, key from **Argon2id(master password)**, optional Windows Hello unlock | Strong at rest; designed for future password-manager plug-in |
| Installer / updates | MSIX or Velopack | Auto-update from GitHub releases |

Alternative if you later want Linux/macOS: Avalonia UI (same C# code, different UI layer). I recommend WPF now because the biometric SDK and Npcap are Windows-first.

## 3. How "other subnet" discovery works (the important part)

Devices on a different IP series but the same switch/L2 network still talk at layer 2. Netrix will combine:

1. **Passive listening (Npcap)** — captures ARP, gratuitous ARP, DHCP, mDNS, SSDP, NetBIOS, LLDP/CDP from *any* IP. Any device that speaks shows up with its IP + MAC, even if you don't know its series.
2. **Vendor broadcast discovery** — the same multicast/broadcast "search tools" use:
   - Hikvision **SADP**, Dahua discovery, ZKTeco UDP search, **ONVIF WS-Discovery** (239.255.255.250:3702), Tuya UDP broadcasts, UPnP/SSDP.
   - These reply regardless of the device's IP, often with model + serial + firmware.
3. **ARP probing of common default ranges** — 192.168.0.x, 192.168.1.x, 192.168.100.x, 10.0.0.x, 172.16.x, plus factory defaults (.64 Hikvision, .108 Dahua, .201 ZKTeco …). ARP works without being in the subnet.
4. **One-click "Reach this subnet"** — temporarily adds a secondary IP (alias) to your adapter (e.g. 192.168.100.250) so you can open/ping/configure the device; removed automatically when you close or switch site. (Needs admin rights — Netrix will ask once.)

## 4. Identification (fingerprinting)

Signals combined into a confidence score:
- MAC OUI (IEEE database, updatable offline file)
- Vendor discovery replies (SADP/Dahua/ZK/ONVIF `GetDeviceInformation` → manufacturer, model, serial, firmware)
- HTTP title / server header, TLS certificate subject, RTSP `Server` header, SSH banner
- SNMP sysDescr / sysObjectID
- Open-port signature (e.g. 8000+554 → Hikvision, 37777 → Dahua, 4370 → ZKTeco, 4444 → Sophos admin)
- **User-editable fingerprint rules file** (YAML) so you can add new brands (Ravoz, local OEMs) without a new release.

## 5. Conflict & problem detection

- Duplicate IP (ARP replies from 2+ MACs) — very common with factory-default cameras
- Duplicate MAC
- Second / rogue DHCP server (DHCP offers from more than one server)
- Devices in a different subnet than the gateway (mis-configured)
- Link-local 169.254.x.x devices (DHCP failed)
- Gateway/DNS mismatch, IP outside DHCP scope (later)

## 6. Device control modules (phased)

| Module | Phase | Features |
|---|---|---|
| Scanner + identification + conflicts | 1 | Above sections, export CSV/Excel |
| Sites & vault | 1 | Sites, device list per site, device passwords, app passwords (Hik-Connect, DMSS, ZKBioTime, Sophos, Fortinet, Tuya…), notes, subnets, encrypted backup/export |
| Cameras / NVR / DVR / XVR | 2 | Live view (main/sub stream), PTZ, snapshot, image/encoding/network/users settings, **firmware upgrade from file** (model check + config backup first), batch IP change, time sync, NVR HDD/channel status |
| Biometrics (ZKTeco / eSSL) | 3 | List users, add/edit/delete user and **admin**, card, password, remote fingerprint/face enrol, copy users between devices, download attendance logs, time sync, clear admin, backup/restore |
| Firewalls (Sophos / Fortinet) | 4 | Identified in the scanner list only (decided 2026-12-20); no firewall page |
| Alarm & IoT (Texecom, Ravoz / Tuya) | 4 | Texecom Premier Elite via SmartCom / ComIP: zones, live walk test, areas and arming, event log, clock, power. Ravoz / Tuya Wi-Fi modules and Zigbee devices: LAN discovery, local keys from the user's Tuya cloud project, local on/off control |
| Tools | 1–2 | Ping/monitor, traceroute, port scan, Wake-on-LAN, subnet calculator, DNS lookup, **NIC IP profile switcher** |
| Reports | — | Dropped: Netrix is for personal use, no customer handover reports |
| Password manager integration | Future | Bitwarden / KeePass via a pluggable `ICredentialProvider` — vault is designed for this now |

**Status (2026-12-20):** Phase 1 scanner, conflicts, temporary IP, sites, encrypted vault and the Tools page (laptop IP profiles, ping, traceroute, port check, DNS lookup, Wake-on-LAN, subnet calculator) are built. Excel export and encrypted backup/restore of all sites and passwords (.nxvault) were added in Phase 3, so Phase 1 is complete.

**Phase 2 status (2026-12-20):** Cameras & NVR page built: drivers for Hikvision/Prama (ISAPI), Dahua/CP Plus (HTTP API) and ONVIF (Tapo and others); device info, channels with online status, storage health, live view (LibVLC, main/sub stream), snapshot, time sync, network change, video encoding, config backup, firmware upgrade with file checks + automatic backup + typed confirmation, reboot, batch time sync and batch IP change. Tested against simulated devices only, not yet on real hardware. PTZ (hold-to-move pad, speed, presets), picture settings (brightness, contrast, saturation, sharpness) and device user management (list, add, change password, delete) were added in Phase 3 for all three drivers. Still to do: IP change by MAC (SADP / Dahua search) for many cameras on one default IP. It is deferred because newer Hikvision firmware needs the SADP password encrypted with a device-specific challenge, and that can't be built safely without a real device to test against.

**Phase 3 status (2026-12-20):** Biometrics page for eSSL/ZKTeco built on ZKTeco's official standalone SDK (zkemkeeper 6.2.4.11), run in a separate 32-bit helper process (Netrix.ZkHelper). Device info and counts, clock sync, restart, user list with editor (name, privilege, password, card, enabled), fingerprint enrolment on the device, clear administrators, copy users and templates between devices with a compatibility check, encrypted user backup/restore (.nxbio), attendance download by date range, export to Excel/CSV, clear logs. The SDK has no redistribution licence, so it is not bundled: Netrix downloads the pinned official files from ZKTeco's GitHub (SHA-256 checked) or takes a folder the user picks, installs them to C:\ProgramData\Netrix\ZKSDK and registers them (also `Netrix.exe --install-zksdk`). Tested against simulated devices and the real SDK with no device attached; not yet on real biometric hardware. Face templates from visible-light face models may not copy between different algorithm versions and then have to be re-enrolled.

**Phase 4 status (2026-12-20):** Alarm & IoT page built.
- **Texecom:** Premier Elite (firmware V4+) over the Texecom Connect protocol through a SmartCom or ComIP (TCP 10001, UDL password):
  - Panel model, firmware, clock sync, mains and battery voltage, keypad display.
  - Every zone with type, area and live state (secure / active / tamper / short, fault, masked, omitted). Zone changes arrive live, and a walk-test view ticks off each detector as it triggers.
  - Areas with full arm, part arm 1-3, disarm and reset (each confirmed first).
  - The stored event log (newest 100) with Excel export, plus live events.
  - The protocol facts come from public Apache-2.0 / MIT projects; Texecom's own specification is under NDA, so arming is the least certain part. **Classic Premier (non-Elite) panels don't support the Connect protocol.**
- **Ravoz / Tuya:**
  - Discovery of Wi-Fi modules and Zigbee hubs on the LAN (UDP 6666/6667/7000).
  - Local keys read once from the user's own Tuya IoT cloud project and stored in the site's vault.
  - Local status and on/off control for protocol 3.1, 3.3, 3.4 and 3.5, including Zigbee devices through their hub.
- **Firewalls:** identification only. FortiGate is recognised by its placeholder web server header, Sophos by its 4444 admin port and MAC vendor, and Texecom SmartCom / ComIP by a lone port 10001.
- **SDK:** the ZKTeco SDK now ships beside Netrix.exe (copied in at build time from this PC's verified copy), and Netrix registers it automatically on a PC where it is missing.
- Tested against simulated panels and devices only.

**UI refresh and Network monitor (2026-12-20):**
- **Compact theme:** 30 px controls, tighter spacing, icons on buttons, one solid accent colour, fixed-width numbers in tables. It follows the baseline-ui rules from the UI Skills catalogue.
- **Loading animations:** a ring spinner inside busy buttons, a radar sweep while scanning or monitoring, a sweeping progress bar, and pulsing online dots. Pages fade in when you switch.
- **Network monitor:**
  - Live bulk ping of IPs, ranges, /22–/32 blocks, scan results or a site's saved devices.
  - A device counts as offline after N misses in a row. It's flagged when it comes back, gets slow, or a different MAC answers at its IP.
  - It's found again after an IP change by sweeping its /24 for its MAC.
  - Shows a 60-ping sparkline, loss, drops and an event feed, with Excel export.
  - The sidebar shows the offline count. The device list is kept between runs.

## 7. Extra recommendations

1. **NIC IP profile switcher** — save "Hikvision default", "Dahua default", "Site X" profiles; one click to change your laptop IP. Saves a lot of time on site.
2. **Batch IP assignment** — assign a range to 20 new cameras that all came as 192.168.1.64.
3. **Default-password audit** for devices *you manage* (flag factory passwords on handover).
4. **Switch port mapping** via SNMP/LLDP — which camera is on which switch port / PoE draw.
5. **Offline-first** — everything works without internet on site; sync/backup is optional later.
6. **Audit log** of changes made to devices (who/when/what) — useful for client disputes.
7. **Licensing care** — NETworkManager is GPL-3.0 and Angry IP Scanner is GPL-2.0. We use them as *design references only* and write our own code, unless you are happy for Netrix to be GPL too. Please confirm.
8. **Safety rails** — firmware upgrade and bulk changes always show a confirm screen, check model match and back up config first.

## 8. Version control

- Repo: https://github.com/PenguinTech-official/netrix-version-control (appears empty or private from this machine).
- Plan: `main` = stable, feature branches per module, PRs for each phase, GitHub Releases for installers.
- Nothing will be pushed until you approve the plan.

## 9. Phases

| Phase | Deliverable |
|---|---|
| 0 | Repo skeleton, solution structure, CI build, UI shell (sidebar, site switcher, theme) |
| 1 | Scanner (all discovery methods), identification, conflicts, sites & vault, basic tools |
| 2 | Cameras: live view, settings, firmware |
| 3 | Biometrics: users/admins, logs, backup |
| 4 | Firewall identification, Texecom alarm, Ravoz / Tuya |
| 5 | Password-manager integration (future) |

## 10. Decisions (confirmed 2026-12-20)

1. **Windows only** — WPF on .NET 9.
2. **Closed source.** NETworkManager / Angry IP Scanner / Vedetta are design references only; no code is copied from them.
3. **Single user** — data stays on the current Windows user's machine (`%LOCALAPPDATA%\Netrix`). No sync server.
4. **Brand priority:** CP Plus (Dahua OEM), Hikvision, Prama (Hikvision OEM) first; then Dahua, Tapo (TP-Link), then others via ONVIF.
   - CP Plus reuses the Dahua protocol family (discovery, HTTP API, port 37777) → one driver serves both, with CP Plus branding detection.
   - Prama reuses Hikvision SADP + ISAPI → one driver serves both.
   - Tapo: ONVIF + RTSP (camera account set in the Tapo app), no SADP-style discovery.
5. **Always runs as Administrator** (`requireAdministrator` manifest) — needed for raw packet capture, ARP probing and adding temporary IPs to adapters.
6. Mockups approved.

7. **Biometric models to support first (Phase 3):** eSSL/ZKTeco X990, X2008, MB20, MB160, K980, K45 Pro, Magnum, Orcus, Face Mars, F22. Most are standalone-SDK devices on TCP 4370; the newer face models must be checked one by one (some only support the PUSH/ADMS protocol).

## 11. Npcap

- The **free Npcap licence does not allow bundling** it inside another product's installer, and the free installer can't run silently. Bundling needs an **Npcap OEM licence** (paid, from the Npcap/Nmap project). Recommended once Netrix is sold or given to other technicians.
- Until then: Netrix works **without** Npcap using ordinary Windows networking (ping, ARP table, SendARP, TCP ports, ONVIF/SADP/Dahua multicast discovery, temporary IPs). If Npcap is installed it adds passive listening and ARP probing of any IP series. The scanner shows whether Npcap is present, with a button that opens the official download page.

## 12. MAC vendor database

- IEEE's `oui.csv` blocks automated downloads, so it is not embedded. The user downloads it once in a browser (Settings → Vendor database → "Get from IEEE") and imports it; it's stored in `%LOCALAPPDATA%\Netrix\oui.csv`. Brand detection still works without it through vendor discovery protocols, HTTP and port fingerprints.

## Light theme, Dashboard and themed popups (2026-12-20)

- Light theme (`Themes/Light.xaml`) replaces the dark one: white cards on a pale blue-grey page, a navy gradient sidebar with a blue pill for the open page, and an own title bar (WindowChrome) with the window buttons top right.
- Pages no longer hard-code colours: status surfaces use theme keys (`InfoBg/Border/Text`, `Warn…`, `Danger…`, `Success…`, `Subtle`, `AccentBorder`, `FaintText`, `Track`).
- New **Dashboard** home page: quick-tool tiles, network overview (device families from the last scan; online/offline from Network monitor), four rings (network health, ping replies, identified devices, free disk), recent activity and the scanned devices. All figures are real; a ring shows "—" until it has data.
- `ActivityLog` keeps the last 100 events (scans, security devices found, IP conflicts, monitor offline/online/IP/MAC changes) in `activity.json`.
- `Views.Dialog` replaces every Windows message box with a themed popup (icon by kind, red button for destructive actions, the app dims behind it); the password prompt uses the same card.

## SpyGlass features and laptop IP fix (2026-12-20)

- **Laptop IP fix:** applying a static profile to an unplugged adapter left DHCP on with no address (netsh half-applies it).
  Connected adapters now use the NetTCPIP cmdlets. Unplugged ones get their saved TCP/IP settings written and the adapter restarted.
  The result is read back before Netrix reports success.
- **IP tools:** new panels:
  - Find stream: RTSP DESCRIBE over each brand's usual paths, then play in LibVLC or take a snapshot.
  - SNMP: v1/v2c get and walk with presets; read-only.
  - Send packet: TCP/UDP send, or listen on a port.
  - Live traffic.
  - Time server: SNTP check.
  - WHOIS / IP info.
  - Ping gains a TCP-port mode.
  - Port check can read what each open port says.
- **Wi-Fi & internet page:**
  - Internet check: link → IP → gateway → DNS → internet → public IP.
  - Quick fixes: flush DNS, renew IP, restart adapter, hosts file, network stack reset.
  - VLAN tag, when the adapter's driver supports it.
  - Nearby Wi-Fi, with the least crowded 2.4 GHz channel.
  - Saved Wi-Fi and their passwords.
  - Routes.
- **Servers page:**
  - DHCP for bench / factory-reset devices.
  - TFTP: firmware recovery and config uploads, with blksize/tsize; file names are kept inside the folder.
  - Syslog on UDP 514.
  - A Windows Firewall rule for Netrix is added only after asking.
- **Scanner:**
  - UPnP/SSDP discovery method: maker, model and serial from the description XML.
  - Drawer actions: Find stream, SNMP and Send packet.

## Phase 6: camera setup and CCTV calculators (2026-12-20)

- **New devices tab (Cameras & NVR):**
  - Lists factory-new devices from the last scan: Hikvision/Prama "not activated" and CP Plus/Dahua "not initialised".
  - Sets one admin password on all of them, then gives each its own IP from a start address, skipping addresses that answer.
  - Several devices on the same factory IP are handled in turns: set up the one that answers, move it, clear the ARP entry, repeat.
  - Adds a temporary IP automatically when the factory IP is on another series.
  - Hikvision/Prama: activated over ISAPI. The RSA challenge is followed by an AES-encrypted password, as SADP does.
  - CP Plus/Dahua: their initialisation encryption isn't published, so Netrix opens the device's own setup page. It logs in once the password is set, then changes the IP.
  - Not yet tried on real factory-new hardware.
- **Check recording (Overview):** searches the last 2 hours of recordings per online channel (Hikvision ISAPI search, Dahua mediaFileFind).
- **Calculators tab:**
  - Storage: cameras, resolution, codec, FPS, bitrate, recording % → TB for N days / days on a disk.
  - Bandwidth against the link speed.
  - PoE switch budget.

## Phase 7: network map, remote-access check and polish (2026-12-20)

- **Network map page:**
  - Reads managed switches over SNMP, read-only, using standard MIBs:
    - IF-MIB: ports, speed, errors.
    - BRIDGE and Q-BRIDGE: MAC table.
    - LLDP-MIB: neighbours.
    - POWER-ETHERNET-MIB: PoE.
  - Shows a front panel of ports and which device is on each port, with names from the scan and offline state from the Network monitor.
  - Labels uplinks and lists devices not seen on any read switch.
  - Unmanaged switches can't be read.
- **Remote access** step in the internet check: traces the first hops to spot carrier NAT (100.64/10, or a private hop deep in a mobile network) or double NAT, and says whether port forwarding can work.
- **Polish:**
  - Dark theme (Settings, restart to apply). All colours now live in Colors.Light.xaml / Colors.Dark.xaml.
  - The window reopens where it was left.
  - Settings backup and restore as a zip; it defaults to a plugged-in USB drive, and so does the vault backup.
- **Not done:**
  - Auto-update: there is no hosting for updates. The repo is private, and putting a token in the app would leak it.
  - Router-specific 4G signal readings: these need the router brands.

## Updates (2026-12-20)

Netrix updates itself from the releases of a **public** GitHub repo (default `PenguinTech-official/netrix-releases`, can be changed in Settings → Updates). The source code stays in the private repo; only the built zip is public.

- At start-up, Netrix quietly checks the latest release. If there is a newer one, the sidebar version card shows "Update x.y.z available".
- Settings → Updates → Install:
  1. Downloads the zip.
  2. Checks it against the release's `.sha256` file and refuses it if they don't match.
  3. Closes Netrix, copies the new files over the install folder, and starts Netrix again. Local-only files such as `zksdk\` are kept.
  - A log is written to `logs\update.log`.
- **To publish a release:**
  1. Bump `<Version>` in `Directory.Build.props`.
  2. Run `tools\release.ps1 -Publish -Notes "what changed"`. This needs `gh` signed in to an account that can write to the release repo.
  - The zip leaves out ZKTeco's SDK and debug symbols. By default it uses the installed .NET 9 Desktop Runtime; `-SelfContained` bundles the runtime instead.

## Field fixes and WatchDog (2026-12-21)

- **CP Plus / Dahua with CGI off:** newer firmware turns off the CGI API and ONVIF by default, and Netrix's requests then time out. Netrix now checks the password through the web page's own JSON-RPC login (`/RPC2_Login`). If the password is right, it says to turn on CGI and ONVIF and where; if it's wrong, it says the password is wrong.
  - HTTPS on port 80 now uses port 443.
  - Connect adds a temporary IP when the device is on another IP series.
- **Scanner drawer:** starts below the window buttons. A click outside it only closes it (that click doesn't also open another device), and leaving the page closes it.
- **Dashboard:** fits the window. The activity and device lists scroll inside their cards.
- **Vault:**
  - The IP field takes ranges (`192.168.1.200-210`), subnets, wildcards and lists. Cameras, Biometrics and Alarm pick the closest matching saved password for the selected device.
  - Row actions are icon buttons.
- **Scanner names:** a NetBIOS name query and reverse DNS now name Windows PCs, NAS boxes and printers.
- **WatchDog page:**
  - ARP sweeps every 15 s to 5 min. Reports new devices, IP changes, a different device on an IP, IP conflicts, the router's MAC changing (possible ARP spoofing), and devices leaving and coming back.
  - The sidebar shows a badge, and alerts also go to the dashboard's recent activity.
  - Optional start with Netrix.

## NVR cameras, CP Plus setup and UI polish (2026-12-22)

- **Theme:** the sidebar site list opens as a navy popup to match the sidebar. On/off options (scanner scan methods and the rest of the app) are toggle switches.
- **Scanner drawer:** redesigned as a floating card with:
  - a tinted header (icon, model, IP and latency pills);
  - a grid of round quick actions;
  - Device and Network info boxes with copy buttons.
  It also closes when you switch pages from the sidebar.
- **Serials:** firmware that leaves the serial out of discovery is covered in two ways. Logging in from Cameras or Biometrics fills in serial, model and firmware in the scanner list. The Dahua probe also reads `SerialNumber`, `DeviceSN` and `SN`.
- **CP Plus / Dahua setup (experimental):**
  - New devices first tries Netrix's own initialisation: `Security.getEncryptInfo`, then `DevInit.account` with the password AES-encrypted under an RSA-wrapped key. It then checks by logging in.
  - If that doesn't work, it falls back to the device's setup page in the browser.
  - When CGI is off, the new IP is set through the web page's RPC (`configManager.setConfig Network`).
  - "Not initialised" also accepts `Init: 0`. A "Show all" switch lists every CP Plus / Hikvision device, for firmware that doesn't report it.
  - Not yet proven on hardware.
- **NVR cameras tab:** lists the IP cameras on each channel with online status, adds a camera to the next free channel (private protocol or ONVIF, or picked from the last scan), and removes one.
  - Hikvision uses ISAPI InputProxy.
  - CP Plus / Dahua uses `LogicDeviceManager` (JSON first, then the older query form). The Dahua side isn't proven on hardware yet.
- **CP Plus firmware upgrade:** if the raw upload fails, it retries as a form upload (as the web page sends it). The error now shows the device's own answer from both tries. Connecting to a Hikvision or CP Plus device over ONVIF now warns that only basic settings are available, and says how to turn on CGI / ISAPI.
