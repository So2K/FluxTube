# FluxTube findings

Verified facts, with the numbers that showed them. Search here before trying a new idea.

## 2026-12-28: thumbnails with garbage in the lower part (WIC read bytes the GC had moved)

- Status: confirmed, fixed with `Wic.Pin` at all seven places that decode a picture from a byte array.
- Symptom: the top of a thumbnail is right, below it black and white blocks, then grey. It stayed, because the broken
  decode went into `thumbs.pack` with a matching checksum. The same picture at another size was fine (separate entry).
- Cause: Vortice's `CreateStream(byte[])` pins the array only during the call, but IWICStream keeps the address and reads
  from it until the last pixel is copied. A compacting GC in between moves the array.
- Shown: 40 of 40 JPEGs failed when the array was moved and its old place reused, 0 of 40 with a pin. The error was
  "The image header is unrecognized", the one logged for storyboard sheets. In the app, with a move halfway
  through a picture: 20 of 20 wrong without the pin, 0 of 20 with it (`--test-pin` / `--self-test`).
- Not shown: that every BADHEADER in old logs had this cause. A WebP sheet without a codec gives a similar error.
- A test that only forces a GC proves nothing: the old bytes stay readable until something else is written there.
- The pack's magic is now FLPK3, so stored pictures are fetched once more.
- Rule: a native object that keeps a pointer needs the pin for its whole life, not for the call that hands it over.

## 2026-12-27: seeking back in YouTube MP4 got stuck (FFmpeg demuxer)

- Status: confirmed, worked around in `MpvPlayer` (reopen on a stuck seek).
- Symptom: a video opened at its saved place could not be rewound past that place. The picture froze about 5 s
  after the seek, and every later seek back landed on the same spot.
- Cause: FFmpeg's MP4 demuxer with YouTube's fragmented MP4 (h264 or AV1 DASH with a `sidx` index). After it has
  read a later part, a seek to an earlier part it has not read gives that one fragment and then carries on from
  where it had read to. FluxTube and mpv are not involved: plain ffprobe shows it.
  - `ffprobe -select_streams v:0 -read_intervals "2067%+3,1800%+15" -show_entries packet=pts_time <url>` gives
    packets only from 1799.1 to 1804.4 (one fragment). `"1700%+3,1800%+15"` (forward order) is fine.
  - Same with `1800%+3,1500%+15`: one fragment at 1494-1499, then 1790+.
  - No demuxer option helps: use_tfdt, seek_streams_individually, interleaved_read, use_mfra_for, ignore_editlist,
    advanced_editlist were all tried.
  - mpv then joins its cache ranges across the hole (`going to join ranges 1799.13-2071.37 + 2066.06-2610.57`),
    so in-cache seeks into the hole go to the wrong place.
- Not affected: WebM (VP9 + Opus goes through mpv's own mkv demuxer) and a downloaded MP4 with a full `moov` index.
- The bytes are not the problem: the proxy's disk cache matched YouTube's bytes in every range checked.
- Fix: track the furthest point the demuxer has read (`demuxer-cache-time`). A seek to a point that is before it
  and not in mpv's cached ranges reopens the stream at the target (`loadfile` replace with `start=`, `audio-file`,
  title; a FLAC track and subtitles are added back). Arrows, J/L, Home, digits and the ±10 s buttons go through it.
- Check: `FluxTube.exe --test-seek <id> <start s> [keys]` (off screen, muted). Before the fix every press landed on
  2066.1 s. After it each press moves exactly 5 s and a held arrow travels back. 0 reopens on WebM and local files.
- Open: each reopen costs a short reconnect (served from the proxy's disk cache, about 0.2 s). Scrubbing a seek bar
  over such a hole does not move the picture until release.

## 2026-12-27: black picture on a downloaded video, links missing from descriptions, random comment pins

- Black picture: the video was downloaded as sound only (`.m4a`, quality "audio"); playback always preferred the
  download, so the watch page had no picture. Now a sound-only download plays only when sound is all that is
  wanted (audio-only tab, quality "audio"); otherwise the stream plays, and the download is the fallback when the
  stream cannot load. Checked: `--test-seek dCEhxk9eG5Y 600 L` plays the stream, frame numbers advance.
- Description links: `attributedDescription.content` shows a link as a short label ("/ @channel", an icon and "•");
  the address is in `commandRuns[].onTap.innertubeCommand` (`urlEndpoint.url` or
  `commandMetadata.webCommandMetadata.url`, YouTube's `/redirect?q=` wraps outside links). Labels are now replaced
  by the full address; time codes and hashtags stay. `--test-desc <id>` prints description, music list and pins.
- Comment pins on the seek bar: when fewer than 10 comments had a time code, up to 22 others were placed at
  hashed, made-up positions. Removed: only comments with a real time code are pinned, a comment with several
  time codes gives one pin per line with that line's text. On dCEhxk9eG5Y 5 pins from 20 comments, on
  ilYcRuNWUIY 1. Pins show only while the speech-bubble button on the player bar is on (a dot under it).

## 2026-12-28: full review: tabs and player, freezes, loading

Four critics read the code by zone, another model tried to refute every finding, then each scenario was run on the
old and on the new code. The check is `FluxTube.exe --test-tabs-stress <id,id,id[,id not opened before]> [rounds]
[all|switch|place|sound|freed|close]`: off screen, sound into mpv's null output, exit code = failures. Run it with
`FLUX_DATA_DIR` pointing to a folder of its own. The parts are independent and may run side by side.

- **Freeze of 1.0-1.1 s** the first time the music screen opened: 15 (or 16) shaders were compiled inside a frame.
  They are compiled on a worker now, the effect appears when ready.
- The log now names the slow part of every frame over 150 ms (`slow frame ... : <part> <ms>`), 40 ms in test runs.
  What is left is mostly `present`: the wait for the GPU while mpv opens its own device in the same process.
- Tabs, reproduced on the old code: the same video loaded again (quality change) went back to where the tab was last
  left (900 s -> 604 s); a tab left before it loaded got the time of the previous video (1501 s); A-B-A within
  15 ms left the tab paused with only the background player heard; a duplicated tab played the video twice; a tab
  paused in the background and freed after 15 s opened at an older place; the speed was lost in the background.
- Tabs, from reading (not reproduced before the fix): a copy made of the tab left of the active one was not opened;
  closing one tab could cancel the start of another; the last tabs of a long strip were not shown; after closing the
  floating window the open page stayed black.
- Own regressions of 85d5dbc: one stream error switched to the downloaded sound for good, no link at all did not play it,
  and turning audio-only off on such a file left the picture black.
- Loading: a card prefetch pushed aside by a click started yt-dlp for that card (104 of 106 times in a real log);
  a new connection's handshake was counted as answer time, so lines of 50-170 Mbit/s were taken for slow; the first
  bytes after a seek had no second request beside a silent one; a 403 went straight to yt-dlp instead of trying the
  quick way once; less than 2 GB free on the disk made a start look failed.
- Lists: one failed "load more" (feed, comments, replies, channel, history, related) ended the list for good.
  It is tried again after 4 s. A feed equal to its saved copy could not be scrolled further.
- Downloads: an unavailable folder held a slot for ever; cancel and retry at once let the old attempt report its end
  as the new one's; a downloaded piece opened the whole video.
- Second review of the fixes themselves by another model (6/10 for the shell, 5/10 for the services) found 24 points. Fixed:
  the stream cache could join one encoding's map with another's bytes (length A, B, A within 5 s); a retry after a
  failure un-paused a paused video; a late failure of the quality switched away from reloaded the good stream; the
  place of the old video could be kept in the short time between "file loaded" and its first time event; coming back
  to a tab before its background player had moved over un-paused the other video; reload replaced a floating window's video;
  failed lists and missing thumbnails were asked for again for ever at a fixed pace (now 4, 8, 16, 32, 64 s; three tries).
- UI freezes are partly not ours: two hidden instances froze in the same millisecond (05:41:08.665/.670) while other
  programs held the GPU at 97-98 %. Compare timings only from runs without another GPU load, or run old and new in turn.
- Third pass (8/10) found 7 more, fixed: a stale range map could still win because the database writes late; the failure of
  the low-quality start (AbrFastStart) was ignored; closing the floating window's tab paused a video heard in the background.
- Last build: 108 checks, 0 failures (old code: 7 of 90). Sound after a switch p50 155 ms, max 199; picture p50 89, max 106.
  UI thread max 33-137 ms per part, but one 1387 ms wait in `present` and a slow stretch of 2 s around it in one run; the
  same part run again alone had no frame over 85 ms. GPU at 96-99 % from other programs both times: cause not proven, repeat
  on an idle GPU.
- Open: a second quality of the same video downloads over the first file (same name); turning audio-only off with a
  downloaded sound and no network is silent until the link search gives up.
- Open, not done: scroll position and search state are not kept per tab (pages are rebuilt); the database lock can be
  waited for on the UI thread; `IsFullscreenIdle` never becomes true; the stream is not reopened for AV1/MP4 holes after
  an ABR upgrade.
