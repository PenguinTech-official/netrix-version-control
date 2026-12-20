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

## LGPL components (LibVLC, LibVLCSharp)

LibVLC and LibVLCSharp are used unmodified and are loaded as separate DLLs (`libvlc.dll`, `libvlccore.dll`, the `plugins` folder and `LibVLCSharp*.dll`) next to `Netrix.exe`. You may replace them with your own compatible build. Source code: https://code.videolan.org/videolan/vlc and https://code.videolan.org/videolan/LibVLCSharp. Licence text: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

## Not included

Npcap is not bundled. Its free licence does not allow redistribution; users install it from https://npcap.com.
