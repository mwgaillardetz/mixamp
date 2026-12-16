"""Exercise Fix Match against disposable Plex, mapped files and the Mac backend.

Run after building src/Mac in Release: python tools/test-fix-match.py /path/to/dotnet [--large]
Requires mutagen; sends no requests outside loopback.
"""
from http.server import ThreadingHTTPServer
from pathlib import Path
from types import SimpleNamespace
from urllib.error import HTTPError
from urllib.request import Request, build_opener, HTTPCookieProcessor
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading

from mutagen import File
from mutagen.id3 import COMM, USLT
import mock_plex

ROOT = Path(__file__).resolve().parents[1]
EDITION = "Night Lines (Anniversary Edition)"
ARTIST = "The Session Band"
TITLES = ("Signal Room", "Night Ferry", "Open Rehearsal")


def fast_start(path):
    # The tiny fixture has one chunk and moov after mdat. Move the metadata
    # before the audio so enlarging the tags MUST change the chunk offset.
    data = path.read_bytes()
    audio, metadata = (data.index(marker)-4 for marker in (b"mdat", b"moov"))
    moov = bytearray(data[metadata:])
    offset = moov.index(b"stco")+12
    assert int.from_bytes(moov[offset-4:offset], "big") == 1
    moov[offset:offset+4] = (int.from_bytes(moov[offset:offset+4], "big")+len(moov)).to_bytes(4, "big")
    path.write_bytes(data[:audio]+moov+data[audio:metadata])
    song = File(path)
    song["©lyr"] = ["Preserve these lyrics"]
    song.save(padding=lambda _: 0)


def m4a_chunk(data):
    offset = data.index(b"stco")+12
    start = int.from_bytes(data[offset:offset+4], "big")
    assert start == data.index(b"mdat")+4
    return data[start:]


class Music(mock_plex.Library):
    def __init__(self, root):
        super().__init__(root, 40123 if "--large" in sys.argv else 4, SimpleNamespace(revoked=False, deny_writes=False, multiple=False,
                                                no_station=False, lose_ack=False))
        self.originals = {}
        for i, source in enumerate(("flac.flac", "libmp3lame.mp3", "aac.m4a"), 1):
            path = root / f"compilation-{i}{Path(source).suffix}"
            shutil.copyfile(ROOT / "tests/fixtures" / source, path)
            self.originals[i] = self.versions[i] = path
        mp3 = File(self.originals[2])
        mp3.tags.add(COMM(encoding=1, lang="eng", desc="", text="original comment"))
        mp3.tags.add(USLT(encoding=1, lang="eng", desc="", text="preserved lyrics"))
        mp3.save(v2_version=3, v1=2)
        fast_start(self.originals[3])
        self.manifest_reads = 0
        self.track_refreshes = []
        self.catalog_checks = []
        self.catalog_mode = ""
        self.disk_checks = 0
        self.audio_reads = 0
        self.pending_ids = set()
        self.server_version = "1.42.1.1234-fixture"
        self.artist["a"] = "Various Artists"
        self.stale_album = False
        self.rekey = False

    def target(self, i):
        return self.root / ARTIST / EDITION / f"01-{i:02} - {TITLES[i-1]}{self.originals[i].suffix}"

    def track(self, i):
        if i > 4:
            return dict(type="track", ratingKey=str(i), librarySectionID="1", title=f"Unrelated track {i}",
                        grandparentTitle="Other performer", parentTitle="Other album", originalTitle="", index=1,
                        parentIndex=1, year=2001, duration=209800, grandparentRatingKey="e", parentRatingKey="c")
        if i == 4:
            return super().track(i) | dict(parentTitle=EDITION, title="Album opener", parentIndex=2)
        moved = not self.originals[i].exists()
        self.versions[i] = self.target(i) if moved else self.originals[i]
        t = super().track(i)
        path = self.versions[i]
        t["Media"][0].update(container=path.suffix[1:], audioCodec=path.suffix[1:])
        t["Media"][0]["Part"][0]["file"] = "/demo/" + path.relative_to(self.root).as_posix()
        t.update(originalTitle=ARTIST + " feat. Mira" if i == 1 else ARTIST, index=i+10)
        if moved:
            tags = File(path, easy=True)
            t.update(title=tags["title"][0], originalTitle=tags["artist"][0], grandparentTitle=tags["albumartist"][0],
                     parentTitle=tags["album"][0], index=int(tags["tracknumber"][0].split("/")[0]),
                     parentIndex=int(tags["discnumber"][0].split("/")[0]),
                     year=int(tags["date"][0]), parentRatingKey="b")
            if self.stale_album or i in self.pending_ids:
                t["parentTitle"] = "Room Tapes"
        if self.rekey and i in (1, 2):
            t["ratingKey"] = str(100+i)
        return t


def server_for(music):
    class Server(mock_plex.handler(music)):
        def route(self):
            key = self.path.split("?")[0].split("/")[-1]
            if "checkFiles=1" in self.path:
                music.disk_checks += 1
            if self.path.startswith("/parts/"):
                music.audio_reads += 1
            if self.path.startswith("/library/metadata/") and "excludeElements=Stream" in self.path:
                music.catalog_checks.append(key)
                assert self.headers["X-Plex-Container-Size"] == str(len(key.split(",")))
                if key == "1,2" and music.catalog_mode == "sparse":
                    return self.respond(200, dict(Metadata=[music.track(2)]))
                if key == "1,2" and music.catalog_mode == "foreign":
                    return self.respond(200, dict(Metadata=[music.track(2), music.track(1) | dict(librarySectionID="999")]))
                if key == "1,2" and music.catalog_mode == "missing":
                    return self.respond(404)
            if self.path == "/identity":
                return self.respond(200, dict(machineIdentifier="mixamp-demo", version=music.server_version))
            if "excludeElements=Media" in self.path:
                music.manifest_reads += 1
            if self.path.startswith("/library/metadata/") and key == "refresh":
                music.track_refreshes.append(self.path)
                return self.respond(200)
            if self.command == "DELETE":
                music.delete_requests += 1
                return self.respond(403)
            if music.rekey and self.path.startswith("/library/metadata/"):
                ids = key.split(",")
                if all(i in ("1", "2") for i in ids):
                    return self.respond(200, dict(Metadata=[dict(type="track", ratingKey=i, librarySectionID="1",
                        deletedAt=1, Media=[]) for i in ids]))
                if all(i in ("101", "102", "3", "4") for i in ids):
                    return self.respond(200, dict(Metadata=[music.track(int(i)%100) for i in ids]))
            if self.path.split("?")[0] == "/library/metadata/b":
                return self.respond(200, dict(Metadata=[dict(type="album", ratingKey="b", librarySectionID="1",
                    title=EDITION, parentTitle=ARTIST, year=2024)]))
            # The release listing supplies the target order. The third song is a
            # different version with the same title and must not be suggested.
            if self.path.startswith("/library/metadata/b/children"):
                rows = [music.track(i) | dict(parentRatingKey="b", parentTitle=EDITION, grandparentTitle=ARTIST, originalTitle=ARTIST,
                        parentIndex=1, index=i, duration=300000 if i == 3 else 260000) for i in range(1, 4)]
                return self.respond(200, dict(offset=0, totalSize=4, Metadata=rows+[music.track(4)]))
            return super().route()
    return ThreadingHTTPServer(("127.0.0.1", 32491), Server)


def connect(url, root, profile):
    origin = url.split("/launch/")[0]
    client = build_opener(HTTPCookieProcessor())
    client.open(url).close()

    def command(action, **args):
        if action == "matchOpen":
            args.setdefault("extra", connection["libraryInstance"])
        req = Request(origin+"/command", data=json.dumps(dict(action=action, **args)).encode(),
                      headers={"Origin": origin, "X-Mixamp": "app", "Content-Type": "application/json"})
        with client.open(req, timeout=15) as response:
            return json.load(response)

    connection = command("demo")
    command("setting", id="startupUpdates", value="off")
    set_mapping(profile, root)
    return command


def set_mapping(profile, folder):
    with sqlite3.connect(profile / "preferences.db") as db:
        scope = db.execute("SELECT v FROM prefs WHERE k='lastScope'").fetchone()[0]
        db.execute("INSERT OR REPLACE INTO prefs VALUES(?,?,?)",
                   (scope, "mappings", json.dumps([dict(ServerRoot="/demo", Share=str(folder))] if folder else [])))


def check(command, music):
    def refused(action, **args):
        try:
            command(action, **args)
        except HTTPError as exc:
            assert exc.code == 400, exc.read()
            return
        raise AssertionError(f"{action} unexpectedly succeeded")

    before = [p.read_bytes() for p in music.originals.values()]
    refused("matchOpen", id="1", extra="previous-library")
    refused("matchOpen", id="1", value="/demo/previous-track.flac")
    music.options.multiple = True
    refused("matchOpen", id="1")
    music.options.multiple = False
    initial_reads = music.manifest_reads
    if music.count > 40000:
        assert initial_reads >= 40
    opened = command("matchOpen", id="1")
    token = opened["token"]
    assert opened["artist"] == ARTIST
    current = command("matchSearch", id=token, local=True, value=ARTIST, extra=TITLES[0])
    assert any(r["title"] == "Room Tapes" for r in current), current
    releases = command("matchSearch", id=token, local=True, value=ARTIST, searchField="Night Lines")
    edition = next(r for r in releases if r["title"] == EDITION)
    songs = command("matchSongs", id=token, value=edition["key"])
    assert songs["suggested"] == 0
    rows = command("matchChoose", id=token, offset=0)
    assert [r["track"]["id"] for r in rows] == ["1", "2"], rows
    refused("matchPreview", id=token, ids=["2"])
    refused("matchPreview", id=token, ids=["1", "3"])
    one = command("matchPreview", id=token, ids=["1"])
    assert len(one["items"]) == 1
    assert one["items"][0]["tags"]["ARTIST"] == ARTIST+" feat. Mira"
    assert one["items"][0]["destination"] == f"/demo/{ARTIST}/{EDITION}/01-01 - Signal Room.flac"
    assert not music.target(1).parent.exists()
    print("PASS edition choice, featured artist, unique related tracks and read-only preview")

    profile = music.root / "profile"
    for folder in (music.root / "disconnected-volume/Music", None):
        set_mapping(profile, folder)
        draft = command("matchPreview", id=token, ids=["1", "2"])
        assert draft["token"] is None and draft["accessHint"] and len(draft["items"]) == 2, draft
        assert draft["items"][0] == one["items"][0]
        refused("matchApply", id=one["token"])
        refused("matchVerify", id=token, ids=["2"])
    set_mapping(profile, music.root)
    verified = command("matchVerify", id=token, ids=["1", "2"])
    assert verified["token"] and verified["items"] == draft["items"]
    assert before == [p.read_bytes() for p in music.originals.values()] and not music.target(1).exists()
    print("PASS missing or disconnected mapping allows offline review, never Apply; recheck issues a fresh approval")

    # A later unsupported tag must not allow the first track to be applied.
    path = music.originals[2]
    path.write_bytes(before[1][:5]+b"\x80"+before[1][6:])
    try:
        command("matchPreview", id=token, ids=["1", "2"])
        raise AssertionError("incompatible ID3 header passed preview")
    except HTTPError as exc:
        reason = json.load(exc)["error"]
        assert "No files changed" in reason and TITLES[1] in reason, reason
    path.write_bytes(before[1])
    refused("matchApply", id=verified["token"])
    assert not music.scan_paths and not music.target(1).exists()
    print("PASS incompatible optional track caught before approval; no write or Plex scan")

    def preview():
        return command("matchPreview", id=token, ids=["1", "2"])["token"]

    attempted = preview()
    music.target(2).parent.mkdir(parents=True)
    music.target(2).write_bytes(b"occupied")
    refused("matchApply", id=attempted)
    assert music.target(2).read_bytes() == b"occupied"
    refused("matchPreview", id=token, ids=["1", "2"])
    music.target(2).unlink()
    for i in (1, 2):
        attempted = preview()
        path = music.originals[i]
        stat = path.stat()
        data = before[i-1]
        path.write_bytes(data[:-1]+bytes([data[-1]^1]))
        os.utime(path, ns=(stat.st_atime_ns, stat.st_mtime_ns))
        refused("matchApply", id=attempted)
        assert path.read_bytes() != data and not music.target(1).exists()
        path.write_bytes(data)
    print("PASS same-size changes with preserved timestamps invalidate approval")
    attempted = preview()
    music.changes[2] = dict(title="Changed since preview")
    refused("matchApply", id=attempted)
    music.changes.clear()
    assert before == [p.read_bytes() for p in music.originals.values()]
    print("PASS preflight catches later collisions and stale metadata before writing any track")
    attempted = preview()
    manifest = music.manifest_reads
    music.pending_ids.add(2)
    result = command("matchApply", id=attempted)
    assert "byte for byte" in result["message"] and "old paths" in result["message"]
    assert result["watch"] and result["pending"] and list(result["updated"]) == ["1"], result
    assert "1 of 2 matches" in result["message"] and "Room Tapes" in result["message"]
    assert music.catalog_checks == ["1,2"] and music.disk_checks == 0
    reads = music.audio_reads
    music.pending_ids.clear()
    checked = command("matchWatch", id=token)
    assert "byte for byte" in checked["message"] and "old paths" in checked["message"]
    assert checked["indexed"] and not checked["watch"] and list(checked["updated"]) == ["2"], checked
    assert music.catalog_checks == ["1,2", "2"] and music.disk_checks == 0 and music.audio_reads == reads
    refused("matchWatch", id=token)
    print("PASS one catalog read for both tracks; automatic check reads only the pending ID, no disk probes or audio")
    refused("matchApply", id=attempted)
    for i in (1, 2):
        assert not music.originals[i].exists()
        tag = File(music.target(i), easy=True)
        assert tag["album"] == [EDITION] and tag["title"] == [TITLES[i-1]]
        assert tag["albumartist"] == [ARTIST] and int(tag["tracknumber"][0].split("/")[0]) == i, tag
    flac = File(music.target(1))
    assert flac.pictures and flac["replaygain_track_gain"] == ["-2 dB"]
    mp3 = File(music.target(2))
    assert flac["artist"] == [ARTIST+" feat. Mira"] and mp3.tags.getall("APIC")
    assert mp3.tags.getall("USLT")[0].text == "preserved lyrics"
    assert mp3.tags.getall("COMM")[0].text == ["original comment"]
    assert before[1][-128:-125] == b"TAG" and music.target(2).read_bytes()[-128:] == before[1][-128:]
    assert music.originals[3].read_bytes() == before[2]
    album_folder = f"/demo/{ARTIST}/{EDITION}"
    assert music.delete_requests == 0 and music.scan_paths == [album_folder], music.scan_paths
    assert music.manifest_reads == manifest == initial_reads
    print(f"PASS {music.count:,} tracks: no index reload during Fix Match, only the destination album requested")
    print("PASS verified tag edits, numbered file moves, retained artwork, scan, confirmation and replay protection")
    music.catalog_mode = "foreign"
    foreign = command("matchStatus", id=token)
    assert foreign["pending"] and not foreign["updated"]
    music.catalog_mode = "sparse"
    assert command("matchStatus", id=token)["indexed"]
    assert music.catalog_checks[-2:] == ["1,2", "1"]
    print("PASS sparse results recheck only the missing key; a foreign-library row never confirms a match")
    music.rekey = True
    music.catalog_mode = "missing"
    rekeyed = command("matchStatus", id=token)
    music.catalog_mode = ""
    assert rekeyed["indexed"] and rekeyed["updated"]["1"]["id"] == "101" and rekeyed["updated"]["2"]["id"] == "102"
    assert music.catalog_checks[-2:] == ["1,2", "101,102"] and music.disk_checks == 0
    assert music.scan_paths == [album_folder] and music.audio_reads == reads and music.manifest_reads == manifest
    print("PASS changed Plex IDs verified by exact destination and batched replacement keys, no rescan")
    command("apply", id=command("undo")["id"])
    assert before == [p.read_bytes() for p in music.originals.values()]
    music.server_version = "1.19.1.1111-old"
    command("apply", id=command("redo")["id"])
    assert music.target(1).exists() and music.target(2).exists()
    assert music.scan_paths == [album_folder]*2, "an older server may ignore path and rescan everything"
    music.server_version = "1.42.1.1234-fixture"
    command("apply", id=command("undo")["id"])
    assert before == [p.read_bytes() for p in music.originals.values()] and not music.delete_requests
    assert music.scan_paths == [album_folder]*3, music.scan_paths
    print("PASS Undo and Redo handle re-keyed tracks without deleting Plex entries; original paths and bytes restored")
    token = command("matchOpen", id="3")["token"]
    command("matchSearch", id=token, local=True, value=ARTIST, searchField="Night Lines")
    command("matchSongs", id=token, value=edition["key"])
    command("matchChoose", id=token, offset=2)
    bad = bytearray(before[2])
    pos = bad.index(b"stco")+12
    bad[pos:pos+4] = bytes(4)
    music.originals[3].write_bytes(bad)
    refused("matchPreview", id=token, ids=["3"])
    assert music.originals[3].read_bytes() == bad and not music.target(3).exists()
    music.originals[3].write_bytes(before[2])
    single = command("matchPreview", id=token, ids=["3"])
    music.stale_album = True
    scans = music.scan_paths.copy()
    manifest = music.manifest_reads
    result = command("matchApply", id=single["token"], value="defer")
    assert result["pending"] and not result["indexed"] and not music.delete_requests, result
    assert not result["watch"] and not result["partial"] and "No Plex update" in result["message"]
    refused("matchWatch", id=token)
    assert command("matchStatus", id=token)["pending"]
    music.stale_album = False
    assert command("matchStatus", id=token)["indexed"]
    assert music.scan_paths == scans and not music.track_refreshes and music.manifest_reads == manifest
    m4a = File(music.target(3))
    assert m4a["©alb"] == [EDITION] and m4a["©lyr"] == ["Preserve these lyrics"]
    after = music.target(3).read_bytes()
    assert after.index(b"mdat") != before[2].index(b"mdat") and m4a_chunk(after) == m4a_chunk(before[2])
    assert before[:2] == [music.originals[i].read_bytes() for i in (1, 2)]
    command("apply", id=command("undo")["id"])
    assert music.originals[3].read_bytes() == before[2] and music.scan_paths == scans
    print("PASS fast-start M4A pointers, audio and lyrics preserved; deferred apply, status and undo request no scans")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        profile = root / "profile"
        music = Music(root)
        with server_for(music) as server:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            host = subprocess.Popen([sys.argv[1] if len(sys.argv)>1 else "dotnet",
                ROOT / "src/Mac/bin/Release/net10.0/Mixamp.dll", "--fixture-host", profile],
                stdout=subprocess.PIPE, text=True)
            try:
                check(connect(host.stdout.readline().strip(), root, profile), music)
            finally:
                host.terminate()
                host.wait(timeout=10)
                server.shutdown()
