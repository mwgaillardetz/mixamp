"""Exercise the Mac UI against a disposable Subsonic server. Pass the dotnet executable."""
import hashlib
import io
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import subprocess
import sys
import tempfile
from threading import Event, Thread
from urllib.parse import parse_qs, urlsplit
import wave

from playwright.sync_api import expect, sync_playwright

ROOT = Path(__file__).resolve().parents[1]
songs = [dict(id=str(i), title=f"Track {i}", artist="Mira", artistId="ar", album="Motion", albumId="al",
              duration=10, suffix="wav", coverArt="art", playCount=3, size=160044,
              path=f"Mira/Motion/Track {i}.wav") for i in range(505)]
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
        elif method == "getLyricsBySongId":
            data["lyricsList"] = {"structuredLyrics": [{"line": [{"value": "First verse"}, {"value": "Second line"}]}]}
        elif method == "getAlbum":
            data["album"] = {"song": songs[28:30]}
        elif method == "getInternetRadioStations":
            data["internetRadioStations"] = {"internetRadioStation": [{
                "id": "fm", "name": "Fixture FM", "streamUrl": f"http://127.0.0.1:{self.server.server_port}/station"},
                {"id": "am", "name": "Audio AM", "streamUrl": f"http://127.0.0.1:{self.server.server_port}/station"}]}
        elif method == "stream":
            self.send_bytes(raw.getvalue(), "audio/wav")
            if q["id"] == "29":
                self.server.next_sent.set()
            return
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


def drag_divider(page, splitter, distance, height_fraction=0.5):
    bounds = splitter.bounding_box()
    x = bounds["x"] + bounds["width"]/2
    y = bounds["y"] + bounds["height"]*height_fraction
    page.mouse.move(x, y)
    page.mouse.down()
    page.mouse.move(x+distance, y, steps=6)
    page.mouse.up()


def check_columns(page):
    def fields():
        return page.locator("#head button").evaluate_all("els => els.map(e=>e.dataset.field)")

    def header(key):
        return page.locator(f'#head button[data-field="{key}"]').bounding_box()

    def move(key, target, fraction, cancel=False):
        start, end = header(key), header(target)
        y = start["y"] + start["height"]/2
        page.mouse.move(start["x"]+start["width"]/2, y)
        page.mouse.down()
        page.mouse.move(end["x"]+end["width"]*fraction, y, steps=8)
        expect(page.locator("#head .insertBefore, #head .insertAfter")).to_have_count(1)
        if cancel:
            page.keyboard.press("Escape")
        page.mouse.up()

    def tug(key, distance, marker):
        box = header(key)
        x, y = box["x"]+box["width"]/2, box["y"]+box["height"]/2
        page.mouse.move(x, y)
        page.mouse.down()
        page.mouse.move(x+distance, y, steps=5)
        if marker:
            expect(page.locator("#head "+marker+" button")).to_have_attribute("data-field", "artist")
        else:
            expect(page.locator("#head .insertBefore, #head .insertAfter")).to_have_count(0)
        page.mouse.up()

    original = fields()
    assert original[:3] == ["title", "artist", "album"]
    page.locator('#rows [data-field="title"]').first.click()
    for offset, height, delta in [(-22, .1, 31), (22, .9, 18)]:
        title = header("title")
        x, y = title["x"]+title["width"]+offset, title["y"]+title["height"]*height
        page.mouse.move(x, y)
        assert page.evaluate("([x,y])=>document.elementFromPoint(x,y).getAttribute('aria-label')", [x,y]) == "Resize Title"
        page.mouse.down()
        page.mouse.move(x+delta, y, steps=6)
        page.mouse.up()
        assert abs(header("title")["width"] - title["width"] - delta) < 2
        assert fields() == original
    width = header("title")["width"]
    for key, distance, outside in [("title", 90, False), ("album", -90, False), ("artist", 90, True)]:
        box = header(key)
        x, y = box["x"]+box["width"]/2, box["y"]+box["height"]/2
        page.mouse.move(x, y)
        page.mouse.down()
        page.mouse.move(x+distance, y, steps=6)
        expect(page.locator("#head .insertBefore, #head .insertAfter")).to_have_count(1)
        if outside:
            page.mouse.move(x+distance, y+box["height"])
        else:
            page.mouse.move(x+distance/4, y, steps=5)
        keep = page.locator("#head .movingColumn.keepColumn")
        expect(keep).to_have_count(1)
        assert keep.evaluate("el=>getComputedStyle(el,'::before').content") == '"Keep here"'
        expect(page.locator("#head .insertBefore, #head .insertAfter")).to_have_count(0)
        page.mouse.up()
        expect(keep).to_have_count(0)
        assert fields() == original
    page.evaluate("()=>columnSave")
    assert not page.evaluate("async ()=>(await call('config')).columnOrder")
    expect(page.locator('#head [aria-sort="ascending"] button')).to_have_attribute("data-field", "artist")
    print("PASS Keep here on return from either direction or release outside, no saved order or sort change")
    tug("title", 7, None)
    assert fields() == original
    tug("title", 11, ".insertAfter")
    assert fields() == ["artist", "title"] + original[2:]
    tug("title", -11, ".insertBefore")
    assert fields() == original and abs(header("title")["width"] - width) < 2
    move("title", "album", .8, cancel=True)
    assert fields() == original
    move("title", "album", .8)
    moved = ["artist", "album", "title"] + original[3:]
    assert fields() == moved and abs(header("title")["width"] - width) < 2
    assert page.locator("#rows .row.selected > span").evaluate_all("els => els.map(e=>e.dataset.field)") == moved
    page.wait_for_function("async () => (await call('config')).columnOrder?.startsWith('artistDisplay|artist|album|title|')")
    move("title", "artist", .2)
    assert fields() == original
    page.wait_for_function("async () => (await call('config')).columnOrder?.startsWith('artistDisplay|title|artist|album|')")
    expect(page.locator('#head [aria-sort="ascending"] button')).to_have_attribute("data-field", "artist")
    print("PASS resizing 22px either side, 11px swaps both ways, long drags, Escape, selection, sorting and saved order")


def check(dotnet):
    with ThreadingHTTPServer(("127.0.0.1", 0), Server) as server, tempfile.TemporaryDirectory() as profile:
        server.next_sent = Event()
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
                sources = page.locator("#sourcesRail")
                divider = page.locator("#sourcesSplitter")
                default_width = sources.bounding_box()["width"]
                assert abs(divider.bounding_box()["height"] - sources.bounding_box()["height"]) < 2
                for height, distance in ((0.02, 160), (0.5, 100), (0.98, -80)):
                    before = sources.bounding_box()["width"]
                    drag_divider(page, divider, distance, height)
                    assert abs(sources.bounding_box()["width"] - before - distance) < 2
                page.wait_for_function("async () => Number((await call('config')).sidebarWidth) === document.getElementById('sourcesRail').offsetWidth")
                divider.dblclick()
                page.wait_for_function("async () => !(await call('config')).sidebarWidth")
                assert abs(sources.bounding_box()["width"] - default_width) < 2
                sorted_header = page.locator('#head [aria-sort="ascending"], #head [aria-sort="descending"]')
                expect(sorted_header.locator("button")).to_have_attribute("data-field", "artist")
                check_columns(page)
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
                for bold in [True, False]:
                    page.evaluate("bold=>document.documentElement.classList.toggle('boldText',bold)", bold)
                    name, *categories = page.evaluate("""()=>['#navLinks button','#navPlaylists > summary','#navLibrary','#navRadio']
                        .map(s=>Number(getComputedStyle(document.querySelector(s)).fontWeight))""")
                    assert name < min(categories), (name, categories)
                print("PASS playlist names lighter than categories, including bold text mode")
                def check_title_sort(first, last):
                    titles = page.locator('#rows [data-field="title"]')
                    for direction, glyph, expected in (("ascending", "▲", [first, last]), ("descending", "▼", [last, first])):
                        title_header.click()
                        expect(sorted_header).to_have_attribute("aria-sort", direction)
                        expect(sorted_header.locator(".sortIndicator")).to_have_text(glyph)
                        expect(titles).to_have_text(expected)

                check_title_sort("Track 28", "Track 29")
                title_header.click()
                page.locator('#rows [data-field="title"]').first.click()
                page.locator("#inspect").click()
                expect(page.locator("#detailTitle")).to_have_text("Track 28")
                expect(page.locator("#detailArt")).to_be_visible()
                expect(page.locator("#detailAlbum")).to_contain_text("Motion")
                expect(page.locator("#detailRange")).to_be_hidden()
                expect(page.locator("#detailPath")).to_be_visible()
                expect(page.locator("#detailPath")).to_contain_text("Mira/Motion/Track 28.wav")
                page.locator("#detailFile summary").click()
                expect(page.locator("#detailPath")).to_be_hidden()
                page.locator("#detailFile summary").click()
                expect(page.locator("#detailPath")).to_be_visible()
                splitter = page.locator("#inspectorSplitter")
                drag_divider(page, splitter, -250)
                pane = page.locator("#inspector")
                wide = pane.bounding_box()["width"]
                assert wide > 460
                page.wait_for_function("async () => Number((await call('config')).detailsWidth) > 460")
                divider.press("ArrowRight")
                assert abs(sources.bounding_box()["width"] - default_width - 16) < 2
                assert abs(pane.bounding_box()["width"] - wide) < 2
                divider.press("Enter")
                page.set_viewport_size({"width": 740, "height": 580})
                page.wait_for_function("() => document.getElementById('inspector').offsetWidth < 460")
                assert page.locator("#trackLibrary").bounding_box()["width"] >= 220
                page.set_viewport_size({"width": 1280, "height": 720})
                page.wait_for_function("() => document.getElementById('inspector').offsetWidth > 460")
                assert abs(pane.bounding_box()["width"]-wide) < 2
                splitter.press("ArrowRight")
                assert pane.bounding_box()["width"] < wide
                splitter.press("Enter")
                page.wait_for_function("async () => !(await call('config')).detailsWidth")
                page.locator("#detailFavorite").click()
                expect(page.locator("#detailFavorite")).to_have_attribute("aria-pressed", "true")
                page.locator("#lyricsTab").click()
                expect(page.locator("#lyricsText")).to_contain_text("First verse")
                page.locator("#detailsTab").click()
                page.locator("#detailAdd").click()
                page.locator("#queueTab").click()
                expect(page.locator("#inspectorQueue")).to_contain_text("Track 28")
                page.locator("#collapseInspector").click()
                expect(page.locator("#inspector")).to_be_hidden()
                page.locator('#rows [data-field="artist"] button').first.click()
                expect(page.locator("#releaseCards button")).to_have_count(1)
                page.locator("#creditBack").click()
                expect(page.locator("#heading")).to_have_text("Favorites")
                shuffle = page.locator("#shuffle")
                assert shuffle.evaluate("button => button.previousElementSibling.id === 'next'")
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
                def space(selector, paused):
                    page.locator(selector).first.press("Space")
                    expect(page.locator("#play")).to_have_attribute("aria-label", "Play" if paused else "Pause")
                    assert page.locator("#audio").evaluate("a=>a.paused") == paused
                    expect(page.locator("#now")).to_have_text("Track 28")

                # Browsing a different track must not change what Space controls.
                page.locator('#rows [data-field="title"]').last.click()
                page.locator("#inspect").click()
                page.locator("#detailsTab").click()
                expect(page.locator("#detailTitle")).to_have_text("Track 29")
                space("#detailMore", True)
                expect(page.locator("#menu")).to_be_hidden()
                page.locator("#lyricsTab").click()
                space("#lyricsPanel", False)
                page.locator("#queueTab").click()
                queue = page.locator("#inspectorQueue")
                queue.press("End")
                expect(queue).to_have_attribute("aria-activedescendant", "inspectorTrack1")
                space("#inspectorQueue", True)
                expect(queue).to_have_attribute("aria-activedescendant", "inspectorTrack1")
                space("#queueTab", False)
                space("#collapseInspector", True)
                expect(pane).to_be_visible()
                page.locator("#collapseInspector").click()
                space("#inspect", False)
                expect(pane).to_be_hidden()
                space("#navLibrary", True)
                expect(page.locator("#heading")).to_have_text("Favorites")
                space("#rows .creditLink", False)
                space("#cover", True)
                expect(page.locator("#albumPanel")).to_be_hidden()
                page.locator("#search").press("Space")
                expect(page.locator("#search")).to_have_value(" ")
                assert page.locator("#audio").evaluate("a=>a.paused")
                page.locator("#search").fill("")
                page.locator("#play").focus()
                page.keyboard.down("Space")
                page.keyboard.down("Space")
                page.keyboard.up("Space")
                expect(page.locator("#play")).to_have_attribute("aria-label", "Pause")
                print("PASS Space controls current audio from Details, Lyrics, Queue and player controls; typing and repeat preserved")
                shuffle.click()
                expect(shuffle).to_have_attribute("aria-pressed", "true")
                expect(page.locator("#now")).to_have_text("Track 28")
                assert page.locator("#audio").evaluate("a => !a.paused && a.currentTime > 0")
                assert server.next_sent.wait(timeout=5), "next song was not prefetched"
                server.offline = True
                page.locator("#next").click()
                expect(page.locator("#now")).to_have_text("Track 29")
                page.wait_for_function("() => !opening && playing?.title === 'Track 29' && !audio.paused && audio.currentTime > 0",
                                       timeout=5000)
                server.offline = False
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
