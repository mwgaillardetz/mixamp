"""Exercise the Mac UI against a disposable Subsonic server. Pass the dotnet executable."""
import hashlib
import io
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import subprocess
import sys
import tempfile
from threading import Thread
from urllib.parse import parse_qs, urlsplit
import wave

from playwright.sync_api import expect, sync_playwright

ROOT = Path(__file__).resolve().parents[1]
songs = [dict(id=str(i), title=f"Track {i}", artist="Mira", artistId="ar", album="Motion", albumId="al",
              duration=10, suffix="wav", coverArt="art") for i in range(505)]
raw = io.BytesIO()
with wave.open(raw, "wb") as wav:
    wav.setparams((1, 2, 8000, 0, "NONE", ""))
    wav.writeframes(bytes(160000))


class Server(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        if getattr(self.server, "offline", False):
            self.close_connection = True
            return
        url = urlsplit(self.path)
        if url.path == "/station":
            return self.send_bytes(raw.getvalue(), "audio/wav")
        assert url.path.startswith("/music/rest/"), url.path
        method = url.path.split("/")[-1].split(".")[0]
        q = {k: v[0] for k, v in parse_qs(url.query).items()}
        data = {"status": "ok"}
        if q["u"] != "fixture" or q["t"] != hashlib.md5(("fixture" + q["s"]).encode()).hexdigest():
            data = {"status": "failed", "error": {"message": "Invalid login"}}
        elif method == "search3":
            i = int(q["songOffset"])
            data["searchResult3"] = {"song": songs[i:i + int(q["songCount"])]}
        elif method == "getPlaylists":
            data["playlists"] = {"playlist": [{"id": "p", "name": "Favorites"}]}
        elif method == "getPlaylist":
            data["playlist"] = {"entry": songs[28:30]}
        elif method == "getArtist":
            data["artist"] = {"album": [{"id": "al", "name": "Motion", "coverArt": "art"}]}
        elif method == "getAlbum":
            data["album"] = {"song": songs[28:30]}
        elif method == "getInternetRadioStations":
            data["internetRadioStations"] = {"internetRadioStation": [{
                "id": "fm", "name": "Fixture FM", "streamUrl": f"http://127.0.0.1:{self.server.server_port}/station"},
                {"id": "am", "name": "Audio AM", "streamUrl": f"http://127.0.0.1:{self.server.server_port}/station"}]}
        elif method == "stream":
            return self.send_bytes(raw.getvalue(), "audio/wav")
        elif method == "getCoverArt":
            return self.send_bytes((ROOT / "docs/mixtape.png").read_bytes(), "image/png")
        else:
            assert method == "ping", method
        self.send_bytes(json.dumps({"subsonic-response": data}).encode(), "application/json")

    def send_bytes(self, body, kind):
        self.send_response(200)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def check(dotnet):
    with ThreadingHTTPServer(("127.0.0.1", 0), Server) as server, tempfile.TemporaryDirectory() as profile:
        Thread(target=server.serve_forever, daemon=True).start()
        host = subprocess.Popen([dotnet, str(ROOT / "src/Mac/bin/Release/net10.0/Mixamp.dll"),
                                 "--fixture-host", profile], stdout=subprocess.PIPE, text=True)
        try:
            with sync_playwright() as pw:
                browser = pw.chromium.launch()
                page = browser.new_page()
                errors = []
                page.on("pageerror", lambda error: errors.append(str(error)))
                page.goto(host.stdout.readline().strip())
                for source in ("plexSource", "localSource", "navSource"):
                    expect(page.locator("#" + source)).to_be_hidden()
                page.locator("#addSource").click()
                page.locator("#review select").select_option("nav")
                page.locator("#confirm").click()
                for value in (f"http://127.0.0.1:{server.server_port}/music", "fixture", "fixture"):
                    page.locator("#review input").fill(value)
                    page.locator("#confirm").click()
                expect(page.locator("#heading")).to_have_text("Navidrome library")
                expect(page.locator("#viewCount")).to_contain_text("505")
                sorted_header = page.locator('#head [aria-sort="ascending"], #head [aria-sort="descending"]')
                expect(sorted_header.locator("button")).to_have_attribute("data-field", "artist")
                title_header = page.locator('#head button[data-field="title"]')
                title_header.click()
                expect(sorted_header.locator("button")).to_have_attribute("data-field", "title")
                expect(sorted_header).to_have_attribute("aria-sort", "ascending")
                expect(sorted_header.locator(".sortIndicator")).to_have_text("▲")
                expect(page.locator('#head button[data-field="artist"] .sortIndicator')).to_be_hidden()
                title_header.click()
                expect(sorted_header).to_have_attribute("aria-sort", "descending")
                expect(sorted_header.locator(".sortIndicator")).to_have_text("▼")
                title_header.click()
                page.locator("#lettersToggle").click()
                page.get_by_role("button", name="Jump to T", exact=True).click()
                expect(page.locator("#rows .row.selected")).to_have_attribute("data-index", "0")
                page.locator("#lettersToggle").click()
                page.locator("#navSource > summary").click()
                expect(page.locator("#navLibrary")).to_be_hidden()
                page.wait_for_function("async () => ((await call('config')).sourceGroups || '').includes('navSource')")
                page.locator("#navSource > summary").click()
                page.locator("#navPlaylists > summary").click()
                page.locator("#navLinks button").click()
                expect(page.locator("#rows .row")).to_have_count(2)
                def check_title_sort(first, last):
                    titles = page.locator('#rows [data-field="title"]')
                    for direction, glyph, expected in (("ascending", "▲", [first, last]), ("descending", "▼", [last, first])):
                        title_header.click()
                        expect(sorted_header).to_have_attribute("aria-sort", direction)
                        expect(sorted_header.locator(".sortIndicator")).to_have_text(glyph)
                        expect(titles).to_have_text(expected)

                check_title_sort("Track 28", "Track 29")
                title_header.click()
                page.locator('#rows [data-field="artist"] button').first.click()
                expect(page.locator("#releaseCards button")).to_have_count(1)
                page.locator("#creditBack").click()
                expect(page.locator("#heading")).to_have_text("Favorites")
                shuffle = page.locator("#shuffle")
                shuffle.click()
                expect(shuffle).to_have_attribute("aria-pressed", "true")
                assert page.locator("#audio").evaluate("a => a.paused && !a.currentSrc")
                shuffle.click()
                page.locator('#rows [data-field="title"]').first.dblclick()
                expect(page.locator("#play")).to_have_attribute("aria-label", "Pause")
                expect(page.locator("#now")).to_have_text("Track 28")
                page.locator("#audio").evaluate("""a => new Promise(resolve => {
                    if (a.currentTime > 0) resolve();
                    else a.addEventListener('timeupdate', () => resolve(), {once: true});
                })""")
                shuffle.click()
                expect(shuffle).to_have_attribute("aria-pressed", "true")
                expect(page.locator("#now")).to_have_text("Track 28")
                assert page.locator("#audio").evaluate("a => !a.paused && a.currentTime > 0")
                page.locator("#next").click()
                expect(page.locator("#now")).to_have_text("Track 29")
                page.locator("#prev").click()
                expect(page.locator("#now")).to_have_text("Track 28")
                expect(page.locator("#play")).to_have_attribute("aria-label", "Pause")
                page.locator("#play").click()
                expect(page.locator("#play")).to_have_attribute("aria-label", "Play")
                shuffle.click()
                expect(shuffle).to_have_attribute("aria-pressed", "false")
                expect(page.locator("#now")).to_have_text("Track 28")
                expect(page.locator("#play")).to_have_attribute("aria-label", "Play")
                page.locator("#play").click()
                expect(page.locator("#play")).to_have_attribute("aria-label", "Pause")
                expect(page.locator("#now")).to_have_text("Track 29", timeout=15000)
                page.locator("#cover").click()
                expect(page.locator("#albumArt")).to_be_visible()
                page.locator("#playerAlbum").click()
                expect(page.locator("#playerRows li")).to_have_count(2)
                page.locator("#queue").click()
                expect(page.locator("#rows .row")).to_have_count(2)
                check_title_sort("Track 28", "Track 29")
                expect(page.locator("#now")).to_have_text("Track 29")
                page.locator("#navRadio").click()
                expect(page.locator("#rows .row")).to_have_count(2)
                check_title_sort("Audio AM", "Fixture FM")
                page.locator('#rows [data-field="title"]').first.dblclick()
                expect(page.locator("#now")).to_have_text("Fixture FM")
                expect(page.locator("#play")).to_have_attribute("aria-label", "Pause")
                server.offline = True
                page.locator("#navLibrary").click()
                expect(page.locator("#navState")).to_have_text("Offline")
                expect(page.locator("#navSource")).to_be_visible()
                server.offline = False
                page.locator("#navLibrary").click()
                expect(page.locator("#viewCount")).to_contain_text("505")
                expect(page.locator("#navState")).to_be_empty()
                assert not errors, errors
                browser.close()
        finally:
            host.terminate()
            host.wait()
            server.shutdown()


if __name__ == "__main__":
    check(sys.argv[1] if len(sys.argv) > 1 else "dotnet")
