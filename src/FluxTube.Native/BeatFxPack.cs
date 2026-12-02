using System.Numerics;

namespace FluxTube;

/// <summary>
/// Ultra-responsive, zero-allocation D2D beat-reactive visual effects for the Music Stage:
/// - "shockwave": Expanding neon beat shockwaves + high-voltage lightning arcs on every kick/drop
/// - "cybergrid": 3D perspective neon laser grid + pulsing horizon sun + live audio mountains
/// - "pulse_rings": Rotating geometric beat rings + radially bursting neon orbs
/// </summary>
public static class BeatFxPack
{
    private struct Ring { public float Age, Strength, Speed; public uint Col; }
    private struct Bolt { public float X0, Y0, X1, Y1, Life, Seed; public uint Col; }
    private struct Orb { public float Ang, Rad, VelR, Size; public uint Col; }

    private const int MaxRings = 14, MaxBolts = 10, MaxOrbs = 44;
    private static readonly Ring[] _rings = new Ring[MaxRings];
    private static readonly Bolt[] _bolts = new Bolt[MaxBolts];
    private static readonly Orb[] _orbs = new Orb[MaxOrbs];
    private static int _ringIdx, _boltIdx;
    private static bool _orbsInited;

    private static long _lastBeat;
    private static float _beatEnv, _gridZ, _rotPhase;
    private static int _rotDir = 1;
    private static uint _rng = 0x9E3779B9u;

    private static float Rand01()
    {
        uint x = _rng;
        x ^= x << 13; x ^= x >> 17; x ^= x << 5;
        _rng = x;
        return (x & 0xFFFF) * (1f / 65535f);
    }

    private static bool PollBeat(float dt, out float bass, out float mid, out float high, out float hit, out float calm, out float drop)
    {
        bass = AudioAnalyzer.BassEnergy;
        mid = AudioAnalyzer.MidEnergy;
        high = AudioAnalyzer.HighEnergy;
        hit = AudioAnalyzer.SharpWaveHit;
        drop = AudioAnalyzer.DropImpact;
        calm = Math.Clamp(1f - AudioAnalyzer.QuietDim * 0.85f, 0.16f, 1f);

        bool beat = (AudioAnalyzer.BeatStamp != _lastBeat && AudioAnalyzer.BeatStamp > 0 && AudioAnalyzer.BeatAttackStrength > 0.20f)
                 || (drop > 0.48f && _beatEnv < 0.35f);
        if (beat)
        {
            _lastBeat = AudioAnalyzer.BeatStamp;
            _beatEnv = Math.Clamp(0.50f + AudioAnalyzer.BeatAttackStrength * 0.38f + drop * 0.22f, 0.52f, 0.95f);
        }
        else
        {
            _beatEnv *= MathF.Exp(-dt * 7.8f);
        }
        return beat;
    }

    // -------------------------------------------------------------------------
    // 1. SHOCKWAVE + LIGHTNING ("Ударная волна")
    // -------------------------------------------------------------------------
    public static void DrawShockwave(R stage, uint dom1, uint dom2)
    {
        float dt = (float)Math.Clamp(UI.Dt, 0.004, 0.032);
        bool beat = PollBeat(dt, out float bass, out float mid, out float high, out float hit, out float calm, out float drop);

        uint c1 = dom1 != 0 ? dom1 : 0xFFFF2E63;
        uint c2 = dom2 != 0 && dom2 != dom1 ? dom2 : 0xFF00E5FF;
        float cx = stage.X + stage.W * 0.5f, cy = stage.Y + stage.H * 0.50f;
        float maxR = MathF.Sqrt(stage.W * stage.W + stage.H * stage.H) * 0.55f;

        if (beat)
        {
            _rings[_ringIdx] = new Ring
            {
                Age = 0.001f,
                Strength = Math.Clamp(0.65f + bass * 0.45f + drop * 0.40f, 0.65f, 1.35f),
                Speed = 1.05f + bass * 0.55f + drop * 0.45f,
                Col = (_ringIdx & 1) == 0 ? c1 : c2,
            };
            _ringIdx = (_ringIdx + 1) % MaxRings;

            // Spawn 2-4 crisp lightning arcs on beat or drop
            int boltCnt = drop > 0.35f ? 4 : (bass > 0.52f ? 3 : 2);
            for (int k = 0; k < boltCnt; k++)
            {
                float a0 = Rand01() * MathF.Tau;
                float a1 = a0 + (Rand01() - 0.5f) * 1.15f;
                float r0 = MathF.Min(stage.W, stage.H) * (0.12f + Rand01() * 0.14f);
                float r1 = maxR * (0.70f + Rand01() * 0.35f);
                _bolts[_boltIdx] = new Bolt
                {
                    X0 = cx + MathF.Cos(a0) * r0, Y0 = cy + MathF.Sin(a0) * r0,
                    X1 = cx + MathF.Cos(a1) * r1, Y1 = cy + MathF.Sin(a1) * r1,
                    Life = 0.24f + Rand01() * 0.16f,
                    Seed = Rand01() * 100f,
                    Col = (k & 1) == 0 ? c2 : c1,
                };
                _boltIdx = (_boltIdx + 1) % MaxBolts;
            }
        }

        // Pulsing bass core glow
        float coreR = MathF.Min(stage.W, stage.H) * (0.20f + bass * 0.18f + _beatEnv * 0.16f);
        var (cr1, cg1, cb1) = MusicStageEffects.VividPaletteColor(c1);
        var (cr2, cg2, cb2) = MusicStageEffects.VividPaletteColor(c2);
        Gfx.RadialGlow(cx, cy, coreR * 1.55f, coreR * 1.30f, cr1, cg1, cb1, Math.Clamp((0.16f + bass * 0.22f + _beatEnv * 0.22f) * calm, 0f, 0.55f), slot: 4);
        Gfx.RadialGlow(cx, cy, coreR * 0.85f, coreR * 0.85f, cr2, cg2, cb2, Math.Clamp((0.12f + _beatEnv * 0.28f) * calm, 0f, 0.50f), slot: 5);

        // Draw expanding neon shockwave rings (chromatic outer + sharp inner core)
        for (int i = 0; i < MaxRings; i++)
        {
            if (_rings[i].Age <= 0f || _rings[i].Age >= 1f) continue;
            _rings[i].Age += dt * _rings[i].Speed;
            float age = _rings[i].Age;
            if (age >= 1f) { _rings[i].Age = 0f; continue; }

            float ease = 1f - MathF.Pow(1f - age, 2.2f);
            float rad = 28f + ease * maxR;
            float fade = (1f - age) * (1f - age) * _rings[i].Strength * calm;
            if (fade <= 0.015f) continue;

            uint col = _rings[i].Col;
            const int segs = 56;
            float wobAmp = (3f + hit * 14f + _beatEnv * 9f) * (1f - age * 0.6f);
            float px = 0f, py = 0f;
            for (int s = 0; s <= segs; s++)
            {
                float ang = s * MathF.Tau / segs;
                float wob = MathF.Sin(ang * 6f + age * 14f) * wobAmp * 0.5f + MathF.Cos(ang * 10f - age * 18f) * wobAmp * 0.35f;
                float r = rad + wob;
                float x = cx + MathF.Cos(ang) * r;
                float y = cy + MathF.Sin(ang) * r * 0.82f;
                if (s > 0)
                {
                    Gfx.Line(px, py, x, y, Gfx.Fade(col, Math.Clamp(fade * 0.16f, 0f, 0.34f)), 8.5f);
                    Gfx.Line(px, py, x, y, Gfx.Fade(col, Math.Clamp(fade * 0.52f, 0f, 0.66f)), 2.2f);
                    Gfx.Line(px, py, x, y, Gfx.Fade(0xFFFFFFFF, Math.Clamp(fade * 0.26f, 0f, 0.42f)), 0.9f);
                }
                px = x; py = y;
            }
        }

        // Draw jagged high-voltage beat lightning arcs
        for (int i = 0; i < MaxBolts; i++)
        {
            if (_bolts[i].Life <= 0.005f) continue;
            _bolts[i].Life -= dt;
            if (_bolts[i].Life <= 0.005f) continue;

            float a = Math.Clamp(_bolts[i].Life * 3.8f, 0f, 1f) * calm;
            float dx = _bolts[i].X1 - _bolts[i].X0, dy = _bolts[i].Y1 - _bolts[i].Y0;
            float len = MathF.Max(1f, MathF.Sqrt(dx * dx + dy * dy));
            float nx = -dy / len, ny = dx / len;
            const int steps = 10;
            float lx = _bolts[i].X0, ly = _bolts[i].Y0;
            float sd = _bolts[i].Seed;
            for (int s = 1; s <= steps; s++)
            {
                float f = s / (float)steps;
                float jitter = (s < steps) ? MathF.Sin(sd + s * 4.7f + _bolts[i].Life * 42f) * (18f + high * 22f) * MathF.Sin(f * MathF.PI) : 0f;
                float tx = _bolts[i].X0 + dx * f + nx * jitter;
                float ty = _bolts[i].Y0 + dy * f + ny * jitter;
                Gfx.Line(lx, ly, tx, ty, Gfx.Fade(_bolts[i].Col, a * 0.22f), 5.5f);
                Gfx.Line(lx, ly, tx, ty, Gfx.Fade(Gfx.Mix(_bolts[i].Col, 0xFFFFFFFF, 0.55f), a * 0.58f), 1.4f);
                lx = tx; ly = ty;
            }
        }

        UI.Animate();
    }

    // -------------------------------------------------------------------------
    // 2. CYBERGRID ("Киберсетка" — 3D Laser Grid + Beat Horizon Sun)
    // -------------------------------------------------------------------------
    public static void DrawCyberGrid(R stage, uint dom1, uint dom2)
    {
        float dt = (float)Math.Clamp(UI.Dt, 0.004, 0.032);
        bool beat = PollBeat(dt, out float bass, out float mid, out float high, out float hit, out float calm, out float drop);

        uint c1 = dom1 != 0 ? dom1 : 0xFFFF2A85;
        uint c2 = dom2 != 0 && dom2 != dom1 ? dom2 : 0xFF00F0FF;

        float speed = (0.55f + bass * 1.15f + _beatEnv * 1.65f + drop * 1.10f) * calm;
        _gridZ = (_gridZ + dt * speed) % 1f;

        float cx = stage.X + stage.W * 0.5f;
        float horizonY = stage.Y + stage.H * 0.50f;
        float floorH = stage.Bottom - horizonY;
        float ceilH = horizonY - stage.Y;

        // Horizon beat sun + glowing halo
        float sunR = MathF.Min(stage.W, stage.H) * (0.14f + bass * 0.045f + _beatEnv * 0.055f);
        var (r1, g1, b1) = MusicStageEffects.VividPaletteColor(c1);
        Gfx.RadialGlow(cx, horizonY, sunR * 2.6f, sunR * 1.8f, r1, g1, b1, Math.Clamp((0.20f + bass * 0.22f + _beatEnv * 0.25f) * calm, 0f, 0.58f), slot: 4);
        Gfx.Circle(cx, horizonY - sunR * 0.10f, sunR, Gfx.Fade(c1, (0.34f + _beatEnv * 0.24f) * calm));
        Gfx.Circle(cx, horizonY - sunR * 0.10f, sunR * 0.72f, Gfx.Fade(Gfx.Mix(c1, 0xFFFFE082, 0.55f), (0.38f + _beatEnv * 0.28f) * calm));
        // Retro horizontal scan-cuts across the sun
        for (int k = 0; k < 5; k++)
        {
            float sy = horizonY - sunR * (0.04f + k * 0.14f);
            Gfx.Line(cx - sunR * 1.05f, sy, cx + sunR * 1.05f, sy, Gfx.Fade(0xFF06060C, 0.55f), 2.2f + (4 - k) * 0.5f);
        }

        // Live audio-reactive neon mountain skyline on horizon
        var bands = AudioAnalyzer.Bands;
        const int mPts = 32;
        float mx0 = stage.X, my0 = horizonY;
        for (int i = 0; i <= mPts; i++)
        {
            float u = i / (float)mPts;
            float distMid = MathF.Abs(u - 0.5f) * 2f; // taller on sides, framed around sun!
            int bIdx = Math.Clamp((int)(distMid * 26f), 0, Math.Max(0, bands.Length - 1));
            float bv = bands.Length > 0 ? bands[bIdx] : bass;
            float peak = (8f + bv * 78f + _beatEnv * 28f) * (0.35f + distMid * 0.85f) * calm;
            float x = stage.X + u * stage.W;
            float y = horizonY - peak;
            if (i > 0)
            {
                Gfx.Line(mx0, my0, x, y, Gfx.Fade(c2, 0.25f * calm), 5.0f);
                Gfx.Line(mx0, my0, x, y, Gfx.Fade(c2, Math.Clamp((0.68f + _beatEnv * 0.25f) * calm, 0f, 0.95f)), 1.6f);
            }
            mx0 = x; my0 = y;
        }

        // Perspective radiating grid lines (floor + subtle ceiling mirror)
        const int vLines = 14;
        float lineAlpha = Math.Clamp((0.36f + bass * 0.26f + _beatEnv * 0.28f) * calm, 0.10f, 0.88f);
        for (int i = -vLines / 2; i <= vLines / 2; i++)
        {
            float spread = i / (float)(vLines / 2);
            float topX = cx + spread * stage.W * 0.24f;
            float botX = cx + spread * stage.W * 1.35f;
            Gfx.Line(topX, horizonY, botX, stage.Bottom, Gfx.Fade(c1, lineAlpha * 0.72f), 1.3f);
            Gfx.Line(topX, horizonY, botX, stage.Y, Gfx.Fade(c2, lineAlpha * 0.22f), 1.0f);
        }

        // Horizontal perspective depth lines rushing toward camera (surging on beats!)
        const int hLines = 12;
        for (int i = 0; i < hLines; i++)
        {
            float z = ((i + _gridZ) / hLines);
            float persp = z * z * z; // cubic perspective compression near horizon
            float yFloor = horizonY + persp * floorH;
            float a = Math.Clamp((0.18f + persp * 0.72f) * lineAlpha, 0.04f, 0.92f);
            float w = 1.0f + persp * (1.8f + _beatEnv * 1.5f);
            Gfx.Line(stage.X, yFloor, stage.Right, yFloor, Gfx.Fade(c2, a * 0.28f), w * 3.2f);
            Gfx.Line(stage.X, yFloor, stage.Right, yFloor, Gfx.Fade(c2, a), w);

            float yCeil = horizonY - persp * ceilH;
            Gfx.Line(stage.X, yCeil, stage.Right, yCeil, Gfx.Fade(c1, a * 0.26f), 1.0f);
        }

        // Crisp glowing horizon bar
        Gfx.Line(stage.X, horizonY, stage.Right, horizonY, Gfx.Fade(c1, Math.Clamp((0.45f + _beatEnv * 0.45f) * calm, 0f, 0.95f)), 4.5f);
        Gfx.Line(stage.X, horizonY, stage.Right, horizonY, Gfx.Fade(0xFFFFFFFF, Math.Clamp((0.45f + _beatEnv * 0.45f) * calm, 0f, 0.92f)), 1.2f);

        UI.Animate();
    }

    // -------------------------------------------------------------------------
    // 3. PULSE RINGS & ORBS ("Импульс" — Beat Geometry + Bursting Orbs)
    // -------------------------------------------------------------------------
    public static void DrawPulseRings(R stage, uint dom1, uint dom2)
    {
        float dt = (float)Math.Clamp(UI.Dt, 0.004, 0.032);
        bool beat = PollBeat(dt, out float bass, out float mid, out float high, out float hit, out float calm, out float drop);

        uint c1 = dom1 != 0 ? dom1 : 0xFF7C4DFF;
        uint c2 = dom2 != 0 && dom2 != dom1 ? dom2 : 0xFF00E5FF;
        float cx = stage.X + stage.W * 0.5f, cy = stage.Y + stage.H * 0.50f;
        float minDim = MathF.Min(stage.W, stage.H);

        if (!_orbsInited)
        {
            for (int i = 0; i < MaxOrbs; i++)
            {
                _orbs[i] = new Orb
                {
                    Ang = i * MathF.Tau / MaxOrbs,
                    Rad = 0.20f + Rand01() * 0.55f,
                    VelR = 0f,
                    Size = 2.0f + Rand01() * 3.4f,
                    Col = (i & 1) == 0 ? c1 : c2,
                };
            }
            _orbsInited = true;
        }

        if (beat)
        {
            if (drop > 0.30f || Rand01() < 0.35f) _rotDir = -_rotDir;
            for (int i = 0; i < MaxOrbs; i++)
            {
                _orbs[i].VelR += (0.55f + bass * 0.85f + drop * 0.70f) * (0.6f + Rand01() * 0.8f);
                _orbs[i].Col = (i & 1) == 0 ? c1 : c2;
            }
        }

        _rotPhase += dt * _rotDir * (0.45f + mid * 1.25f + _beatEnv * 2.2f);

        // Background beat aura
        var (r1, g1, b1) = MusicStageEffects.VividPaletteColor(c1);
        Gfx.RadialGlow(cx, cy, minDim * (0.48f + _beatEnv * 0.18f), minDim * (0.42f + _beatEnv * 0.16f),
            r1, g1, b1, Math.Clamp((0.14f + bass * 0.18f + _beatEnv * 0.22f) * calm, 0f, 0.50f), slot: 4);

        // 5 concentric rotating geometric beat rings (hexagons / octagons)
        for (int ring = 0; ring < 5; ring++)
        {
            int sides = (ring & 1) == 0 ? 6 : 8;
            float baseR = minDim * (0.14f + ring * 0.095f);
            float beatKick = _beatEnv * (16f + ring * 8f) + bass * (10f + ring * 5f);
            float rad = baseR + beatKick;
            float rot = _rotPhase * ((ring & 1) == 0 ? 1f : -0.78f) + ring * 0.45f;
            uint col = (ring & 1) == 0 ? c1 : c2;
            float a = Math.Clamp((0.28f + _beatEnv * 0.42f + bass * 0.20f) * (1f - ring * 0.11f) * calm, 0.06f, 0.92f);

            float px = 0f, py = 0f;
            for (int s = 0; s <= sides; s++)
            {
                float ang = rot + s * MathF.Tau / sides;
                float x = cx + MathF.Cos(ang) * rad;
                float y = cy + MathF.Sin(ang) * rad * 0.86f;
                if (s > 0)
                {
                    Gfx.Line(px, py, x, y, Gfx.Fade(col, a * 0.25f), 8.0f);
                    Gfx.Line(px, py, x, y, Gfx.Fade(col, a), 2.0f + _beatEnv * 1.4f);
                    if (ring <= 1)
                        Gfx.Line(px, py, x, y, Gfx.Fade(0xFFFFFFFF, a * 0.55f), 0.9f);
                }
                px = x; py = y;
            }
        }

        // Orbiting & bursting beat orbs
        float maxOrbR = MathF.Max(stage.W, stage.H) * 0.54f;
        for (int i = 0; i < MaxOrbs; i++)
        {
            _orbs[i].Ang += dt * ((i & 1) == 0 ? 0.42f : -0.34f) * (0.6f + high * 1.4f + _beatEnv * 0.8f);
            _orbs[i].Rad += _orbs[i].VelR * dt;
            _orbs[i].VelR *= MathF.Exp(-dt * 4.5f);
            // Elastic pull back toward home orbit
            float targetR = 0.22f + (i % 7) * 0.095f;
            _orbs[i].Rad += (targetR - _orbs[i].Rad) * (1f - MathF.Exp(-dt * 2.4f));
            if (_orbs[i].Rad > 1.15f) _orbs[i].Rad = 0.20f;

            float r = _orbs[i].Rad * maxOrbR;
            float x = cx + MathF.Cos(_orbs[i].Ang) * r;
            float y = cy + MathF.Sin(_orbs[i].Ang) * r * 0.72f;
            float sz = _orbs[i].Size * (0.85f + _beatEnv * 0.75f + hit * 0.45f);
            float a = Math.Clamp((0.35f + _beatEnv * 0.45f) * calm, 0.08f, 0.92f);
            Gfx.Circle(x, y, sz * 2.6f, Gfx.Fade(_orbs[i].Col, a * 0.22f));
            Gfx.Circle(x, y, sz, Gfx.Fade(0xFFFFFFFF, a * 0.88f));
        }

        UI.Animate();
    }
}
