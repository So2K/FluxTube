using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace FluxTube.Services;

/// <summary>
/// Zero-dependency native Discord Rich Presence client over Windows Named Pipes (discord-ipc-0..9).
/// Displays "Playing / Watching / Listening to FluxTube" with live video/track title, channel, cover art,
/// and interactive seek/duration bar. Uses 0 RAM / 0 threads when disabled in Settings.
/// </summary>
public static class DiscordRpc
{
    private const string DefaultClientId = "1177081335727267940";

    private static readonly object _lock = new();
    private static NamedPipeClientStream? _pipe;
    private static bool _ready;
    private static bool _connecting;
    private static long _nextRetryTick;
    private static long _lastSentTick;
    private static int _nonceSeq;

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
        bool audioOnly)
    {
        if (!AppSettings.Current.DiscordRichPresence)
        {
            Shutdown();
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

        string safeTitle = SanitizeField(title);
        string safeChannel = SanitizeField(string.IsNullOrWhiteSpace(channel) ? "YouTube" : channel!);
        string watchUrl = $"https://www.youtube.com/watch?v={videoId}";
        string thumbUrl = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

        var activity = new JsonObject
        {
            ["name"] = "FluxTube",
            // 2 = Listening (Audio-Only Music Stage), 3 = Watching (Video / Shorts), 0 = Playing
            ["type"] = audioOnly ? 2 : 3,
            ["details"] = safeTitle,
            ["details_url"] = watchUrl,
            ["state"] = paused ? $"⏸ {safeChannel}" : safeChannel,
            ["assets"] = new JsonObject
            {
                ["large_image"] = thumbUrl,
                ["large_text"] = paused ? "FluxTube · Пауза" : (audioOnly ? "FluxTube · Music Stage" : "FluxTube"),
            },
            ["buttons"] = new JsonArray
            {
                new JsonObject
                {
                    ["label"] = L.En ? "Open on YouTube" : "Открыть на YouTube",
                    ["url"] = watchUrl,
                }
            }
        };

        if (!paused)
        {
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long startUnix = nowUnix - (long)Math.Max(0, Math.Round(elapsedSec));
            var ts = new JsonObject { ["start"] = startUnix };
            if (!isLive && durationSec > 1 && durationSec < 86400 * 3)
                ts["end"] = startUnix + (long)Math.Round(durationSec);
            activity["timestamps"] = ts;
        }

        _hadActivity = true;
        _ = Task.Run(() => SendActivityCore(activity));
    }

    public static void ClearActivity()
    {
        _hadActivity = false;
        _lastVideoId = "";
        if (!_ready || _pipe is not { IsConnected: true }) return;
        _ = Task.Run(() => SendActivityCore(null));
    }

    public static void Shutdown()
    {
        _hadActivity = false;
        _lastVideoId = "";
        NamedPipeClientStream? p;
        lock (_lock)
        {
            p = _pipe;
            _pipe = null;
            _ready = false;
        }
        if (p != null)
        {
            try
            {
                if (p.IsConnected)
                {
                    var clearPayload = new JsonObject
                    {
                        ["cmd"] = "SET_ACTIVITY",
                        ["args"] = new JsonObject { ["pid"] = Environment.ProcessId, ["activity"] = null },
                        ["nonce"] = "bye"
                    };
                    WriteFrame(p, 1, clearPayload.ToJsonString());
                }
            }
            catch { }
            try { p.Dispose(); } catch { }
        }
    }

    private static void SendActivityCore(JsonObject? activity)
    {
        if (!EnsureConnected()) return;
        lock (_lock)
        {
            if (_pipe is not { IsConnected: true } p || !_ready) return;
            try
            {
                // Drain any pending PONG/event frames non-blockingly if available
                var frame = new JsonObject
                {
                    ["cmd"] = "SET_ACTIVITY",
                    ["args"] = new JsonObject
                    {
                        ["pid"] = Environment.ProcessId,
                        ["activity"] = activity,
                    },
                    ["nonce"] = "ft-" + Interlocked.Increment(ref _nonceSeq),
                };
                WriteFrame(p, 1 /*FRAME*/, frame.ToJsonString());
            }
            catch
            {
                DisconnectLocked();
            }
        }
    }

    private static bool EnsureConnected()
    {
        lock (_lock)
        {
            if (_ready && _pipe is { IsConnected: true }) return true;
            long now = Environment.TickCount64;
            if (_connecting || now < _nextRetryTick) return false;
            _connecting = true;
        }

        NamedPipeClientStream? connected = null;
        try
        {
            for (int i = 0; i < 10; i++)
            {
                var cand = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    cand.Connect(80);
                    var hs = $"{{\"v\":1,\"client_id\":\"{DefaultClientId}\"}}";
                    WriteFrame(cand, 0 /*HANDSHAKE*/, hs);
                    if (ReadFrame(cand, out int op, out _) && op == 1)
                    {
                        connected = cand;
                        break;
                    }
                }
                catch { }
                try { cand.Dispose(); } catch { }
            }
        }
        finally
        {
            lock (_lock)
            {
                _connecting = false;
                if (connected != null && AppSettings.Current.DiscordRichPresence)
                {
                    _pipe?.Dispose();
                    _pipe = connected;
                    _ready = true;
                }
                else
                {
                    connected?.Dispose();
                    _ready = false;
                    _nextRetryTick = Environment.TickCount64 + 12_000;
                }
            }
        }
        return _ready;
    }

    private static void WriteFrame(Stream s, int opcode, string json)
    {
        int byteLen = Encoding.UTF8.GetByteCount(json);
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(8 + byteLen);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), opcode);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), byteLen);
            Encoding.UTF8.GetBytes(json, buf.AsSpan(8, byteLen));
            s.Write(buf, 0, 8 + byteLen);
            s.Flush();
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static bool ReadFrame(Stream s, out int opcode, out string json)
    {
        opcode = 0;
        json = "";
        Span<byte> hdr = stackalloc byte[8];
        int got = 0;
        while (got < 8)
        {
            int r = s.Read(hdr[got..]);
            if (r <= 0) return false;
            got += r;
        }
        opcode = BinaryPrimitives.ReadInt32LittleEndian(hdr[..4]);
        int len = BinaryPrimitives.ReadInt32LittleEndian(hdr[4..8]);
        if (len <= 0 || len > 262_144) return false;
        var payload = System.Buffers.ArrayPool<byte>.Shared.Rent(len);
        try
        {
            int pGot = 0;
            while (pGot < len)
            {
                int r = s.Read(payload, pGot, len - pGot);
                if (r <= 0) return false;
                pGot += r;
            }
            json = Encoding.UTF8.GetString(payload, 0, len);
            return true;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(payload);
        }
    }

    private static void DisconnectLocked()
    {
        _ready = false;
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        _nextRetryTick = Environment.TickCount64 + 10_000;
    }

    private static string SanitizeField(string s)
    {
        var clean = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length < 2) clean += "\u3164\u3164";
        if (clean.Length > 120) clean = clean[..119] + "…";
        return clean;
    }
}
