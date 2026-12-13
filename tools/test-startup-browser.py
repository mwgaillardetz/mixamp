"""Exercise the Mac web UI and real library service with a delayed startup handshake.

Run after building src/Mac; requires Python Playwright and Microsoft Edge on Windows.
Only the disposable fixture profile and loopback Plex fixture are used.
"""
import argparse
import asyncio
import json
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import urllib.request

from playwright.async_api import async_playwright

ROOT = Path(__file__).resolve().parents[1]


async def check(dotnet):
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 32491))
    with tempfile.TemporaryDirectory(prefix="mixamp-startup-") as directory:
        profile = Path(directory)
        mock = subprocess.Popen([sys.executable, str(ROOT / "tools/mock_plex.py"), "--count", "4097"],
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        service = None
        try:
            for _ in range(100):
                try:
                    request = urllib.request.Request("http://127.0.0.1:32491/identity", headers={"X-Plex-Token": "fixture-only"})
                    with urllib.request.urlopen(request, timeout=1):
                        break
                except OSError:
                    await asyncio.sleep(.1)
            else:
                raise RuntimeError("Plex fixture did not start")
            service = subprocess.Popen([dotnet, str(ROOT / "src/Mac/bin/Release/net10.0/Mixamp.dll"),
                                        "--fixture-host", str(profile)], stdout=subprocess.PIPE,
                                       stderr=subprocess.STDOUT, text=True)
            url = await asyncio.wait_for(asyncio.to_thread(service.stdout.readline), 20)
            assert url.startswith("http://127.0.0.1:"), url
            url = url.strip()
            origin = url.split("/launch/")[0]
            async with async_playwright() as playwright:
                browser = await playwright.chromium.launch(channel="msedge", headless=True)
                context = await browser.new_context(viewport={"width": 1120, "height": 720})
                await context.request.get(url)

                async def command(action, **values):
                    result = await context.request.post(origin + "/command", data=json.dumps(dict(action=action, **values)),
                        headers={"Content-Type": "application/json", "X-Mixamp": "app", "Origin": origin})
                    assert result.ok, await result.text()
                    return await result.json()

                await command("demo")
                await command("songs", id="artist", extra="1")
                for cache_missing in (True, False):
                    await command("setting", id="startupUpdates", value="on" if cache_missing else "off")
                    if cache_missing:
                        for cache in (profile / "browse-cache").glob("*.json"):
                            cache.unlink()
                    page = await context.new_page()
                    errors = []
                    page.on("pageerror", lambda error: errors.append(str(error)))
                    started, release = asyncio.Event(), asyncio.Event()
                    update_checks = []

                    async def delay_resume(route):
                        if route.request.post_data_json.get("action") == "checkUpdates":
                            update_checks.append(release.is_set())
                            await route.fulfill(json={"available": False, "installed": "2.12.0"})
                            return
                        if route.request.post_data_json.get("action") == "resume":
                            started.set()
                            await release.wait()
                        await route.continue_()

                    await page.route("**/command", delay_resume)
                    await page.goto(url, wait_until="domcontentloaded")
                    await asyncio.wait_for(started.wait(), 15)
                    if cache_missing:
                        await page.locator("#setupBusy").wait_for(state="visible")
                        assert await page.locator(".body").evaluate("node => node.inert")
                        await page.screenshot(path=str(ROOT / "artifacts/mac-first-setup.png"))
                    else:
                        await page.locator("#rows .row").first.wait_for()
                        assert not await page.evaluate("setupBusy || connected")
                        await page.locator("#rows .row").first.click()
                        await page.keyboard.press("ArrowDown")
                        assert await page.evaluate("selection.size > 0")
                        await page.screenshot(path=str(ROOT / "artifacts/mac-cached-startup.png"))
                    release.set()
                    for _ in range(150):
                        if await page.evaluate("connected && !reconnecting && !setupBusy"):
                            break
                        await asyncio.sleep(.2)
                    else:
                        raise AssertionError(await page.locator("#status").inner_text())
                    await page.locator("#rows .row").first.wait_for()
                    assert not errors, errors
                    assert await page.evaluate("rowCount()") == 4097
                    assert update_checks == ([False] if cache_missing else []), update_checks
                    print("PASS " + ("first setup blocks interaction until complete" if cache_missing else
                                     "cached rows can be selected before reconnect completes"), flush=True)
                    await page.close()
                await browser.close()
        finally:
            for process in (service, mock):
                if process is not None:
                    process.terminate()
                    process.wait(timeout=10)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    asyncio.run(check(args.dotnet))
