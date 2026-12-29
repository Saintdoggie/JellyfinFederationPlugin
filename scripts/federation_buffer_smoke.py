#!/usr/bin/env python3
"""Exercise the adaptive player in offline Chromium with a generated H.264 test clip.

Requires ffmpeg with libx264 and a Playwright Chromium installation with H.264.
No Jellyfin credentials or network endpoints are used. Run this separately from
the JS unit suite to verify that actual decoded playback survives a segment gap.
"""

from pathlib import Path
import subprocess
import tempfile
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright


ROOT = Path(__file__).resolve().parents[1]


def check_player(browser, folder, retry_after=False):
    context = browser.new_context(service_workers="block")
    page = context.new_page()
    requests = 0
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))

    def respond(route):
        nonlocal requests
        url = urlsplit(route.request.url)
        if url.netloc != "localhost":
            return route.abort()
        if url.path == "/":
            return route.fulfill(content_type="text/html", body="<body></body>")
        if url.path == "/clip14.ts":
            requests += 1
            if requests <= 4:
                return route.fulfill(status=503, body="Temporary interruption",
                                     headers={"Retry-After": "60"} if retry_after else {})
        name = url.path[1:]
        if "/" in name or not (folder / name).is_file():
            return route.abort()
        mime = "application/vnd.apple.mpegurl" if name.endswith(".m3u8") else "video/mp2t"
        return route.fulfill(content_type=mime, body=(folder / name).read_bytes())

    try:
        page.route("**/*", respond)
        page.goto("http://localhost/")
        page.add_script_tag(path=str(ROOT / "Web/vendor/hls.light.min.js"))
        page.add_script_tag(path=str(ROOT / "Web/client/federation-adaptive.js"))
        page.evaluate("""async () => {
            window.FederationHls = window.Hls;
            const Player = await window.FederationAdaptivePlayer();
            const player = new Player({});
            player.surface = document.body;
            player.viewer = 'viewer';
            player.api = {getCurrentUserId: () => player.viewer, serverAddress: () => location.origin};
            player.policy = {pinned: true};
            player.emit = () => {};
            const entry = await player.openSource({}, '/clip.m3u8', null, 0, 0);
            player.active = entry;
            player.bind(entry);
            const state = window.fixture = {ended:false, peak:0, waits:0, seeks:0, retries:0};
            const video = entry.video;
            video.style.visibility = 'visible';
            video.addEventListener('timeupdate', () => state.peak = Math.max(state.peak, video.currentTime));
            video.addEventListener('ended', () => state.ended = true);
            video.addEventListener('waiting', () => { if (video.currentTime > 0.5) state.waits++; });
            video.addEventListener('seeking', () => state.seeks++);
            entry.hls.on(Hls.Events.ERROR, (_, event) => {
                if (event.fatal && event.details === 'fragLoadError') state.retries++;
            });
            await video.play();
        }""")
        if retry_after:
            page.wait_for_function("window.fixture.retries > 0", timeout=30000)
            page.wait_for_timeout(1800)
            if errors or requests != 4:
                raise RuntimeError("Retry-After was ignored or player raised an error")
            print("PASS the plugin respected Retry-After after the four built-in attempts")
            return
        page.wait_for_function("window.fixture.ended", timeout=40000)
        result = page.evaluate("window.fixture")
        if errors or result["peak"] < 21 or result["retries"] != 1 or requests != 5 or result["seeks"] or result["waits"]:
            raise RuntimeError(f"Unexpected playback result {result}, requests {requests}, browser errors {len(errors)}")
        print("PASS 22 seconds played through four missing segment responses, with no seek or mid-play wait")
    finally:
        context.close()


def main():
    with tempfile.TemporaryDirectory(prefix="federation-hls-") as directory:
        path = Path(directory)
        subprocess.run([
            "ffmpeg", "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=20",
            "-an", "-t", "22", "-c:v", "libx264", "-threads", "2", "-pix_fmt", "yuv420p", "-g", "20",
            "-keyint_min", "20", "-sc_threshold", "0", "-preset", "ultrafast", "-hls_time", "1",
            "-hls_list_size", "0", "-f", "hls", "clip.m3u8"
        ], cwd=path, check=True)
        with sync_playwright() as pw:
            browser = pw.chromium.launch(headless=True)
            try:
                check_player(browser, path)
                check_player(browser, path, retry_after=True)
            finally:
                browser.close()


if __name__ == "__main__":
    main()
