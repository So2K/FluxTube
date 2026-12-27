# FluxTube findings

Verified facts, with the numbers that showed them. Search here before trying a new idea.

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