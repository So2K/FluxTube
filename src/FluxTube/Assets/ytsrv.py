"""FluxTube stream resolver: one warm yt-dlp kept alive, so each video costs only its own requests.

argv: <cache dir> <deno executable or empty> <worker threads>
stdin:  one JSON per line {"id": "...", "url": "...", "format": "...", "cookies": "path|null", "proxy": "...", "mark": bool}
stdout: one JSON per line {"id", "ok", "video", "audio", "headers", "title", "duration", "video_avail", "audio_avail", "ms", "error"}
"""
import json
import os
import queue
import sys
import threading
import time

import yt_dlp

try:
    # yt-dlp can keep the pre-processed player script between videos but ships with that switched off;
    # with it on, the JavaScript challenge takes ~0.5 s per video instead of ~1.5 s
    from yt_dlp.extractor.youtube.jsc._builtin import ejs as _ejs
    for _c in vars(_ejs).values():
        if isinstance(_c, type) and hasattr(_c, "_ENABLE_PREPROCESSED_PLAYER_CACHE"):
            _c._ENABLE_PREPROCESSED_PLAYER_CACHE = True
except Exception:
    pass

out_lock = threading.Lock()
jobs = queue.Queue()
local = threading.local()
CACHE = (sys.argv[1] if len(sys.argv) > 1 else None) or None
DENO = sys.argv[2] if len(sys.argv) > 2 else ""
THREADS = int(sys.argv[3]) if len(sys.argv) > 3 and sys.argv[3].isdigit() else 2
# the watch page, its initial data and the client configs are ~1.5 MB and 2-3 round trips we do not need for stream links
FAST_SKIP = ["webpage", "initial_data", "configs"]
# Signed-in extraction needs the player script address, which only the client config (0.2 s) carries. The watch page
# (about 1 s of every resolve) is not needed for it: with FAST_SKIP a signed-in resolve failed at once and fell back to the full one.
MID_SKIP = ["webpage", "initial_data"]


def emit(obj):
    line = json.dumps(obj, ensure_ascii=True)
    with out_lock:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()


class _SilentLogger:
    def debug(self, msg): pass
    def info(self, msg): pass
    def warning(self, msg): pass
    def error(self, msg): pass


_SILENT_LOGGER = _SilentLogger()


def _is_network_error(err_l):
    return any(k in err_l for k in (
        "timed out", "timeout", "transporterror", "connection",
        "failed to resolve", "name or service", "unreachable",
        "reset by peer", "access permissions", "proxyerror",
    ))


def ydl_for(cookies, proxy, fmt, mark, fast, silent=False):
    try:
        cookie_stamp = os.stat(cookies).st_mtime_ns if cookies else None
    except OSError:
        cookie_stamp = None
    key = (cookies, cookie_stamp, proxy, fmt, mark, fast, silent)
    cache = getattr(local, "ydls", None)
    if cache is None:
        cache = local.ydls = {}
    if key in cache:
        return cache[key]
    if len(cache) >= 12:
        cache.clear()
    opts = {
        "quiet": True,
        "no_warnings": True,
        "skip_download": True,
        "noplaylist": True,
        "format": fmt,
        "mark_watched": mark,
        "cachedir": CACHE,
        "socket_timeout": 8,
        "retries": 1,
        "extractor_retries": 1,
        # Fast path skips HLS for low-latency VOD; full fallback keeps HLS enabled for LIVE streams & HLS-only videos!
        "extractor_args": {"youtube": {"skip": ["hls", "translated_subs"] if fast else ["translated_subs"], "player_skip": (MID_SKIP if fast == "mid" else FAST_SKIP) if fast else []}},
    }
    if silent:
        opts["logger"] = _SILENT_LOGGER
    if cookies:
        opts["cookiefile"] = cookies
    if proxy:
        opts["proxy"] = proxy
    if DENO:
        opts["js_runtimes"] = {"deno": {"path": DENO}}
    ydl = yt_dlp.YoutubeDL(opts)
    cache[key] = ydl
    return ydl


def pick(info):
    req = info.get("requested_formats")
    if req:
        v = next((f for f in req if f.get("vcodec") not in (None, "none")), req[0])
        a = next((f for f in req if f.get("acodec") not in (None, "none") and f is not v), None)
        return v, a
    return info, None


def extract(job, fast, fmt_override=None, no_cookies=False, silent=False):
    cookies = None if no_cookies else job.get("cookies")
    fmt = fmt_override or job.get("format") or "bv*[height<=?1080]+ba/b"
    ydl = ydl_for(cookies, job.get("proxy"), fmt, bool(job.get("mark")), fast, silent=silent)
    return ydl.extract_info(job["url"], download=False)


def work():
    while True:
        job = jobs.get()
        t0 = time.time()
        exact = bool(job.get("exact"))
        try:
            try:
                # Suppress speculative stderr spam on the fast path; real failures are logged on the fallback.
                info = extract(job, True, silent=True)
            except Exception as e:
                err_l = str(e).lower()
                # A full extraction cannot fix an account challenge or a dead network; repeating it only blocks the worker.
                if "sign in to confirm" in err_l or "not a bot" in err_l or _is_network_error(err_l):
                    raise
                try:
                    try:
                        info = extract(job, "mid", silent=True)  # no watch page: about a second faster than the full one
                    except Exception as em:
                        if _is_network_error(str(em).lower()):
                            raise
                        info = extract(job, False, silent=not exact)  # full extraction (includes HLS for live / SABR-only videos!)
                except Exception as e2:
                    err2_l = str(e2).lower()
                    if _is_network_error(err2_l) or exact:
                        raise
                    if "requested format is not available" in err2_l or "no video formats" in err2_l:
                        info = extract(job, False, fmt_override="bv*+ba/b")
                    elif job.get("cookies") and "private" not in err2_l and "members" not in err2_l and "age" not in err2_l:
                        # Retry once anonymously if stale/soft-flagged cookies caused the refusal
                        info = extract(job, False, fmt_override="bv*+ba/b", no_cookies=True)
                    else:
                        raise
            v, a = pick(info)
            qualities = []
            vh = int(v.get("height") or 0)
            # ABR starter: 2 quality tiers below target (capped at 720p) for instant first frame, then seamless upgrade
            abr_cap = 720 if vh >= 1440 else (480 if vh >= 1080 else (360 if vh >= 720 else 0))
            abr_v = None
            abr_score = (-1, -1)
            for f in (info.get("formats") or ()):
                vc = f.get("vcodec")
                if vc in (None, "none"):
                    continue
                fh = f.get("height") or 0
                fw = f.get("width") or 0
                if fh < 100 and fw < 100:
                    continue
                dr = str(f.get("dynamic_range") or "")
                qualities.append({
                    "w": int(fw),
                    "h": int(fh),
                    "fps": int(round(f.get("fps") or 0)),
                    "hdr": "hdr" in dr.lower() or "hdr" in str(f.get("format_note") or "").lower(),
                    "label": str(f.get("format_note") or ""),
                })
                if abr_cap >= 240 and 240 <= fh <= abr_cap and f.get("url") and f.get("url") != v.get("url"):
                    u = str(f.get("url") or "")
                    if "m3u8" not in u and "/manifest/" not in u and (f.get("acodec") in (None, "none")):
                        # Prefer highest height <= abr_cap, and fast-decode H.264/VP9 over heavy AV1 for instant 1st keyframe
                        vc_l = str(vc).lower()
                        fast_codec = 2 if ("avc" in vc_l or "h264" in vc_l) else (1 if "vp9" in vc_l or "vp09" in vc_l else 0)
                        sc = (int(fh), fast_codec)
                        if sc > abr_score:
                            abr_score = sc
                            abr_v = f
            emit({
                "id": job["id"], "ok": True,
                "video": v.get("url"), "audio": a.get("url") if a else None,
                "abr_video": abr_v.get("url") if abr_v else None,
                "abr_height": int(abr_v.get("height") or 0) if abr_v else 0,
                "abr_avail": (abr_v.get("available_at") or 0) if abr_v else 0,
                "headers": v.get("http_headers") or info.get("http_headers") or {},
                "title": info.get("title"), "duration": info.get("duration"),
                "is_live": bool(info.get("is_live") or info.get("live_status") == "is_live"),
                "height": v.get("height"),
                "qualities": qualities,
                "video_avail": v.get("available_at") or 0, "audio_avail": (a.get("available_at") or 0) if a else 0,
                "loudness_db": (a.get("loudness_db") if a else None) if (a and a.get("loudness_db") is not None) else v.get("loudness_db"),
                "ms": int((time.time() - t0) * 1000),
            })
        except Exception as e:  # report and keep serving
            emit({"id": job.get("id"), "ok": False, "error": str(e)[-400:], "ms": int((time.time() - t0) * 1000)})


def main():
    for _ in range(THREADS):
        threading.Thread(target=work, daemon=True).start()
    emit({"id": "ready", "ok": True, "version": yt_dlp.version.__version__})
    for line in sys.stdin:
        line = line.strip()
        if line:
            try:
                jobs.put(json.loads(line))
            except ValueError:
                pass


if __name__ == "__main__":
    main()
