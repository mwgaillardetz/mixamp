<img src="docs/mixtape.png" alt="Mixamp cassette icon" width="96" height="96">

# Mixamp

A music player for Plex, Navidrome, and local audio files, inspired by classic iTunes and Winamp.
<img width="1162" height="703" alt="image" src="https://github.com/user-attachments/assets/15b562cb-871a-4606-a30d-c321128d4846" />


[Download Mixamp for Windows or Mac](https://github.com/mwgaillardetz/mixamp/releases/latest)

On Windows 11, run `Mixamp-win-x64.msi`. The installer supports upgrades and uninstalling through Windows Settings. A portable ZIP is also available: extract it completely and open `Mixamp.exe`. On macOS 14 or newer, unzip the download and open `Mixamp.app`. Pick `mac-silicon` for an M-series Mac or `mac-intel` for an Intel Mac.

Choose **Mixamp → Check for Updates…** on Mac or **Settings → Check for Updates…** on Windows. Accept the prompt to download, verify, install, and restart. Windows installer updates may ask for administrator approval; portable copies update in place. To be prompted on launch, open **Settings → Update preferences** and select **Check on startup**.

## Connect your library

Choose **Library → Plex connection…**, or choose **Add source… → Plex** in the sidebar. The first time, sign in through your browser and choose your server. Pick a music library if the server has more than one. Plex Home users can choose their profile during sign-in. Only admins can remove track(s).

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
- Open **Settings** to change the theme, font, text size, or equalizer. Choose a color for the Clicktunes theme to set the selection highlight.
- Open **Local → Library → Local options** to add audio files from your device. Mixamp plays the original files in place. Select tracks and choose **Add to local playlist…** to save a playlist on this device. Expand **Local → Playlists** in the sidebar and select its name to play it without signing in to Plex.
- On Windows, **Delete** in a playlist removes the selected entries from that playlist, keeping the tracks and audio files in your library. **Delete tracks from server** remains available as an explicit command.
- Use the **Back** and **Forward** arrows (or **Alt+Left** and **Alt+Right**) on Windows to revisit library views and playlists without changing playback.
- Double-click a track to play it. Use the arrow keys to browse, **Enter** to play, and **Space** to pause or resume.
- Drag a track onto a playlist in the sidebar to add it. To add several at once, select them with Shift or Ctrl (Command on Mac), then drag any selected track onto the playlist. You can also right-click and choose **Add to playlist**.
- Right-click a track and choose **Sonically similar radio** to hear matches from Plex sonic analysis. Open **Radio** to pick a station or start a mix from several artists or albums.
- Generated playlists and radios default to 50 tracks. In **Settings**, choose **Generated playlist and radio length** to select 25, 50, 75, or 100 tracks for future queues. A mix can be shorter if there aren’t enough matching tracks. Saved playlists and live internet streams aren’t affected.

## Edit tracks and files

Right-click one or more tracks and choose **Edit…**. Only the fields you change are saved to the selected tracks.

Choose **Plex library** to change the title, **Track artist** (the performer credit), track number, or genres. These edits go straight to your existing Plex server with your Plex login. The audio file stays where it is, unless..... (see Artist section)

**Artist** is the name Plex groups the album under. To change it for just the selected tracks, Mixamp writes their album-artist tags and PHYSICALLY moves those files. For example, `Old Artist/Album/Disc 2/Song.flac` becomes `New Artist/Album/Disc 2/Song.flac`. A loose track goes straight into `New Artist/`. If you also change the performer credit, **Artist** sets the folder name. This is because of Plex's hard coded expectations for organized music. 

To delete a track and its file, open the library with the Plex account that owns the server and enable **Allow media deletion** in the server’s **Library** settings. If you use Plex Home, select its admin profile. Mixamp shows the file paths before you confirm. You can select multiple items at a time to remove. A scan then completes in the background to ensure Plex recorded the change. 

## License

Mixamp's original code is available under the [MIT license](LICENSE). Bundled libraries, fonts, and runtime components retain their own licenses; see [third-party notices](THIRD-PARTY-NOTICES.md).
