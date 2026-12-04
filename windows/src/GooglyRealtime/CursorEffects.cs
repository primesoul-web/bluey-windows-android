namespace GooglyRealtime;

/// <summary>Named blueberry palette colors mapped cleanly to WPF brushes in the overlay.</summary>
public enum BerryColor
{
    Berry1,
    Berry2,
    Berry3,
    Berry4,
}

/// <summary>Eight-point sparkle polygon and CoreAnimation-matched timing curves for M3.2 effects.</summary>
public static class EffectCurves
{
    public static TimingCurve RingEase { get; } = new(0.2, 0.7, 0.3, 1);
    public static TimingCurve StarMove { get; } = new(0.1, 0.8, 0.3, 1);
    public static TimingCurve EaseOut { get; } = new(0, 0, 0.58, 1);

    /// <summary>Returns the 8 vertices of Bluey's 4-pointed sparkle star (outer radius, inner 0.4×radius),
    /// matching <c>Teardrop.star(radius:)</c> in <c>Mac/CursorOverlay.swift</c>.</summary>
    public static Pt[] StarVertices(double radius)
    {
        var points = new Pt[8];
        for (var i = 0; i < 8; i++)
        {
            var r = i % 2 == 0 ? radius : radius * 0.4;
            var a = i * Math.PI / 4 - Math.PI / 2;
            points[i] = new Pt(Math.Cos(a) * r, Math.Sin(a) * r);
        }
        return points;
    }

    internal static void StepDampedSpring(
        ref double value,
        ref double velocity,
        double target,
        double stiffness,
        double dampingRatio,
        double dt)
    {
        var c = 2 * Math.Sqrt(stiffness) * dampingRatio;
        velocity += (stiffness * (target - value) - c * velocity) * dt;
        value += velocity * dt;
    }

    internal static double StarOpacity(double progress) =>
        progress <= 0.45 ? 1 : Math.Max(0, 1 - (progress - 0.45) / 0.55);

    internal static double GlyphOpacity(double progress)
    {
        if (progress < 0) return 0;
        if (progress < 0.12) return progress / 0.12;
        if (progress <= 0.55) return 1;
        return Math.Max(0, 1 - (progress - 0.55) / 0.45);
    }

    internal static double BubbleOpacity(double age, double life)
    {
        if (age <= 0 || age >= life || life <= 0) return 0;
        var fadeIn = Math.Min(1, age / 0.12);
        var fadeOut = Math.Min(1, (life - age) / 0.3);
        return Math.Clamp(Math.Min(fadeIn, fadeOut), 0, 1);
    }
}

/// <summary>One frame of the tapered comet ribbon trailing the flying cursor.</summary>
public readonly record struct CometFrame(Pt[] Vertices, double Opacity, bool SpawnTwinkle)
{
    public static CometFrame Empty => new(Array.Empty<Pt>(), 0, false);
}

/// <summary>Collects recent body centers (0.2 s window) and constructs the tapered comet polygon
/// above 260 pt/s, plus 50 ms twinkle cadence above 900 pt/s.</summary>
public sealed class CometTrail
{
    private readonly List<(Pt Center, double Time)> _samples = new();
    private double _lastTwinkle = double.NegativeInfinity;

    public int SampleCount => _samples.Count;

    public CometFrame Update(
        Pt center,
        double now,
        double speed,
        double size,
        double cursorOpacity,
        bool visible,
        string trailMode)
    {
        _samples.Add((center, now));
        _samples.RemoveAll(s => now - s.Time > 0.2);

        if (!visible ||
            !string.Equals(trailMode, "comet", StringComparison.OrdinalIgnoreCase) ||
            _samples.Count <= 2 ||
            speed <= 260 ||
            cursorOpacity <= 0.01)
        {
            return CometFrame.Empty;
        }

        var count = _samples.Count;
        var vertices = new Pt[count * 2];
        var head = size * 0.42;
        for (var i = 0; i < count; i++)
        {
            var p = _samples[i].Center;
            var prev = _samples[Math.Max(0, i - 1)].Center;
            var next = _samples[Math.Min(count - 1, i + 1)].Center;
            var nx = -(next.Y - prev.Y);
            var ny = next.X - prev.X;
            var length = Math.Max(Math.Sqrt(nx * nx + ny * ny), 0.001);
            nx /= length;
            ny /= length;

            var halfWidth = head * Math.Pow(i / (double)(count - 1), 1.3) / 2;
            vertices[i] = new Pt(p.X + nx * halfWidth, p.Y + ny * halfWidth);
            vertices[vertices.Length - 1 - i] = new Pt(p.X - nx * halfWidth, p.Y - ny * halfWidth);
        }

        var opacity = Math.Min(1, (speed - 260) / 900) * 0.26 * cursorOpacity;
        var twinkle = false;
        if (speed > 900 && now - _lastTwinkle > 0.05)
        {
            _lastTwinkle = now;
            twinkle = true;
        }
        return new CometFrame(vertices, opacity, twinkle);
    }

    public void Clear()
    {
        _samples.Clear();
        _lastTwinkle = double.NegativeInfinity;
    }
}

/// <summary>One quadratic Bézier string anchoring the flying cursor back to the phone.</summary>
public readonly record struct StringCurve(Pt From, Pt Control, Pt To, double Opacity);

/// <summary>Balloon string attached to the phone anchor below the bottom edge, with slack and damped
/// spring sway (<c>k = 22, damping = 0.55</c>).</summary>
public sealed class CursorString
{
    private Pt? _mid;
    private double _vx;
    private double _vy;

    public StringCurve? Update(
        Pt bodyCenter,
        Sz bounds,
        double phonePosition,
        double now,
        double dt,
        double cursorOpacity,
        bool visible,
        string trailMode)
    {
        if (!visible ||
            !string.Equals(trailMode, "string", StringComparison.OrdinalIgnoreCase) ||
            cursorOpacity <= 0.02)
        {
            _mid = null;
            _vx = 0;
            _vy = 0;
            return null;
        }

        var from = new Pt(bounds.Width * phonePosition, bounds.Height + 4);
        var to = bodyCenter;
        var distance = (to - from).Length;
        var slack = Math.Max(0, 160 - distance * 0.12);
        var goal = new Pt(
            (from.X + to.X) / 2 + Math.Sin(now * 1.3) * 6,
            (from.Y + to.Y) / 2 + slack);

        var mid = _mid ?? goal;
        var mx = mid.X;
        var my = mid.Y;
        EffectCurves.StepDampedSpring(ref mx, ref _vx, goal.X, stiffness: 22, dampingRatio: 0.55, dt);
        EffectCurves.StepDampedSpring(ref my, ref _vy, goal.Y, stiffness: 22, dampingRatio: 0.55, dt);
        _mid = new Pt(mx, my);

        var control = new Pt(2 * mx - (from.X + to.X) / 2, 2 * my - (from.Y + to.Y) / 2);
        return new StringCurve(from, control, to, cursorOpacity);
    }

    public void Reset()
    {
        _mid = null;
        _vx = 0;
        _vy = 0;
    }
}

public readonly record struct RingFrame(Pt Center, double Radius, BerryColor Color, double Opacity, double Scale);

public readonly record struct StarFrame(Pt Center, double Radius, BerryColor Color, double Opacity, double Scale, double AngleRadians);

public readonly record struct GlyphFrame(string Text, Pt Center, double Opacity, double Scale);

public readonly record struct LabelBubbleFrame(string Text, double Opacity, double Scale, double Age, double Life);

/// <summary>Evaluates active fire-and-forget effects (rings, 8-point stars, floating typed glyphs)
/// and the active key/action label bubble on the shared overlay clock.</summary>
public sealed class EffectTimeline
{
    private readonly record struct RingEntry(Pt Center, double Radius, BerryColor Color, double Alpha, double Born, double Duration);
    private readonly record struct StarEntry(Pt Start, Pt Travel, double Radius, BerryColor Color, double SpinEnd, double Born, double Duration);
    private readonly record struct GlyphEntry(string Text, Pt Start, Pt Travel, double Born, double Duration);

    private sealed class BubbleEntry
    {
        public required string Text { get; init; }
        public required double Born { get; init; }
        public required double Life { get; init; }
        public double Scale = 0.4;
        public double Velocity = 3.6; // CASpringAnimation(damping: 11, initialVelocity: 6) normalized to (1 - 0.4)
    }

    private readonly Random _random;
    private readonly List<RingEntry> _rings = new();
    private readonly List<StarEntry> _stars = new();
    private readonly List<GlyphEntry> _glyphs = new();
    private BubbleEntry? _bubble;

    public EffectTimeline(Random? random = null) => _random = random ?? new Random();

    public bool HasActive => _rings.Count > 0 || _stars.Count > 0 || _glyphs.Count > 0 || _bubble is not null;
    public int RingCount => _rings.Count;
    public int StarCount => _stars.Count;
    public int GlyphCount => _glyphs.Count;
    public bool HasBubble => _bubble is not null;

    /// <summary>Soft ring on arrival at a pointed spot.</summary>
    public void SoftLand(Pt point, double now) =>
        AddRing(point, radius: 30, BerryColor.Berry2, alpha: 0.55, now, duration: 0.7);

    /// <summary>Ring + 3 rising stars where the cursor launches out of or docks back into the phone.</summary>
    public void Puff(Pt point, bool showCursor, double now)
    {
        if (!showCursor) return;
        AddRing(point, radius: 26, BerryColor.Berry1, alpha: 0.6, now, duration: 0.55);
        for (var i = 0; i < 3; i++)
        {
            var dx = (i - 1) * 14.0;
            AddStar(new Pt(point.X + dx, point.Y - 4), radius: 4, new Pt(dx * 0.6, -28), BerryColor.Berry1, now, duration: 0.6);
        }
    }

    /// <summary>Click burst: ring (Berry3 for right-click) + 6 scattered spinning stars.</summary>
    public void ClickBurst(Pt point, bool right, double now)
    {
        AddRing(point, radius: 38, right ? BerryColor.Berry3 : BerryColor.Berry2, alpha: 0.85, now, duration: 0.65);
        BerryColor[] colors = [BerryColor.Berry1, BerryColor.Berry2, BerryColor.Berry3];
        for (var i = 0; i < 6; i++)
        {
            var a = i / 6.0 * 2 * Math.PI + NextRange(-0.25, 0.25);
            var distance = NextRange(34, 58);
            var radius = NextRange(4, 7);
            var color = colors[_random.Next(colors.Length)];
            AddStar(point, radius, new Pt(Math.Cos(a) * distance, Math.Sin(a) * distance), color, now, duration: 0.55);
        }
    }

    /// <summary>Comet speed twinkle near the cursor body center.</summary>
    public void Twinkle(Pt center, double now)
    {
        var jitter = new Pt(NextRange(-10, 10), NextRange(-10, 10));
        var travel = new Pt(NextRange(-8, 8), NextRange(6, 18));
        var radius = NextRange(3, 5.5);
        var color = _random.Next(2) == 0 ? BerryColor.Berry1 : BerryColor.Berry2;
        AddStar(center + jitter, radius, travel, color, now, duration: 0.5);
    }

    /// <summary>Floating non-whitespace characters rising above the cursor while typing.</summary>
    public void Typed(string text, Pt tip, double size, double cursorOpacity, bool showCursor, double now)
    {
        if (!showCursor || cursorOpacity <= 0.1 || string.IsNullOrEmpty(text)) return;

        var visibleCount = 0;
        for (var i = 0; i < text.Length; i++)
            if (!char.IsWhiteSpace(text[i])) visibleCount++;
        if (visibleCount == 0) return;

        var multi = visibleCount > 1;
        var sharedDrift = multi ? NextRange(-4, 6) : 0;
        var visibleIndex = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch)) continue;

            // Single characters drift freely while multi-character strings advance by 15 pt per glyph
            // with minimal relative jitter so letters never pile onto one another mid-flight.
            var startX = multi
                ? tip.X + size * 0.35 + visibleIndex * 15.0
                : tip.X + size * 0.55;
            var start = new Pt(startX, tip.Y - 6);
            var driftX = multi ? sharedDrift + NextRange(-1.5, 1.5) : NextRange(-12, 16);
            var travel = new Pt(driftX, -46);
            _glyphs.Add(new GlyphEntry(ch.ToString(), start, travel, now, Duration: 0.9));
            visibleIndex++;
        }
    }

    /// <summary>Shows a label pill beside the cursor (replacing any earlier bubble).</summary>
    public void ShowBubble(string text, bool showCursor, double now, double life = 1.4)
    {
        if (!showCursor || string.IsNullOrEmpty(text)) return;
        _bubble = new BubbleEntry { Text = text, Born = now, Life = life };
    }

    public void Clear()
    {
        _rings.Clear();
        _stars.Clear();
        _glyphs.Clear();
        _bubble = null;
    }

    public void Step(double now, double dt)
    {
        _rings.RemoveAll(r => now - r.Born > r.Duration);
        _stars.RemoveAll(s => now - s.Born > s.Duration);
        _glyphs.RemoveAll(g => now - g.Born > g.Duration);

        if (_bubble is { } b)
        {
            if (now - b.Born > b.Life)
            {
                _bubble = null;
            }
            else
            {
                // Sub-step spring so varying refresh rates stay bit-stable around stiffness 100.
                var steps = Math.Max(1, (int)Math.Ceiling(dt * 180));
                var stepDt = dt / steps;
                for (var i = 0; i < steps; i++)
                    EffectCurves.StepDampedSpring(ref b.Scale, ref b.Velocity, 1.0, stiffness: 100, dampingRatio: 0.55, stepDt);
            }
        }
    }

    public void Evaluate(
        double now,
        List<RingFrame> rings,
        List<StarFrame> stars,
        List<GlyphFrame> glyphs,
        out LabelBubbleFrame? bubble)
    {
        rings.Clear();
        foreach (var r in _rings)
        {
            var p = Math.Clamp((now - r.Born) / r.Duration, 0, 1);
            var e = EffectCurves.RingEase.Value(p);
            rings.Add(new RingFrame(r.Center, r.Radius, r.Color, r.Alpha * (1 - e), 0.3 + 0.7 * e));
        }

        stars.Clear();
        foreach (var s in _stars)
        {
            var p = Math.Clamp((now - s.Born) / s.Duration, 0, 1);
            var e = EffectCurves.StarMove.Value(p);
            stars.Add(new StarFrame(
                s.Start + s.Travel * e,
                s.Radius,
                s.Color,
                EffectCurves.StarOpacity(p),
                1.0 - 0.6 * p,
                s.SpinEnd * p));
        }

        glyphs.Clear();
        foreach (var g in _glyphs)
        {
            var p = Math.Clamp((now - g.Born) / g.Duration, 0, 1);
            var e = EffectCurves.EaseOut.Value(p);
            glyphs.Add(new GlyphFrame(g.Text, g.Start + g.Travel * e, EffectCurves.GlyphOpacity(p), 1.1 - 0.35 * p));
        }

        if (_bubble is { } b)
        {
            var age = Math.Max(0, now - b.Born);
            bubble = new LabelBubbleFrame(b.Text, EffectCurves.BubbleOpacity(age, b.Life), Math.Max(0.05, b.Scale), age, b.Life);
        }
        else
        {
            bubble = null;
        }
    }

    /// <summary>Computes top-left bubble origin (y down), flipping to the left of the tip near the right edge
    /// and floating smoothly upward over the first 0.3 s.</summary>
    public static Pt LabelBubbleOrigin(
        double bubbleWidth,
        double age,
        Pt tip,
        double size,
        double cursorOpacity,
        Sz bounds,
        double phonePosition)
    {
        double x, y;
        if (cursorOpacity > 0.1)
        {
            x = tip.X + size * 1.05;
            y = tip.Y - size * 0.1;
            if (x + bubbleWidth > bounds.Width - 12)
                x = tip.X - bubbleWidth - size * 0.3;
        }
        else
        {
            x = bounds.Width * phonePosition;
            y = bounds.Height - size * 1.3;
            if (x + bubbleWidth > bounds.Width - 12)
                x = bounds.Width - bubbleWidth - 12;
        }
        x = Math.Clamp(x, 12, Math.Max(12, bounds.Width - bubbleWidth - 12));
        y -= Math.Min(Math.Max(age, 0), 0.3) * 20;
        return new Pt(x, y);
    }

    private void AddRing(Pt center, double radius, BerryColor color, double alpha, double now, double duration) =>
        _rings.Add(new RingEntry(center, radius, color, alpha, now, duration));

    private void AddStar(Pt start, double radius, Pt travel, BerryColor color, double now, double duration) =>
        _stars.Add(new StarEntry(start, travel, radius, color, NextRange(-2.5, 2.5), now, duration));

    private double NextRange(double min, double max) => min + _random.NextDouble() * (max - min);
}

/// <summary>Formats shortcut strings for the cursor's label pill (D10 Windows display convention:
/// <c>cmd/meta/super → Ctrl</c>, <c>Ctrl+T</c>, <c>↩</c>, arrows).</summary>
public static class KeyLabel
{
    public static string Format(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return "";
        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var formatted = new List<string>(parts.Length);
        foreach (var raw in parts)
        {
            var token = raw.ToLowerInvariant() switch
            {
                "cmd" or "command" or "meta" or "super" or "ctrl" or "control" => "Ctrl",
                "alt" or "option" or "opt" => "Alt",
                "shift" => "Shift",
                "win" or "windows" => "Win",
                "return" or "enter" => "↩",
                "tab" => "⇥",
                "escape" or "esc" => "Esc",
                "space" => "Space",
                "backspace" or "delete" or "del" => "⌫",
                "up" => "↑",
                "down" => "↓",
                "left" => "←",
                "right" => "→",
                var s when s.Length == 1 => s.ToUpperInvariant(),
                _ => char.ToUpperInvariant(raw[0]) + raw[1..],
            };
            if (!formatted.Contains(token, StringComparer.Ordinal))
                formatted.Add(token);
        }
        return string.Join("+", formatted);
    }
}
