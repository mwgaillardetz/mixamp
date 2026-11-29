# Mixamp

I wanted my 50K+ track Plex library in one list, like old iTunes. Mixamp loads the whole library, remembers it, and checks for changes the next time I open it.

[Download Mixamp for Windows or Mac](https://github.com/mwgaillardetz/mixamp/releases/latest)

Unzip the download and open `Mixamp.exe` on Windows 11 or `Mixamp.app` on macOS 14 or newer. On Mac, pick `mac-silicon` for an M-series Mac or `mac-intel` for an Intel Mac. Click **Add Plex Library** in the sidebar (Windows: **Library → Connect**), sign in through your browser, then choose your server and music library.

## Using it

- Right-click a track to start **Sonically similar radio** using Plex sonic analysis. The station includes the seed and up to 29 unique matches. Right-click one or more tracks to **Edit…** metadata or **Add to playlist**. When you select several tracks, Mixamp confirms the track count before opening the editor. Save applies only the fields you changed to those tracks.
- Turn on **View → Glass appearance** for a translucent player and sidebar. The Now Playing spectrum uses the right half of the display.
- Songs and playlists scroll continuously on Mac and Windows. Search words can appear in any order, including across the title, artist, and album. Mixamp fetches nearby tracks from Plex as you browse, search, or sort. A single SQLite entry stores up to 128 tracks and the last known total so your saved sort can appear during reconnect. Searching, sorting, and scrolling through the full library use the connected server.
- On Mac, **Library**, **Edit**, **View**, and **EQ** are in the macOS menu bar. Double-click a track to play it.

- Right-click a column header to show genre, album artist, file path, or the other fields you care about. Click a header to sort.
- Open **Radio** for Plex stations or build a mix around a few artists or albums. **All stations** takes you back while the queue keeps playing.
- Choose **Cast → Google Cast** to play the current track and the rest of Up Next on a nearby Cast speaker. Keep Mixamp open while casting. On macOS, **Cast → AirPlay via Mac Sound output** opens Sound settings, where choosing an AirPlay output routes your Mac’s audio to that speaker.
- Press **Space** to play or pause. Use the arrow keys to browse and **Enter** to play a track.
- Click **Import…** in the Mac library toolbar or **Import…** in the Windows library toolbar and choose one or more audio files. On first use, choose the writable folder on this computer that corresponds to the Plex music folder shown. A mounted network share works too. Mixamp remembers that folder for this library, copies the files, and asks Plex to scan it. Artist and album tags determine the destination folders. Existing filenames are skipped. To change the destination, use **Library → Choose import folder…**.
- Use **Library → Share mapping** to rename files or organize a batch by artist. **Edit → Undo** and **Redo** work for file moves and renames. Anyone connected to the library with a writable import folder can add music. In a shared Plex Home, choose your profile after sign-in. Permanent deletion requires the PIN-protected Home admin profile that owns the server, and Plex must have media deletion enabled. To change profiles, use Library → Connect on Windows or Library → Add Plex Library on Mac.
- **View → Themes** includes Bitstream 98, my take on classic Winamp, alongside Dracula, Nord, Tokyo Night, Everforest, and Rosé Pine Dawn. Choose **View → Now Playing visualizer** to switch the meter beside the clock between Pixel spectrum, Mirrored peaks, Dot matrix, and Oscilloscope, or turn it off. Click the cover or album title in Now Playing to expand the player around the current track, clock, and visualizer. The larger cover follows playback, with a scrollable Queue or Album list alongside it. The cover loads when you expand the player, and album tracks load when you select Album. Double-click a track in either list to play it. Use **View → Font** to change the typeface and **View → Bold text** to toggle its weight.

## Build

With the .NET SDK from `global.json` and Python installed, run `pwsh -File tools/package.ps1` on Windows or `python3 tools/package-mac.py` on Mac with the Xcode command line tools. For macOS builds distributed as updates, set `MIXAMP_SIGN_IDENTITY` to the same Developer ID Application identity on each build so Keychain can recognize the updated app. For repeated local development builds, run `python3 tools/package-mac.py --local osx-arm64` (use `osx-x64` on Intel). This uses the local signing identity and writes the build under `artifacts/local/`. The standard packaging command defaults to ad-hoc signing. Mixamp reads the saved login at launch. If macOS asks to approve an updated copy, **Always Allow** lets Keychain remember that copy’s signing identity. Canceling leaves the saved login available for a later retry.
