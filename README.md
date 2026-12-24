<img src="docs/mixtape.png" alt="Mixamp cassette icon" width="96" height="96">

# Mixamp

A music player for Plex, Navidrome, and local audio files, inspired by classic iTunes and Winamp.

[Download Mixamp for Windows or Mac](https://github.com/mwgaillardetz/mixamp/releases/latest)

**Windows · Clicktunes Dark**

![Mixamp on Windows in Clicktunes Dark, with the visualizer active and album artwork in the Track details pane](docs/screenshots/windows-clicktunes-dark-visualizer.png)

**macOS · Clicktunes Light**

![Mixamp on macOS in Clicktunes Light, with the visualizer active and album artwork in the Track details pane](docs/screenshots/macos-clicktunes-light-visualizer.png)

On Windows 11, run `Mixamp-win-x64.msi`. The installer supports upgrades and uninstalling through Windows Settings. A portable ZIP is also available: extract it completely and open `Mixamp.exe`. On macOS 14 or newer, unzip the download and open `Mixamp.app`. Pick `mac-silicon` for an M-series Mac or `mac-intel` for an Intel Mac.

Choose **Library → Settings…** on Windows (**Ctrl+,**) or **Mixamp → Settings…** on Mac (**⌘,**) to change appearance, playback, library, and update preferences. Changes save automatically except for Music Assistant connections (**Save and enable**) and the custom equalizer (**Apply**).

To check manually, choose **Library → Check for Updates…** on Windows or **Mixamp → Check for Updates…** on Mac. Accept the prompt to download, verify, install, and restart. Windows installer updates may ask for administrator approval; portable copies update in place.

## Connect your library

Choose **Library → Plex connection…**, or choose **Add source… → Plex** in the sidebar. The first time, sign in through your browser and choose your server. Pick a music library if the server has more than one. Plex Home users can choose their profile during sign-in. Only admins can remove track(s).

Mixamp reopens your saved library on launch. The first time a library is prepared, browsing is disabled until setup finishes. Later launches show saved tracks immediately while reconnecting, then compare lightweight library metadata in the background for additions, removals, and edits. Playback and other server actions wait for the connection. Open **Plex connection…** again to reopen it manually, change libraries, or switch accounts. At home or away, Mixamp automatically tries the available connections. To use only remote connections, check **Remote only** when opening the saved library or choosing a server. Mixamp remembers this setting for that server. The server needs to be reachable through Plex Remote Access or Relay. [Plex remote connection guide](https://support.plex.tv/articles/216766168-accessing-a-server-through-relay/)

## Music sources

Choose **Add source…** in the sidebar to connect Plex, add local audio files, or connect Navidrome. For Navidrome, enter your server URL (including its base path if it has one), username, and password. Mixamp saves the login in macOS Keychain or with Windows user-account encryption.

Each configured source has a collapsible group. Open **Navidrome → Library** to browse and play tracks, **Playlists** to open a server playlist, or **Radio** to play an internet station configured on the server. **Up Next** is shared across sources.

## Music Assistant support

Cast Plex music to the speakers and groups on your own [Music Assistant](https://www.music-assistant.io/) server. This is optional and off by default. Direct Chromecast playback still works without Music Assistant. Mixamp does not need Home Assistant, an Alexa skill, or a separate bridge.

1. In Music Assistant, configure the [Plex music provider](https://www.music-assistant.io/music-providers/plex/) for the same server and music library you use in Mixamp. Let the library sync finish. **Test playback in Music Assistant first.** Alexa devices and other speakers must already be configured and playable there. Mixamp does not set up or contact them directly.
2. In Music Assistant, open [Profile → Long-lived access tokens](https://www.music-assistant.io/settings/profile/#long-lived-access-tokens) and choose **Create new token**. Use an account allowed to read the library and providers and read and control the desired players and queues. Copy the token when it appears.
3. In Mixamp **Settings → Music Assistant**, enter the server URL (for example `http://music-assistant.local:8095`) and paste the token in the access token field. Choose **Test connection**, then save and enable the integration. Prefer HTTPS: HTTP sends credentials unencrypted and should only be used on a trusted network. A reverse proxy must forward WebSocket upgrades at `/ws` under the base path.
4. Play or select Plex music, then choose a destination under **Cast → Music Assistant**. Selecting a destination to play music replaces its queue. If a speaker also appears under Chromecast, the heading tells you which service will play it.

Once your speakers and Plex library work in Music Assistant, Mixamp needs only the server URL and access token. On Windows and Mac, Mixamp checks each player's capabilities and queue automatically. You don't need to select a device profile or install a Mixamp service on your server.

Music Assistant owns the queue and handles streaming and transcoding. Use Mixamp for albums, playlists, multiple selections, Play Next, Add to Queue, pause/resume, previous/next, seeking, volume, mute, shuffle and repeat. Available controls depend on the player and queue. **Disconnect** leaves the speaker playing, as does quitting Mixamp. **Stop casting** stops playback. **Play on this computer** returns a recognized Plex track to local playback.

**Troubleshooting and limitations**

- Mixamp uses the [Music Assistant API](https://www.music-assistant.io/api/) directly. The WebSocket commands and response formats were checked against the server source for [2.10.13](https://github.com/music-assistant/server/tree/2.10.13) and [2.11.1](https://github.com/music-assistant/server/tree/2.11.1). Tests use simulated responses, not live speakers.
- If a connection fails, check the URL, certificate, proxy, token and account permissions. Don't put credentials in the URL. Credentials are stored using macOS Keychain or Windows user-account encryption. Forget the server in Mixamp to remove the saved login; revoke the token separately in Music Assistant.
- If a player is missing or unavailable, check its output, visibility, group membership and permissions in Music Assistant. Choose the group rather than a synchronized child. Reopen Cast to refresh the list.
- [Universal Groups](https://www.music-assistant.io/faq/groups/) play the same music on multiple speakers without synchronizing them. If you hear an echo, use a supported Sync Group or a single speaker. Mixamp controls the group queue, not each speaker's timing.
- Only Plex music is supported for handoff, not local files, Navidrome or radio. Mixamp checks the Plex provider mapping, rating key and server identity when available. Missing or ambiguous matches can block the whole handoff. Check the selected Plex library, sync status, tags and duplicate Plex provider instances. Tracks added elsewhere may be controllable remotely but not available to resume locally.
- Mixamp pauses local audio as soon as it starts connecting to Music Assistant. Resolving a long queue can take time. If the transfer fails, check the speaker before pressing Play to resume locally: a network interruption may have left some or all of the queue on the speaker.
- **Pausing** and **Resuming** mean Mixamp is waiting for Music Assistant. On speakers without native pause, Music Assistant may save the position and reopen the stream when you resume. Mixamp holds the clock during that wait. You can still choose **Stop casting** or **Disconnect** without waiting for confirmation.
- **Playback stalled** means the queue keeps reporting the same position despite a “playing” status. Press **Play** to retry from the last reported position. Mixamp never restarts a stalled stream on its own. If a voice command isn't reflected in Music Assistant itself, Mixamp may not know the speaker's actual state.

## Offline playback

While you listen, Mixamp tries to buffer the next three queued Plex or Navidrome songs in memory, one at a time. A fully buffered song can start during a brief connection loss. Tracks over 48 MiB, streams without a known size, and live radio use normal streaming. The buffer isn’t a permanent download.

Right-click a playlist and choose **Download playlist**, or select tracks and right-click **Download selected tracks**. Open **Downloads** in the sidebar to play them without a connection. A small download icon beside a title means the track is saved on this device. Saved playlists keep their order and repeated tracks. Download the playlist again to pick up changes.

Downloads use your Plex connection and save audio on this computer. A shared library needs download permission. Use a direct connection for downloads. **Remove downloads** frees space on this device and keeps the originals on Plex.

## Songs and playlists

- Search by title, artist, or album. You can type words from more than one field in any order. Click a column header to sort. Sorting by **Artist** or **Track artist** groups each artist’s albums alphabetically and keeps the tracks in disc and track order.
- Drag a column header left or right to reorder columns, or drag its divider to resize. To cancel a move, press **Escape** or drag back until **Keep here** appears and release. Mixamp remembers the layout. Right-click a header to choose columns, including **Track artist**, **Genre**, and **File path**.
- Click an artist or album name in the track list, track details, or Now Playing to browse its tracks. Artist pages show **Popular** tracks and a **Discography** with albums, singles and EPs, and compilations. Select a cover to open that release, or **All tracks** to browse the complete track list. Popular uses Plex listener counts when available and play history for local files.
- Drag anywhere along the right edge of **Sources** or the left edge of **Track details** to resize the pane. Mixamp remembers each width.
- Open **Track details** above the list to inspect the selected song, or the playing song when nothing is selected. The heart saves a favorite on this device, and **+** adds the song to the queue. **File information** starts expanded so you can copy the path when available.
- For a connected Plex track, drag the start and stop handles and choose **Save** to change the playback range without editing the file. Choose **Reset** and **Save** to play the full song again.
- **Lyrics** shows embedded lyrics or lyrics provided by your music server. **Queue** lets you jump to another song without leaving the library.
- Toggle **A–Z** above the track list and choose a letter to jump to its first match in the current sort and search. Artist sorts skip a leading “The”.
- Under **Appearance** in Settings, choose a color for the Clicktunes theme to set the selection highlight.
- Open **Local → Library → Local options** to add audio files from your device. Mixamp plays the original files in place. Select tracks and choose **Add to local playlist…** to save a playlist on this device. Expand **Local → Playlists** in the sidebar and select its name to play it without signing in to Plex.
- On Windows, **Delete** in a playlist removes the selected entries from that playlist, keeping the tracks and audio files in your library. **Delete tracks from server** remains available as an explicit command.
- Use the **Back** and **Forward** arrows (or **Alt+Left** and **Alt+Right**) on Windows to revisit library views and playlists without changing playback.
- Double-click a track to play it. Use the arrow keys to browse and **Enter** to play the selected track. **Space** pauses or resumes the current track from any player pane, including Details, Lyrics and Queue. It still types a space in text fields.
- Toggle **Shuffle** next to **Next** in the playback controls to change the order of upcoming songs.
- Drag a track onto a playlist in the sidebar to add it. To add several at once, select them with Shift or Ctrl (Command on Mac), then drag any selected track onto the playlist. You can also right-click and choose **Add to playlist**.
- Right-click a track and choose **Sonically similar radio** to hear matches from Plex sonic analysis. Open **Radio** to pick a station or start a mix from several artists or albums.
- Generated playlists and radios default to 50 tracks. Under **Playback** in Settings, select 25, 50, 75, or 100 tracks for future queues. A mix can be shorter if there aren’t enough matching tracks. Saved playlists and live internet streams aren’t affected.

## Edit tracks and files

Right-click one or more tracks and choose **Edit…**. Only the fields you change are saved to the selected tracks.

For file edits, Mixamp recognizes network folders such as `\\NAS\Media\Music` and `smb://nas/Media/Music`. It reuses a saved mapping or an existing mount. For a Plex server you own, it can connect to a local SMB share using the system's saved login. If the server reports only a local path such as `/volume1/Music`, you may still need to choose the corresponding folder in **File access settings**.

### Share playback ranges between Mixamp devices

Select the same Plex profile and music library on each device. Mixamp uses the folders Plex reports during setup and checks the file path and size of a song before using a discovered folder. For a server you own, it can find a local folder, a trusted SMB share, or a matching mounted share. An explicit **File access** mapping takes priority. Existing libraries get the same check when you reconnect.

Save a range in **Track details**. Mixamp stores the start and stop times under `Music/.mixamp/playback-ranges/` without trimming or duplicating the audio. Other Mixamp devices check for changes when you reopen the track or start playback. **Reset → Save** shares the return to full playback, too.

If Mixamp can’t identify the folder, saves stay on this device. Mount the share or choose **Settings → Library → File access settings** to point to the correct folder, then save the range again in **Edit playback range** or **Song Info**. If the folder is offline, playback uses the last range this device read. Plex streaming alone doesn't provide file access, and Plexamp doesn't read these settings.

### Fix a track matched to the wrong album

Right-click a single Plex track or open **…** in **Track details** and choose **Fix match…**. Search Plex for the release. If the edition isn’t in your library, **Search MusicBrainz** sends search text to the public catalog, not audio, file paths or Plex credentials. Enter an album name to narrow the results. Choose the precise edition, then check the track’s title, credits, disc, number and duration.

Mixamp uses the local library index to suggest other tracks on that release. Those suggestions start unchecked. Select only the recordings you want to change; a compilation may contain a legitimate copy. **Preview changes** shows the proposed tags and server paths. On Mac, Mixamp tries to reconnect a saved SMB share without opening a login window. If needed, choose **Connect & check files…** and sign in when macOS asks. If Mixamp knows only the Plex path, use **Choose music folder…** to select the corresponding folder on your drive or network.

This requires library editing permission and write access to the mapped music folder. Mixamp updates single-file MP3, FLAC and M4A tracks, preserving the extension and existing embedded artwork. It organizes the files as `Album Artist/Album/03 - Title.flac` or `Album Artist/Album/02-03 - Title.flac` for disc 2 of a multi-disc edition. It won’t overwrite an occupied destination. **Undo** restores the previous tags and paths together.

Mixamp tests each edit on a temporary copy before enabling Apply. It compares the SHA-256 checksum of the saved file at its final path with that test copy, verifies the original backup and checks that moved files are gone from their old paths. If a move can’t be verified, check both paths and the backup before retrying.

**Ask Plex to update affected folders** requests an update for the affected album folders or individual tracks, never a library-wide scan. Clear it to leave indexing to Plex’s normal schedule.

If you request an update, Mixamp checks Plex’s catalog for the selected tracks in batches. If Plex is still catching up, the dialog shows what differs and automatically rechecks only outstanding tracks twice while it stays open. You can close it as soon as the files are saved. Neither automatic checks nor **Check Plex again** start scans, fetch audio or repeat edits. Plex controls final grouping and artwork, and its metadata preferences can override file tags. Fix match doesn’t change the entire source album.

### Other edits

Choose **Plex library** to change the title, **Track artist** (the performer credit), track number, or genres. Changing only these fields updates Plex without moving the audio file.

**Artist** is the name Plex groups the album under. To change it for just the selected tracks, Mixamp writes their album-artist tags and PHYSICALLY moves those files. For example, `Old Artist/Album/Disc 2/Song.flac` becomes `New Artist/Album/Disc 2/Song.flac`. A loose track goes straight into `New Artist/`. If you also change the performer credit, **Artist** sets the folder name. This is because of Plex's hard coded expectations for organized music. 

To delete a track and its file, open the library with the Plex account that owns the server and enable **Allow media deletion** in the server’s **Library** settings. If you use Plex Home, select its admin profile. Mixamp shows the file paths before you confirm. You can select multiple items at a time to remove. A scan then completes in the background to ensure Plex recorded the change. 

## License

Mixamp's original code is available under the [MIT license](LICENSE). Bundled libraries, fonts, and runtime components retain their own licenses; see [third-party notices](THIRD-PARTY-NOTICES.md).
