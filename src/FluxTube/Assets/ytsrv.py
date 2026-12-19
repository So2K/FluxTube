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


# --- One JavaScript solver kept alive -------------------------------------------------------------------------------
# yt-dlp starts a new deno process for every video and evaluates the whole 2.5 MB player script in it: about a second
# per resolve, the largest single part. The same solver in one long-lived process, with the evaluated player kept
# between calls, answers in about a millisecond. Any failure falls back to yt-dlp's own one-shot run.
_JSD_TAIL = r"""
const __players = new Map();
const __dec = new TextDecoder(); const __enc = new TextEncoder();
let __buf = "";
function __reply(o) { Deno.stdout.writeSync(__enc.encode(JSON.stringify(o) + "\n")); }
for await (const chunk of Deno.stdin.readable) {
  __buf += __dec.decode(chunk, { stream: true });
  let i;
  while ((i = __buf.indexOf("\n")) >= 0) {
    const line = __buf.slice(0, i); __buf = __buf.slice(i + 1);
    if (!line) continue;
    try {
      const m = JSON.parse(line);
      if (m.player != null) { __players.clear(); __players.set(m.key, { type: m.type, player: m.player }); }
      const p = __players.get(m.key);
      if (!p) { __reply({ type: "need_player" }); continue; }
      const input = p.type === "preprocessed" ? { type: "preprocessed", preprocessed_player: p.player, requests: m.requests }
                                              : { type: "player", player: p.player, requests: m.requests, output_preprocessed: true };
      const out = jsc.default(input);
      if (out.preprocessed_player) { __players.set(m.key, { type: "preprocessed", player: out.preprocessed_player }); }
      __reply(out);
    } catch (e) { __reply({ type: "error", error: String(e && e.stack || e) }); }
  }
}
"""


class _JsDaemon:
    def __init__(self):
        self.proc = None
        self.lock = threading.Lock()
        self.known = set()
        self.path = None

    def _start(self, jcp):
        import re
        import subprocess
        import tempfile
        core = jcp._core_script.code
        # keep the evaluated player between calls (pattern of the minified solver; without a match it still saves the process start)
        m = re.search(r'let (\w+)=e\.type==="player"\?(\w+)\(e\.player\):e\.preprocessed_player,(\w+)=(\w+)\(\1\)', core)
        if m:
            r, f, n, pf = m.groups()
            core = (core[:m.start()]
                    + f'let {r}=e.type==="player"?{f}(e.player):e.preprocessed_player,'
                    + f'{n}=(globalThis.__fx??=new Map).get({r})??(globalThis.__fx.clear(),globalThis.__fx.set({r},{pf}({r})),globalThis.__fx.get({r}))'
                    + core[m.end():])
        src = (jcp._lib_script.code
               + '\nfunction require(name) { const result = (lib?.lib ?? lib)[name]; if (!result) { throw `Missing library: ${name}`; } return result; }\n'
               + core + '\n' + _JSD_TAIL)
        # one file per solver version, shared by every resolver process and left in place (about 150 KB)
        import hashlib
        data = src.encode("utf-8")
        self.path = os.path.join(CACHE or tempfile.gettempdir(), f"fluxtube-jsd-{hashlib.sha1(data).hexdigest()[:12]}.js")
        if not os.path.exists(self.path) or os.path.getsize(self.path) != len(data):
            tmp = f"{self.path}.{os.getpid()}.tmp"
            with open(tmp, "wb") as fh:
                fh.write(data)
            os.replace(tmp, self.path)
        self.proc = subprocess.Popen(
            [jcp.runtime_info.path, "run", "--no-code-cache", "--no-prompt", "--no-remote", "--no-lock",
             "--node-modules-dir=none", "--no-config", "--no-npm", "--cached-only", self.path],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            creationflags=0x08000000 if os.name == "nt" else 0)
        self.known = set()

    def call(self, jcp, key, ptype, player, requests):
        with self.lock:
            for attempt in (0, 1):
                if self.proc is None or self.proc.poll() is not None:
                    self._start(jcp)
                msg = {"key": key, "requests": requests}
                if key not in self.known or attempt:
                    msg["type"] = ptype
                    msg["player"] = player
                try:
                    self.proc.stdin.write((json.dumps(msg) + "\n").encode("utf-8"))
                    self.proc.stdin.flush()
                    line = self.proc.stdout.readline()
                    if not line:
                        raise OSError("solver exited")
                    out = json.loads(line.decode("utf-8"))
                except Exception:
                    try:
                        self.proc.kill()
                    except Exception:
                        pass
                    self.proc = None
                    if attempt:
                        raise
                    continue
                if out.get("type") == "need_player":
                    self.known.discard(key)
                    continue
                self.known.add(key)
                return out
            raise OSError("solver gave no answer")

    def close(self):
        try:
            if self.proc is not None:
                self.proc.kill()
        except Exception:
            pass


_jsd = _JsDaemon()

try:
    import atexit
    import collections
    from yt_dlp.extractor.youtube.jsc._builtin.deno import DenoJCP as _DenoJCP
    from yt_dlp.extractor.youtube.jsc.provider import (
        JsChallengeProviderError as _JsErr, JsChallengeProviderResponse as _JsProvResp, JsChallengeResponse as _JsResp,
        JsChallengeType as _JsType, NChallengeOutput as _NOut, SigChallengeOutput as _SigOut)
    _orig_bulk_solve = _DenoJCP._real_bulk_solve

    def _bulk_solve(self, requests):
        grouped = collections.defaultdict(list)
        for r in requests:
            grouped[r.input.player_url].append(r)
        for player_url, greqs in grouped.items():
            if not player_url:
                # a client that came without a player script: nothing can solve these, and trying cost a process start
                for r in greqs:
                    yield _JsProvResp(r, None, _JsErr("no player URL for this client"))
                continue
            try:
                player = self.ie.cache.load(self._CACHE_SECTION, f"player:{player_url}")
                ptype = "preprocessed"
                if not player:
                    ptype = "player"
                    player = self._get_player(next((r.video_id for r in greqs), None), player_url)
                out = _jsd.call(self, player_url, ptype, player,
                                [{"type": r.type.value, "challenges": r.input.challenges} for r in greqs])
                if out["type"] == "error":
                    raise _JsErr(out["error"])
                if out.get("preprocessed_player"):
                    self.ie.cache.store(self._CACHE_SECTION, f"player:{player_url}", out["preprocessed_player"])
                res = []
                for r, d in zip(greqs, out["responses"], strict=True):
                    if d["type"] == "error":
                        res.append(_JsProvResp(r, None, d["error"]))
                    else:
                        res.append(_JsProvResp(r, _JsResp(r.type, (
                            _NOut(d["data"]) if r.type is _JsType.N else _SigOut(d["data"])))))
            except Exception:
                yield from _orig_bulk_solve(self, greqs)
                continue
            yield from res

    _DenoJCP._real_bulk_solve = _bulk_solve
    atexit.register(_jsd.close)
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
# Signed in, the TV client alone is enough (config 0.2 s + one API call 0.2 s); the default set adds a web request that only brings the title.
TURBO_CLIENTS = ["tv_downgraded"]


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
        "extractor_args": {"youtube": {"skip": ["hls", "translated_subs"] if fast else ["translated_subs"], "player_skip": (MID_SKIP if fast in ("mid", "turbo") else FAST_SKIP) if fast else []}},
    }
    if fast == "turbo":
        opts["extractor_args"]["youtube"]["player_client"] = TURBO_CLIENTS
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
                info = extract(job, "turbo" if job.get("cookies") else True, silent=True)
                if job.get("cookies") and str(info.get("title") or "").startswith("youtube video #"):
                    info["title"] = None  # the TV client has no title; the app already shows the one from the card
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
