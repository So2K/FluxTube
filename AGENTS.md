# Notes for agents working on FluxTube

## Network tuning: do not tune for your own line

Several people use this app on very different connections. The same constants cannot fit a fast line and a slow one:
short timeouts, early duplicate ("hedged") requests and large prefetch make a fast line instant and a slow line worse
(doubled traffic, good answers cut off as timeouts, prefetch eating the bandwidth of the playing video). Relaxing them
makes the fast line slow. This was changed back and forth several times.

Rules:

- Every network number that depends on line quality goes through `NetProfile` (`src/FluxTube/Player/StreamProxy.cs`):
  `NetProfile.Slow ? carefulValue : fastValue`, or `NetProfile.HedgeDelayMs(floor)` for hedge delays.
  Never replace one hard-coded value with another because it works better on your connection.
- `NetProfile` measures per-connection download speed and time to response headers and switches by itself
  (careful below 5 Mbit/s or answers slower than 0.9 s; back to fast above 10 Mbit/s and under 0.55 s).
  The setting "Always careful loading" (`SlowNetMode`) forces the careful values; "Adapt to internet speed" (`NetAuto`) is on by default.
- If something is slow for you, first read `~/.fluxtube/logs/app.log`: the `net profile:` lines say which tuning was active,
  `quick <id> ok N ms (… api M ms)` shows whether time went to YouTube's API or to the first bytes.
- googlevideo links are bound to the client address family (`ip=`): fetch them over that family (`StreamProxy.UrlIpFamily`).
  Keep Range requests bounded: open-ended ones are throttled by YouTube to about playback bitrate.

## Before you say it works

- Shared code under `src/FluxTube` must build for both the native app (net10) and the helper (net8):
  `dotnet publish -c Release -r win-x64` in `src/FluxTube.Native`, and
  `dotnet build src/FluxTube/FluxTube.csproj -c Release -r win-x64 -p:Platform=x64`.
- `FluxTube.exe --self-test` and `FluxTube.exe --verify-v941` must exit 0. They only work on the NativeAOT publish output.
- A pushed tag is not a release: check the `release.yml` run.
