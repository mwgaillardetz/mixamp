# Mixamp

I wanted my 50K+ track Plex library in one list, like old iTunes. Mixamp opens to Songs and loads more tracks from Plex as I scroll.

[Download Mixamp for Windows or Mac](https://github.com/mwgaillardetz/mixamp/releases/latest)

Unzip the download and open `Mixamp.exe` on Windows 11 or `Mixamp.app` on macOS 14 or newer. Pick `mac-silicon` for an M-series Mac or `mac-intel` for an Intel Mac.

## Connect your library

On Mac, click **Add Plex Library** in the sidebar. On Windows, choose **Library → Connect**. Sign in through your browser, then pick your Plex server and music library. If you share a Plex Home, choose your profile after signing in.

Away from home, choose **Library → Connect remotely…** and select your Plex server. Mixamp remembers that choice for the server. Use the regular connection option to go back to automatic routing. The server needs to be reachable through Plex Remote Access or Relay. [Plex remote connection guide](https://support.plex.tv/articles/216766168-accessing-a-server-through-relay/)

## Offline playback

Right-click a playlist and choose **Download playlist**, or select tracks and right-click **Download selected tracks**. Open **Downloads** in the sidebar to play them without a connection. A small download icon beside a title means the track is saved on this device. Saved playlists keep their order and repeated tracks. Download the playlist again to pick up changes.

Downloads use your Plex connection and save audio on this computer. A shared library needs download permission. Use a direct connection for downloads. **Remove downloads** frees space on this device and keeps the originals on Plex.

## Songs and playlists

- Search by title, artist, or album. You can type words from more than one field in any order. Click a column header to sort. Sorting by **Artist** or **Track artist** groups each artist’s albums alphabetically and keeps the tracks in disc and track order. Right-click a header to choose columns, including **Track artist**, **Genre**, and **File path**.
- Double-click a track to play it. Use the arrow keys to browse, **Enter** to play, and **Space** to pause or resume.
- Select tracks and right-click **Add to playlist**. Open a playlist from the sidebar.
- Right-click a track and choose **Sonically similar radio** to hear matches from Plex sonic analysis. Open **Radio** to pick a station or start a mix from several artists or albums.

## Edit tracks and files

Right-click one or more tracks and choose **Edit…**. Only the fields you change are saved to the selected tracks.

Choose **Plex library** to change the title, **Track artist** (the performer credit), track number, or genres. These edits go straight to your existing Plex server with your Plex login. The audio file stays where it is.

**Artist** is the name Plex groups the album under. To change it for just the selected tracks, Mixamp writes their album-artist tags and moves those files. For example, `Old Artist/Album/Disc 2/Song.flac` becomes `New Artist/Album/Disc 2/Song.flac`. A loose track goes straight into `New Artist/`. If you also change the performer credit, **Artist** sets the folder name.

For physical changes, Mixamp asks for the music share on first use. Enter its address (for example, `smb://nas/Music`) and use the system sign-in window to save your share login. Mixamp remembers the folder for that Plex library. Open **Library → File access settings…** to change the share or manage saved logins. On Mac you can also pick a local or already mounted folder.

Choose **Audio file tags** on Mac or **Audio files** on Windows to write tags into MP3, FLAC, or M4A files. Changing **Track artist** there also moves the file. Mixamp asks Plex to scan after the move. If Plex keeps showing the old artist, check **Prefer local metadata** in your Plex music library settings and sync again.

Use **Edit → Undo** or **Redo** for file edits, moves, and renames. To add music, click **Import…** in the library toolbar. Pick your files and, on first use, the folder that corresponds to your Plex music folder. Mixamp copies them into artist and album folders, skips existing filenames, and asks Plex to scan. Change the destination under **Library → Choose import folder…**.

Permanent deletion requires the PIN-protected Plex Home admin who owns the server and has media deletion enabled in Plex.

## Player

Click the cover or album title in Now Playing to see the larger cover, queue, and album tracks. Under **View**, pick a theme, font, or visualizer. The visualizer uses up to 55% of the Now Playing bar.

In **LimeWireframe**, **Browse** opens playlists and radio in the left speaker. **Library** opens tracks in the right speaker. Drag a speaker’s outer grip to resize it. Use the forehead arrows for tracks, the visualizer, or EQ. **Modern** opens the full player and **Traditional** brings back the floating head.

Choose **Cast → Google Cast** to send playback to a Cast speaker. Keep Mixamp open while casting. On Mac, **Cast → AirPlay via Mac Sound output** opens Sound settings so you can pick an AirPlay speaker for your Mac.

## Build

Install the .NET SDK listed in `global.json`. On Windows, run `pwsh -File tools/package.ps1`. On Mac, install Python 3 and the Xcode command line tools, then run `python3 tools/package-mac.py`.

For a local Apple silicon build, run `python3 tools/package-mac.py --local osx-arm64`. Use `osx-x64` for Intel. The signed ZIP goes in `artifacts/local/`. Local builds use an Apple Development identity. For distributed updates, set `MIXAMP_SIGN_IDENTITY` to the same Developer ID Application identity each time so Keychain recognizes the app.
