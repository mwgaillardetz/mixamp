<img src="docs/mixtape.png" alt="Mixamp cassette icon" width="96" height="96">

# Mixamp

A music player for Plex, Navidrome, and local audio files, inspired by classic iTunes and Winamp.
<img width="1162" height="703" alt="image" src="https://github.com/user-attachments/assets/15b562cb-871a-4606-a30d-c321128d4846" />


[Download Mixamp for Windows or Mac](https://github.com/mwgaillardetz/mixamp/releases/latest)

On Windows 11, run `Mixamp-win-x64.msi`. The installer supports upgrades and uninstalling through Windows Settings. A portable ZIP is also available: extract it completely and open `Mixamp.exe`. On macOS 14 or newer, unzip the download and open `Mixamp.app`. Pick `mac-silicon` for an M-series Mac or `mac-intel` for an Intel Mac.

## Connect your library

Choose **Library → Plex connection…**, or choose **Add source… → Plex** in the sidebar. The first time, sign in through your browser and choose your server. Pick a music library if the server has more than one. Plex Home users can choose their profile during sign-in.

Mixamp reopens your saved library on launch. The first time a library is prepared, browsing is disabled until setup finishes. Later launches show saved tracks immediately while reconnecting, then compare lightweight library metadata in the background for additions, removals, and edits. Playback and other server actions wait for the connection. Open **Plex connection…** again to reopen it manually, change libraries, or switch accounts. At home or away, Mixamp automatically tries the available connections. To use only remote connections, check **Remote only** when opening the saved library or choosing a server. Mixamp remembers this setting for that server. The server needs to be reachable through Plex Remote Access or Relay. [Plex remote connection guide](https://support.plex.tv/articles/216766168-accessing-a-server-through-relay/)

## Music sources

Choose **Add source…** in the sidebar to connect Plex, add local audio files, or connect Navidrome. For Navidrome, enter your server URL (including its base path if it has one), username, and password. Mixamp saves the login in macOS Keychain or with Windows user-account encryption.

Each configured source has a collapsible group. Open **Navidrome → Library** to browse and play tracks, **Playlists** to open a server playlist, or **Radio** to play an internet station configured on the server. **Up Next** is shared across sources.

## Offline playback

Right-click a playlist and choose **Download playlist**, or select tracks and right-click **Download selected tracks**. Open **Downloads** in the sidebar to play them without a connection. A small download icon beside a title means the track is saved on this device. Saved playlists keep their order and repeated tracks. Download the playlist again to pick up changes.

Downloads use your Plex connection and save audio on this computer. A shared library needs download permission. Use a direct connection for downloads. **Remove downloads** frees space on this device and keeps the originals on Plex.

## Songs and playlists

- Search by title, artist, or album. You can type words from more than one field in any order. Click a column header to sort. Sorting by **Artist** or **Track artist** groups each artist’s albums alphabetically and keeps the tracks in disc and track order. Right-click a header to choose columns, including **Track artist**, **Genre**, and **File path**.
- Click an artist or album name in the track list, track details, or Now Playing to browse its tracks. Artist pages show **Popular** tracks and a **Discography** with albums, singles and EPs, and compilations. Select a cover to open that release, or **All tracks** to browse the complete track list. Popular uses Plex listener counts when available and play history for local files.
- Toggle **A–Z** above the track list and choose a letter to jump to its first match in the current sort and search. Artist sorts skip a leading “The”.
- Choose a color under **View → Themes → Clicktunes** to set the selection highlight.
- Open **Local → Library → Local options** to add audio files from your device. Mixamp plays the original files in place. Select tracks and choose **Add to local playlist…** to save a playlist on this device. Expand **Local → Playlists** in the sidebar and select its name to play it without signing in to Plex.
- On Windows, **Delete** in a playlist removes the selected entries from that playlist, keeping the tracks and audio files in your library. **Delete tracks from server** remains available as an explicit command.
- Use the **Back** and **Forward** arrows (or **Alt+Left** and **Alt+Right**) on Windows to revisit library views and playlists without changing playback.
- Double-click a track to play it. Use the arrow keys to browse, **Enter** to play, and **Space** to pause or resume.
- Drag a track onto a playlist in the sidebar to add it. To add several at once, select them with Shift or Ctrl (Command on Mac), then drag any selected track onto the playlist. You can also right-click and choose **Add to playlist**.
- Right-click a track and choose **Sonically similar radio** to hear matches from Plex sonic analysis. Open **Radio** to pick a station or start a mix from several artists or albums.

## Edit tracks and files

Right-click one or more tracks and choose **Edit…**. Only the fields you change are saved to the selected tracks.

Choose **Plex library** to change the title, **Track artist** (the performer credit), track number, or genres. These edits go straight to your existing Plex server with your Plex login. The audio file stays where it is.

**Artist** is the name Plex groups the album under. To change it for just the selected tracks, Mixamp writes their album-artist tags and moves those files. For example, `Old Artist/Album/Disc 2/Song.flac` becomes `New Artist/Album/Disc 2/Song.flac`. A loose track goes straight into `New Artist/`. If you also change the performer credit, **Artist** sets the folder name.

For physical changes on Windows, Mixamp first uses the library's UNC location or looks for matching music folders on connected network drives and the local Plex server's shares. It verifies the selected file paths and sizes before saving a discovered mapping. If several folders match, choose the correct one. If no accessible match is found, enter the share address (for example, `smb://nas/Music`) and use the system sign-in window. Mixamp remembers the folder for that Plex library. Open **Library → File access settings…** to change the share or manage saved logins. On Mac, connect the share on first use or pick a local or already mounted folder.

Choose **Audio file tags** on Mac or **Audio files** on Windows to write tags into MP3, FLAC, or M4A files. Changing **Track artist** there also moves the file. During the move, Mixamp asks Plex to scan the old and new folders. Once Plex shows the new file and confirms the old file is missing, Mixamp removes the old entry automatically. The details bar shows progress and any errors. If Plex keeps showing the old artist, check **Prefer local metadata** in your Plex music library settings and sync again.

Use **Edit → Undo** or **Redo** for file edits, moves, and renames. To add music, click **Import…** in the library toolbar. Pick your files and, on first use, the folder that corresponds to your Plex music folder. Mixamp copies them into artist and album folders, skips existing filenames, and asks Plex to scan. Change the destination under **Library → Choose import folder…**.

To delete a track and its file, open the library with the Plex account that owns the server and enable **Allow media deletion** in the server’s **Library** settings. If you use Plex Home, select its admin profile. Mixamp shows the file paths before you confirm.

## Player

Click the cover in Now Playing to see the larger cover, queue, and album tracks. On Windows, drag the divider beside navigation or track details to resize the pane; widths are remembered. Under **View**, pick a theme, font, or visualizer. The visualizer uses up to 55% of the Now Playing bar.

On Windows, **LimeWireframe** uses the same layout as the other themes. On Mac, **Browse** opens playlists and radio in the left speaker. **Library** opens tracks in the right speaker. Drag a speaker’s outer grip to resize it. Use the forehead arrows for tracks, the visualizer, or EQ. **Modern** opens the full player and **Traditional** brings back the floating head.

Choose **Cast → Google Cast** to send playback to a Cast speaker. Keep Mixamp open while casting. On Mac, **Cast → AirPlay via Mac Sound output** opens Sound settings so you can pick an AirPlay speaker for your Mac.

## Build

Install the .NET SDK listed in `global.json`. On Windows, run `pwsh -File tools/package.ps1`. This builds the portable ZIP and MSI in `artifacts/`, installing the pinned WiX build tool locally as needed. On Mac, install Python 3 and the Xcode command line tools, then run `python3 tools/package-mac.py`.

For a local Apple silicon build, run `python3 tools/package-mac.py --local osx-arm64`. Use `osx-x64` for Intel. The signed ZIP goes in `artifacts/local/`. Local builds use an Apple Development identity. For distributed updates, set `MIXAMP_SIGN_IDENTITY` to the same Developer ID Application identity each time so Keychain recognizes the app.

## License

Mixamp's original code is available under the [MIT license](LICENSE). Bundled libraries, fonts, and runtime components retain their own licenses; see [third-party notices](THIRD-PARTY-NOTICES.md).
