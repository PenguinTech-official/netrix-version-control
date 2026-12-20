# Third-party software in Netrix

Netrix is proprietary software by PenguinTech. It uses the open-source components below, each under its own licence.

| Component | Licence | Use |
|---|---|---|
| LibVLC (VideoLAN.LibVLC.Windows) | LGPL-2.1-or-later | Live video (RTSP) |
| LibVLCSharp, LibVLCSharp.WPF | LGPL-2.1-or-later | .NET wrapper for LibVLC |
| SharpPcap | MIT | Packet capture through Npcap |
| PacketDotNet | MPL-2.0 | Packet parsing |
| CommunityToolkit.Mvvm | MIT | MVVM helpers |
| Microsoft.EntityFrameworkCore.Sqlite, Microsoft.Extensions.* | MIT | Database and app hosting |
| Konscious.Security.Cryptography.Argon2 | MIT | Vault key derivation |
| System.Text.Json (in the ZKTeco helper) | MIT | Helper messages |

## LGPL components (LibVLC, LibVLCSharp)

LibVLC and LibVLCSharp are used unmodified and are loaded as separate DLLs (`libvlc.dll`, `libvlccore.dll`, the `plugins` folder and `LibVLCSharp*.dll`) next to `Netrix.exe`. You may replace them with your own compatible build. Source code: https://code.videolan.org/videolan/vlc and https://code.videolan.org/videolan/LibVLCSharp. Licence text: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

## Not included

**ZKTeco Standalone SDK (zkemkeeper).** Not in the source repository: ZKTeco publishes it without a redistribution licence. Netrix is built for personal use, so a local build copies this PC's verified copy into `zksdk\` beside Netrix.exe and registers it automatically where it is missing. Otherwise Netrix downloads ZKTeco's official 32-bit SDK (version 6.2.4.11) from https://github.com/ZKTeco/Standalone-SDK, pinned to one commit and checked file by file with SHA-256, or installs one the user provides; it then registers it on that PC. Netrix runs it in a separate 32-bit helper (`zkhelper\Netrix.ZkHelper.exe`).

## Protocol references (no code used)

The Texecom Connect and Tuya LAN clients were written for Netrix. Protocol facts (frame layouts, command numbers, field meanings) came from reading these public projects; none of their code is included:
- texecom-connect by Joseph Heenan and contributors (Apache-2.0) and ha-texecom (MIT), for the Texecom Connect protocol.
- tinytuya by Jason Cox and contributors (MIT), for the Tuya LAN protocol and cloud API.

Npcap is not bundled. Its free licence does not allow redistribution; users install it from https://npcap.com.
