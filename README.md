# PlxFlow

A music player for Windows 10 Mobile that plays the music library of your own Plex Media Server, with downloads for offline listening and a built-in WireGuard tunnel for reaching the server away from home. Built and used on a Lumia 950 XL (ARM, Windows 10 Mobile 15063–15254).

PlxFlow is an unofficial, independent client. It is not affiliated with, endorsed by or supported by Plex, Inc. "Plex" is a trademark of Plex, Inc.

## Features

- Sign-in with a link code: the phone shows four characters, you enter them at `plex.tv/link` on another device. No password is typed into the app.
- Finds your server by itself and uses the most direct connection that answers: local network, remote, or relay.
- Albums, artists, songs and playlists with artwork. Search finds albums by title or artist, and songs by title, artist or album.
- Plays the original file (FLAC, MP3, AAC, ALAC). Formats the phone cannot decode, such as DTS, are converted to MP3 by the server.
- A queue on the phone with shuffle, repeat, seek and background playback with lock-screen controls. The **+** on any song, album, playlist or artist adds it to the end of the queue.
- Offline downloads: a whole album or playlist, or single songs. Saved music plays from the phone, and when the server is out of reach the library shows what is saved.
- A built-in WireGuard tunnel, to reach a server at home without a system VPN or Plex remote access.
- Cover flow in landscape.
- Three accent colours.

## Screenshots

<p>
  <img src="docs/screenshots/now-playing.png" width="230" alt="Now playing">
  <img src="docs/screenshots/search.png" width="230" alt="Album search by artist name">
  <img src="docs/screenshots/artist.png" width="230" alt="Artist with albums">
</p>
<p>
  <img src="docs/screenshots/playlists.png" width="230" alt="Playlists">
  <img src="docs/screenshots/queue.png" width="230" alt="Queue with the playing track marked">
</p>

Cover flow in landscape, and an album's track list opened from it:

<p>
  <img src="docs/screenshots/cover-flow.png" width="420" alt="Cover flow">
  <img src="docs/screenshots/cover-flow-tracks.png" width="420" alt="Track list in cover flow">
</p>

## Install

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

4. Open PlxFlow, tap sign in, and enter the code it shows at `plex.tv/link`.

## Downloads

Open an album or playlist and tap **Download**, or tap the download icon on any song. A tick marks a song that is on the phone; tap the tick to remove that song. Settings shows how much is stored and can remove everything. Signing out removes the downloads too.

Files are stored as the server has them, so a FLAC album takes several hundred megabytes.

## WireGuard

In settings, switch **WireGuard tunnel** on, then paste a config, import a `.conf` file or scan its QR code, and tap **Apply tunnel settings**. PlxFlow then reaches the server at its address on your home network, through the tunnel.

The tunnel carries plain HTTP, which WireGuard encrypts. A server with **Secure connections** set to **Required** refuses it; the default, **Preferred**, works. Sign-in and server lookup at plex.tv do not use the tunnel.

## Build

Requirements: Visual Studio 2022 Build Tools with the UWP workload and the Windows 10 SDK 10.0.15063.

The project is signed with `PlxFlow_Dev.pfx`, which is not in the repository. Create your own self-signed code-signing certificate with the subject `CN=PlxFlow` and save it under that name in the project root (in Visual Studio: open `Package.appxmanifest` → Packaging → Choose Certificate → Create).

```cmd
build.cmd                 :: Release|ARM package into AppPackages\
build_x64.cmd             :: Debug|x64, quick compile check on the desktop
deploy.cmd                :: update or install on a phone attached over USB
```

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
- Formats the phone cannot decode are converted by the server to 320 kbps MP3.
- Only the first music library of the first server on the account is used.

## Licence

MIT. See [LICENSE](LICENSE).
