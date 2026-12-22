# Netrix

Field multi-tool for CCTV, network, access-control and alarm technicians (Windows).

- Scan and identify devices in detail — brand, model, MAC, serial, firmware, ports
- Find devices on **other IP series** connected to the same switch
- Detect IP/MAC conflicts and rogue DHCP servers
- Camera live view, settings and firmware upgrade (CP Plus, Hikvision, Prama, Dahua, Tapo, ONVIF)
- eSSL / ZKTeco biometric user and admin management
- Sites with encrypted device and app passwords

See [docs/PLAN.md](docs/PLAN.md) for the roadmap.

## Requirements

- Windows 10 (20H1 / 19041) or Windows 11, x64
- .NET 9 SDK to build
- Runs as **Administrator** (required for packet capture and adapter changes)
- Npcap (from Phase 1, for passive discovery)

## Build

```powershell
dotnet build Netrix.sln
dotnet test Netrix.sln
```

Run `src/Netrix.App/bin/Debug/net9.0-windows10.0.19041.0/Netrix.exe` — Windows will ask for Administrator permission.

## Releases

1. Once per PC: `.\tools\new-signing-key.ps1` creates the signing key (`<your profile>\.netrix\release-signing.key`) and writes its public half into the app. Commit that change.
2. Bump `<Version>` in `Directory.Build.props`, then run `.\tools\release.ps1 -Publish`.

Netrix installs only updates signed with that key. If the key is lost, make a new one and install the next release by hand.

## Layout

| Folder | What |
|---|---|
| `src/Netrix.App` | WPF desktop app (UI, view models) |
| `src/Netrix.Core` | Models, networking helpers, brand catalog — no UI |
| `src/Netrix.Data` | SQLite database (EF Core) |
| `tests/Netrix.Tests` | Unit tests |

Data is stored per Windows user in `%LOCALAPPDATA%\Netrix`.

## Licence

Proprietary — see [LICENSE](LICENSE). Open-source projects such as NETworkManager and Angry IP Scanner were used as design references only; no code was copied from them.
