using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace FluxTube.Services;

/// <summary>
/// Non-blocking async Discord Rich Presence client over Windows Named Pipes (discord-ipc-0..9):
/// - Async ReadFrameAsync / WriteFrameAsync with strict CancellationToken timeouts (never blocks UI or wedges ThreadPool).
/// - Validates handshake `evt == "READY"` and reads back `SET_ACTIVITY` responses (auto-responds to PING->PONG).
/// - Automatic schema negotiation: if a Discord client rejects extended fields (`name` / `details_url` or `buttons`)
///   with `code: 4000 Invalid Payload`, automatically downgrades to strict schema and retries immediately!
/// </summary>
public static class DiscordRpc
{
    private const string DefaultClientId = "1177081335727267940";

    private static readonly SemaphoreSlim _ioGate = new(1, 1);
    private static NamedPipeClientStream? _pipe;
    private static volatile bool _ready;
    private static long _nextRetryTick;
    private static long _lastSentTick;
    private static int _nonceSeq;

    // Adaptive schema capability flags (downgrade automatically if a Discord client returns 4000 Invalid Payload)
    private static volatile bool _allowExtendedFields = true; // "name" & "details_url"
    private static volatile bool _allowButtons = true;

    private static string _lastVideoId = "";
    private static bool _lastPaused;
    private static bool _lastAudioOnly;
    private static double _lastElapsed;
    private static bool _hadActivity;

    public static bool IsConnected => _ready && _pipe is { IsConnected: true };

    public static void Update(
        string? videoId,
        string? title,
        string? channel,
        double elapsedSec,
        double durationSec,
        bool paused,
        bool isLive,
        bool audioOnly,
        bool isShort = false)
    {
        if (!AppSettings.Current.DiscordRichPresence)
        {
            if (_ready || _pipe != null) Shutdown();
            return;
        }

        if (string.IsNullOrWhiteSpace(videoId) || string.IsNullOrWhiteSpace(title))
        {
            if (_hadActivity) ClearActivity();
            return;
        }

        long now = Environment.TickCount64;
        bool trackChanged = videoId != _lastVideoId || audioOnly != _lastAudioOnly;
        bool pauseChanged = paused != _lastPaused;
        bool seeked = !trackChanged && !paused && Math.Abs(elapsedSec - (_lastElapsed + (now - _lastSentTick) / 1000.0)) > 4.0;

        if (!trackChanged && !pauseChanged && !seeked && _hadActivity && now - _lastSentTick < 15_000)
            return;

        _lastVideoId = videoId;
        _lastPaused = paused;
        _lastAudioOnly = audioOnly;
        _lastElapsed = elapsedSec;
        _lastSentTick = now;
        _hadActivity = true;

        string safeTitle = SanitizeField(title);
        string safeChannel = SanitizeField(string.IsNullOrWhiteSpace(channel) ? "YouTube" : channel!);
        string watchUrl = isShort
            ? $"https://www.youtube.com/shorts/{videoId}"
            : $"https://www.youtube.com/watch?v={videoId}";
        string thumbUrl = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

        _ = Task.Run(() => SendActivityAsync(safeTitle, safeChannel, watchUrl, thumbUrl, elapsedSec, durationSec, paused, isLive, audioOnly));
    }

    public static void ClearActivity()
    {
        _hadActivity = false;
        _lastVideoId = "";
        if (!_ready) return;
        _ = Task.Run(() => SendClearAsync(closeAfter: false));
    }

    /// <summary>Non-blocking shutdown safe to call from UI thread or app exit.</summary>
    public static void Shutdown()
    {
        _hadActivity = false;
        _lastVideoId = "";
        if (_pipe == null && !_ready) return;
        _ = Task.Run(() => SendClearAsync(closeAfter: true));
    }

    private static JsonObject BuildActivity(
        string safeTitle, string safeChannel, string watchUrl, string thumbUrl,
        double elapsedSec, double durationSec, bool paused, bool isLive, bool audioOnly,
        bool includeExtended, bool includeButtons)
    {
        var act = new JsonObject
        {
            ["type"] = audioOnly ? 2 : 3, // 2 = Listening, 3 = Watching
            ["details"] = safeTitle,
            ["state"] = paused ? $"⏸ {safeChannel}" : $"{safeChannel} · FluxTube",
            ["assets"] = new JsonObject
            {
                ["large_image"] = thumbUrl,
                ["large_text"] = paused ? "FluxTube · Пауза" : (audioOnly ? "FluxTube · Music Stage" : "FluxTube"),
            },
        };

        if (includeExtended)
        {
            act["name"] = "FluxTube";
            act["details_url"] = watchUrl;
        }

        if (includeButtons)
        {
            act["buttons"] = new JsonArray
            {
                new JsonObject
                {
                    ["label"] = L.En ? "Open on YouTube" : "Открыть на YouTube",
                    ["url"] = watchUrl,
                }
            };
        }

        if (!paused)
        {
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long startUnix = nowUnix - (long)Math.Max(0, Math.Round(elapsedSec));
            var ts = new JsonObject { ["start"] = startUnix };
            if (!isLive && durationSec > 1 && durationSec < 86400 * 3)
                ts["end"] = startUnix + (long)Math.Round(durationSec);
            act["timestamps"] = ts;
        }

        return act;
    }

    private static async Task SendActivityAsync(
        string safeTitle, string safeChannel, string watchUrl, string thumbUrl,
        double elapsedSec, double durationSec, bool paused, bool isLive, bool audioOnly)
    {
        if (!await _ioGate.WaitAsync(1500).ConfigureAwait(false)) return;
        try
        {
            if (!AppSettings.Current.DiscordRichPresence)
            {
                await CloseLockedAsync(sendClear: true).ConfigureAwait(false);
                return;
            }
            if (!await EnsureConnectedLockedAsync().ConfigureAwait(false)) return;

            for (int attempt = 0; attempt < 3 && _pipe is { IsConnected: true } p; attempt++)
            {
                var act = BuildActivity(
                    safeTitle, safeChannel, watchUrl, thumbUrl,
                    elapsedSec, durationSec, paused, isLive, audioOnly,
                    _allowExtendedFields, _allowButtons);

                var frame = new JsonObject
                {
                    ["cmd"] = "SET_ACTIVITY",
                    ["args"] = new JsonObject
                    {
                        ["pid"] = Environment.ProcessId,
                        ["activity"] = act,
                    },
                    ["nonce"] = "ft-" + Interlocked.Increment(ref _nonceSeq),
                };

                if (!await WriteFrameAsync(p, 1, frame.ToJsonString(), 1500).ConfigureAwait(false))
                {
                    await CloseLockedAsync(sendClear: false).ConfigureAwait(false);
                    return;
                }

                var (ok, op, reply) = await ReadNextCommandReplyAsync(p, 1800).ConfigureAwait(false);
                if (!ok)
                {
                    await CloseLockedAsync(sendClear: false).ConfigureAwait(false);
                    return;
                }

                if (op == 1 && reply.Contains("\"ERROR\"", StringComparison.Ordinal))
                {
                    if (_allowExtendedFields) { _allowExtendedFields = false; continue; }
                    if (_allowButtons) { _allowButtons = false; continue; }
                }
                return;
            }
        }
        catch
        {
            await CloseLockedAsync(sendClear: false).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private static async Task SendClearAsync(bool closeAfter)
    {
        if (!await _ioGate.WaitAsync(1200).ConfigureAwait(false)) return;
        try
        {
            await CloseLockedAsync(sendClear: true, keepOpen: !closeAfter).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private static async Task CloseLockedAsync(bool sendClear, bool keepOpen = false)
    {
        if (_pipe is { IsConnected: true } p && sendClear)
        {
            try
            {
                var clearPayload = new JsonObject
                {
                    ["cmd"] = "SET_ACTIVITY",
                    ["args"] = new JsonObject { ["pid"] = Environment.ProcessId, ["activity"] = null },
                    ["nonce"] = "clr-" + Interlocked.Increment(ref _nonceSeq),
                };
                if (await WriteFrameAsync(p, 1, clearPayload.ToJsonString(), 600).ConfigureAwait(false) && keepOpen)
                {
                    _ = await ReadNextCommandReplyAsync(p, 600).ConfigureAwait(false);
                    return;
                }
            }
            catch { }
        }
        if (!keepOpen)
        {
            _ready = false;
            try { _pipe?.Dispose(); } catch { }
            _pipe = null;
        }
    }

    private static async Task<bool> EnsureConnectedLockedAsync()
    {
        if (_ready && _pipe is { IsConnected: true }) return true;
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref _nextRetryTick)) return false;

        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        _ready = false;

        for (int i = 0; i < 10; i++)
        {
            var cand = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                using var cts = new CancellationTokenSource(120);
                await cand.ConnectAsync(cts.Token).ConfigureAwait(false);
                var hs = $"{{\"v\":1,\"client_id\":\"{DefaultClientId}\"}}";
                if (await WriteFrameAsync(cand, 0 /*HANDSHAKE*/, hs, 1200).ConfigureAwait(false))
                {
                    var (ok, op, json) = await ReadFrameAsync(cand, 1800).ConfigureAwait(false);
                    if (ok && op == 1 && json.Contains("\"READY\"", StringComparison.Ordinal) && !json.Contains("\"ERROR\"", StringComparison.Ordinal))
                    {
                        _pipe = cand;
                        _ready = true;
                        return true;
                    }
                }
            }
            catch { }
            try { cand.Dispose(); } catch { }
        }

        Interlocked.Exchange(ref _nextRetryTick, Environment.TickCount64 + 12_000);
        return false;
    }

    private static async Task<(bool Ok, int Opcode, string Json)> ReadNextCommandReplyAsync(NamedPipeClientStream p, int timeoutMs)
    {
        for (int step = 0; step < 4; step++)
        {
            var (ok, op, json) = await ReadFrameAsync(p, timeoutMs).ConfigureAwait(false);
            if (!ok) return (false, 0, "");
            if (op == 2 /*CLOSE*/) return (false, 2, json);
            if (op == 3 /*PING*/)
            {
                await WriteFrameAsync(p, 4 /*PONG*/, json, 600).ConfigureAwait(false);
                continue;
            }
            return (true, op, json);
        }
        return (true, 1, "");
    }

    private static async Task<bool> WriteFrameAsync(Stream s, int opcode, string json, int timeoutMs)
    {
        int byteLen = Encoding.UTF8.GetByteCount(json);
        var buf = ArrayPool<byte>.Shared.Rent(8 + byteLen);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), opcode);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), byteLen);
            Encoding.UTF8.GetBytes(json, buf.AsSpan(8, byteLen));
            using var cts = new CancellationTokenSource(timeoutMs);
            await s.WriteAsync(buf.AsMemory(0, 8 + byteLen), cts.Token).ConfigureAwait(false);
            await s.FlushAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    private static async Task<(bool Ok, int Opcode, string Json)> ReadFrameAsync(Stream s, int timeoutMs)
    {
        var hdr = ArrayPool<byte>.Shared.Rent(8);
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            int got = 0;
            while (got < 8)
            {
                int r = await s.ReadAsync(hdr.AsMemory(got, 8 - got), cts.Token).ConfigureAwait(false);
                if (r <= 0) return (false, 0, "");
                got += r;
            }
            int opcode = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0, 4));
            int len = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(4, 4));
            if (len < 0 || len > 262_144) return (false, 0, "");
            if (len == 0) return (true, opcode, "");

            var payload = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                int pGot = 0;
                while (pGot < len)
                {
                    int r = await s.ReadAsync(payload.AsMemory(pGot, len - pGot), cts.Token).ConfigureAwait(false);
                    if (r <= 0) return (false, 0, "");
                    pGot += r;
                }
                return (true, opcode, Encoding.UTF8.GetString(payload, 0, len));
            }
            finally { ArrayPool<byte>.Shared.Return(payload); }
        }
        catch { return (false, 0, ""); }
        finally { ArrayPool<byte>.Shared.Return(hdr); }
    }

    private static string SanitizeField(string s)
    {
        var clean = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length < 2) clean += "\u3164\u3164";
        if (clean.Length > 120) clean = clean[..119] + "…";
        return clean;
    }
}
