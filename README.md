# PlayFlow

A music player for Windows 10 Mobile that plays the music library of your own Plex Media Server or Jellyfin server, with downloads for offline listening and a built-in WireGuard tunnel for reaching the server away from home. Built and used on a Lumia 950 XL (ARM, Windows 10 Mobile 15063–15254).

PlayFlow (formerly PlxFlow) is an unofficial, independent client. It is not affiliated with, endorsed by or supported by Plex, Inc. or the Jellyfin project. "Plex" is a trademark of Plex, Inc.

> [!WARNING]
> **Protect your hearing.** A USB DAC can be much louder than the phone's own headphone output at the same volume setting, and Bluetooth LDAC has its own volume in the app's settings, separate from the phone's volume buttons. Either can be much louder than you expect. Check the volume before you put on headphones or earphones. If you are not sure how loud they will be, the first time you play through them keep them away from your ears: start a song, set a low volume, then put them on and raise it slowly.

## Features

- Sign-in with a link code: the phone shows four characters, you enter them at `plex.tv/link` on another device. No password is typed into the app.
- Jellyfin: sign in with the server's address, user name and password. Only the access key the server returns is kept, not the password.
- Several servers, Plex or Jellyfin, listed in Settings: tap one to switch, or add another. Each keeps its own downloads, local playlists and last session.
- Finds your Plex server by itself and uses the most direct connection that answers: local network, remote, or relay.
- Albums, artists, songs and playlists with artwork. Search finds albums by title or artist, and songs by title, artist or album.
- Plays the original file (FLAC, MP3, AAC, ALAC) at its full bit depth and sample rate. A format the phone cannot decode, such as DTS, is converted to FLAC on the fly, not to lossy MP3.
- Shows each track's quality — bit depth, sample rate and bitrate — and the output device with the exact format it is receiving.
- Exclusive, bit-perfect output on the desktop where Windows allows it; the phone plays through the shared mixer (Windows 10 Mobile does not allow exclusive mode). On an interop-unlocked phone, an optional setting matches a USB DAC's output format to the track's native rate.
- LDAC to Bluetooth headphones, up to 24-bit / 96 kHz: on an interop-unlocked phone through a USB Bluetooth adapter on a hub, with search, pairing, connect, unpair and its own volume in settings, and playback that continues with the screen off; on a PC through the LdacCast program. See [LDAC over a USB Bluetooth adapter](#ldac-over-a-usb-bluetooth-adapter).
- Cast to a Chromecast or Google TV (the TV streams from the server itself), or play to an AirPlay speaker or receiver: classic AirPlay, and AirPlay 2 with PTP timing for receivers that need it, such as Samsung soundbars. AirPlay is always 16-bit / 44.1 kHz ALAC; the phone converts hi-res tracks.
- A parametric EQ with several profiles, imported from an AutoEq file or pasted as text. It applies to FLAC files, in every output path (the phone's mixer, exclusive output, LDAC).
- An optional hi-res check button on the now-playing screen, which tells whether a song is genuine hi-res or upsampled from CD or 48 kHz audio.
- Playlists kept on the phone, shared to another phone as a QR code (Lists → Scan a shared playlist; both must use the same server).
- A queue on the phone with shuffle, repeat, seek and background playback with lock-screen controls. The **+** on any song, album, playlist or artist adds it to the end of the queue.
- Offline downloads: a whole album or playlist, or single songs. Saved music plays from the phone, and when the server is out of reach the library shows what is saved.
- A built-in WireGuard tunnel, to reach a server at home without a system VPN or Plex remote access.
- Reopens paused on the last song and position you were at.
- A live tile with the song playing, its cover, title and artist.
- Cover flow in landscape.
- Three accent colours.
- A privacy notice in Settings → About: the app collects nothing itself, and talks only to your servers (and plex.tv for Plex sign-in).

## Screenshots

<p>
  <img src="docs/screenshots/now-playing.png" width="230" alt="Now playing with LDAC and hi-res check">
  <img src="docs/screenshots/search.png" width="230" alt="Album search by artist name">
  <img src="docs/screenshots/artist.png" width="230" alt="Artist with albums">
</p>
<p>
  <img src="docs/screenshots/playlists.png" width="230" alt="Playlists">
  <img src="docs/screenshots/queue.png" width="230" alt="Queue with the playing track marked">
  <img src="docs/screenshots/ldac-settings.png" width="230" alt="LDAC over USB Bluetooth adapter settings">
</p>
<p>
  <img src="docs/screenshots/usb-dac-playing.png" width="230" alt="Playing 24-bit / 96 kHz FLAC on a USB DAC">
  <img src="docs/screenshots/output-format.png" width="230" alt="USB DAC output format picker">
</p>

Cover flow in landscape, and an album's track list opened from it:

<p>
  <img src="docs/screenshots/cover-flow.png" width="420" alt="Cover flow">
  <img src="docs/screenshots/cover-flow-tracks.png" width="420" alt="Track list in cover flow">
</p>

## Install

### On a Windows 10 Mobile phone (Lumia)

1. On the phone, turn on **Settings → Update & security → For developers → Developer mode**.
2. Download `PlxFlow_<version>_ARM.zip` from the [releases page](../../releases) and unpack it on a PC.
3. Connect the phone over USB, unlock it, and install with `WinAppDeployCmd` from the Windows 10 SDK:

   ```cmd
   WinAppDeployCmd install -file PlxFlow_<version>_ARM.appx -ip 127.0.0.1 ^
     -dependency Dependencies\arm\Microsoft.NET.Native.Framework.1.7.appx ^
                 Dependencies\arm\Microsoft.NET.Native.Runtime.1.7.appx ^
                 Dependencies\arm\Microsoft.VCLibs.ARM.14.00.appx
   ```

   To upgrade an existing install and keep its sign-in and downloads, use `update -file PlxFlow_<version>_ARM.appx -ip 127.0.0.1` instead.

### On a Windows PC (desktop)

1. Download `PlxFlow_<version>_x64.zip` from the [releases page](../../releases) and unpack it.
2. Right-click `Add-AppDevPackage.ps1` and choose **Run with PowerShell**. It trusts the bundled signing certificate and installs the app with its dependencies. If a script policy blocks it, run `Set-ExecutionPolicy -Scope Process RemoteSigned` in that window first.
3. PlayFlow then appears in the Start menu. On the desktop it uses exclusive, bit-perfect output where Windows allows it.

Then open PlayFlow and tap **Sign in with Plex**, then enter the code it shows at `plex.tv/link`; or tap **Sign in with Jellyfin** and enter your server's address, user name and password.

## Downloads

Open an album or playlist and tap **Download**, or tap the download icon on any song. A tick marks a song that is on the phone; tap the tick to remove that song. Settings shows how much is stored and can remove everything. Signing out removes the downloads too.

Files are stored as the server has them, so a FLAC album takes several hundred megabytes.

## WireGuard

In settings, switch **WireGuard tunnel** on, then paste a config, import a `.conf` file or scan its QR code, and tap **Apply tunnel settings**. PlayFlow then reaches the server at its address on your home network, through the tunnel.

The tunnel carries plain HTTP, which WireGuard encrypts. A server with **Secure connections** set to **Required** refuses it; the default, **Preferred**, works. Sign-in and server lookup at plex.tv do not use the tunnel.

## Audio output

Lossless and high-resolution files play at their own bit depth and sample rate; they are never re-encoded to MP3. A format the phone cannot decode itself, such as DTS, is converted to FLAC on the fly rather than to lossy MP3. The now-playing screen shows each track's quality and, below it, the output device and the exact format being sent to it.

On the **desktop**, where the OS permits it, PlayFlow opens the output device in exclusive mode and sends audio to it bit-perfect, at the file's own format, bypassing the system mixer. Windows 10 Mobile refuses exclusive mode — so that ringtones and navigation can always mix in — so the phone plays through the shared mixer.

On an **interop-unlocked phone**, a USB DAC can still be run at a track's native rate. In settings, the **output format** panel — and an optional prompt while a track plays — writes the DAC's shared-mode format to match the track, then restarts playback briefly so the change takes effect, with no need to unplug the DAC. On a normal phone this panel does not appear.

## LDAC over a USB Bluetooth adapter

On an **interop-unlocked phone** (and on the desktop via the separate `LdacCast` app on `127.0.0.1`), PlayFlow can stream LDAC (up to 24-bit / 96 kHz) to Bluetooth headphones through an external USB Bluetooth adapter switched onto the `WINUSB` driver. It does not use the phone's built-in Bluetooth radio.

### Supported hardware (current)

- **ASUS USB-BT500** (Realtek RTL8761BU, `VID_0B05&PID_190E`): the engine loads the Realtek driver and `LdacCast\rtl8761bu_fw` for it.
- **Broadcom BCM20702A0** (`VID_0A5C&PID_21EC`): runs from its ROM, no firmware file.
- The phone's driver switcher (`Services/Audio/BluetoothDongle.cs`) knows these two adapters.

### Supporting a different USB Bluetooth dongle

1. **Find the adapter's USB ID:** Plug the dongle into a Windows PC and note its `VID_XXXX&PID_YYYY` from Device Manager (Details → Hardware Ids).
2. **Update the phone's WinUSB switcher (this repository):**
   - In `Services/Audio/BluetoothDongle.cs`, change `Vid`, `Pid`, and `Root` (`SYSTEM\CurrentControlSet\Enum\USB\VID_...&PID_...`) — or generalize `Find()` to scan `SYSTEM\CurrentControlSet\Enum\USB` for multiple supported VID/PIDs or Bluetooth class entries.
   - Optionally update the adapter label in `Views/MainPage.xaml.cs` (`ShowLdacPhone`).
3. **Update the native engine (`LdacCast-Desktop`) if it is not an RTL8761BU:**
   - **Another RTL8761BU dongle** (for example, TP-Link UB500): no engine code changes are needed; ensure `LdacCast\rtl8761bu_fw` is present (run `LdacCast-Desktop` once on a PC with the Realtek Windows driver installed so it extracts `%APPDATA%\LdacCast\firmware\rtl8761bu_fw`, then run `native\build.cmd`).
   - **A different Realtek USB chipset:** update `btstack_chipset_realtek_set_product_id(...)` in `LdacCast-Desktop\src\ldac_engine.c` (`ldac_engine_start`), extract/bundle the matching Realtek firmware file in `LdacCast-Desktop\src\main.c` (`prepare_realtek_firmware`) and `native\build.cmd`, and update the `<Content Include="LdacCast\..." />` entry in `PlxFlow.csproj`.
   - **A non-Realtek chipset** (for example, `csr` or `bcm` under `LdacCast-Desktop\extern\btstack\chipset\`): compile and link that chipset's sources in `LdacCast-Desktop\CMakeLists.txt` and `LdacCast-Desktop\build_phone.cmd`, and switch `hci_set_chipset(...)` in `LdacCast-Desktop\src\ldac_engine.c` (or omit chipset firmware loading if the adapter runs from ROM).
4. **Rebuild and deploy:** Run `native\build.cmd` to rebuild `regshim.dll` and `ldaccast_phone.dll`, then run `build.cmd` and `deploy.cmd`.

## Build

Requirements: Visual Studio 2022 Build Tools with the UWP workload and the Windows 10 SDK 10.0.15063.

The project is signed with `PlxFlow_Dev.pfx`, which is not in the repository. Create your own self-signed code-signing certificate with the subject `CN=PlxFlow` and save it under that name in the project root (in Visual Studio: open `Package.appxmanifest` → Packaging → Choose Certificate → Create).

```cmd
build.cmd                 :: Release|ARM package into AppPackages\
build_x64.cmd             :: Debug|x64, quick compile check on the desktop
deploy.cmd                :: update or install on a phone attached over USB
powershell -File release.ps1  :: release zips (ARM and x64) from a clean copy, without the LDAC engine
```

A desktop (x64) release package is built with
`MSBuild PlxFlow.csproj /t:Restore;Rebuild /p:Configuration=Release;Platform=x64;AppxPackageDir=AppPackages\`.

The native registry helper used by the USB DAC format feature is built from `native/regshim.c` (see `native/build.cmd`) into `regshim.dll`, which ships only in the ARM package.

The version is in `Package.appxmanifest` and repeated in the package paths in `deploy.cmd`; change both together.

### Layout

- `Services/PlexClient.cs`: sign-in, server discovery and the library requests.
- `Services/PlexPlayer.cs`: the queue and playback on the phone.
- `Services/DownloadStore.cs`: saved files, their index, and the offline library.
- `Services/WireGuard/`: the userspace WireGuard tunnel, shared with [MAFlow](https://github.com/solvedro/MAFlow-WP10), and the loopback relay the player and image loader fetch through.
- `Views/MainPage.xaml(.cs)`: almost all of the interface.

## Status

A personal project at an early version. Known gaps:

- The queue cannot be cleared from the interface, and additions always go to the end (no "play next").
- An album whose songs were removed one by one shows as incomplete and cannot be completed again in one tap.
- Only the first music library of the first server on the account is used.

## Credits

- AirPlay 2 timing follows [libairptp](https://github.com/owntone/libairptp) (MIT) from [OwnTone](https://github.com/owntone/owntone-server): the PTP clock's messages and values, and the order of the AirPlay 2 session setup, were taken from it and written anew in C#.
- The AirPlay 2 pairing and stream setup were worked out with the help of [pyatv](https://github.com/postlund/pyatv) (MIT).
- LDAC output uses [BTstack](https://github.com/bluekitchen/btstack) and libldac, built into the separate LdacCast engine, which is not part of this repository.

## Licence

MIT. See [LICENSE](LICENSE).
