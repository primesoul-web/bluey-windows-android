using System.Globalization;

namespace GooglyRealtime;

/// <summary>Rectangle in primary-screen DIPs (top-left origin, y down), WPF-free.</summary>
public readonly record struct RectBox(double X, double Y, double Width, double Height)
{
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double MidX => X + Width / 2;
    public double MidY => Y + Height / 2;
    public double MinY => Y;
    public double MaxY => Y + Height;
}

/// <summary>One identified thing on screen (populated by M4's look_at_screen).</summary>
public readonly record struct ScreenTarget(string Id, string Text, RectBox Rect);

/// <summary>Snapshot of identified screen targets from the latest look_at_screen.</summary>
public sealed class ScreenSnapshot
{
    public Sz Size { get; }
    private readonly IReadOnlyList<ScreenTarget> _targets;

    public ScreenSnapshot(Sz size, IReadOnlyList<ScreenTarget> targets)
    {
        Size = size;
        _targets = targets;
    }

    public IReadOnlyList<ScreenTarget> Targets => _targets;

    /// <summary>First <paramref name="maxLines"/> visible text snippets joined by " / " for research context.</summary>
    public string? ContextSummary(int maxLines = 40)
    {
        var items = _targets
            .Select(t => t.Text?.Trim() ?? "")
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(maxLines)
            .ToArray();
        return items.Length == 0 ? null : string.Join(" / ", items);
    }

    public ScreenTarget? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        for (var i = 0; i < _targets.Count; i++)
        {
            if (string.Equals(_targets[i].Id, id, StringComparison.OrdinalIgnoreCase))
                return _targets[i];
        }
        return null;
    }
}

/// <summary>Helpers mapping the model's 0–1000 grid onto primary-screen DIPs.</summary>
public static class GridMath
{
    public static Pt GridPoint(double x, double y, Sz screenSize) =>
        new(Math.Clamp(x, 0, 1000) / 1000.0 * screenSize.Width,
            Math.Clamp(y, 0, 1000) / 1000.0 * screenSize.Height);

    public static RectBox SpotRect(Pt spot) => new(spot.X - 16, spot.Y - 16, 32, 32);

    /// <summary>Accepts grid-coordinate strings like <c>"500,250"</c> or <c>"@500,250"</c>
    /// for M3's <c>point_at</c> spot fallback before M4's UI reader lands.</summary>
    public static bool TryParseSpotTarget(string? raw, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = raw.Trim().TrimStart('@').Trim('(', ')');
        var parts = clean.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return false;
        return double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)
            && double.IsFinite(x) && double.IsFinite(y);
    }
}

public enum ChoreographKind
{
    Wait,
    FlyTo,
    GoHome,
    Stop,
}

public readonly record struct ChoreographStep(ChoreographKind Kind, Pt Spot, RectBox Thing)
{
    public static ChoreographStep Wait => new(ChoreographKind.Wait, default, default);
    public static ChoreographStep GoHome => new(ChoreographKind.GoHome, default, default);
    public static ChoreographStep Stop => new(ChoreographKind.Stop, default, default);
    public static ChoreographStep FlyTo(Pt spot, RectBox thing) => new(ChoreographKind.FlyTo, spot, thing);
}

/// <summary>
/// FIFO pointing queue and return-home scheduler (port of <c>RealtimeHost.swift</c> lines 498–566):
/// flights reserve <c>1.0 s</c> + <c>2.2 s</c> minimum hold, stay pinned while speaking/reading,
/// and return home <c>1.2 s</c> after quiet once <c>stop_pointing</c> was requested or after
/// <c>5.0 s</c> idle.
/// </summary>
public sealed class PointingChoreographer
{
    public const double FlightSeconds = 1.0;
    public const double MinimumHoldSeconds = 2.2;
    public const double HomeAfterStopSeconds = 1.2;
    public const double IdleHomeSeconds = 5.0;

    private readonly Queue<(Pt Spot, RectBox Thing)> _queue = new();
    private double _holdUntil;
    private double _quietSince;

    public bool Awake { get; private set; }
    public bool Speaking { get; private set; }
    public bool HomeRequested { get; private set; }
    public int PendingCount => _queue.Count;

    public void Enqueue(Pt spot, RectBox thing)
    {
        _queue.Enqueue((spot, thing));
        HomeRequested = false;
    }

    public void RequestHome() => HomeRequested = true;

    public void SetSpeaking(bool on, double now)
    {
        if (Speaking && !on) _quietSince = now;
        Speaking = on;
    }

    public void SetAwake(bool on, double now)
    {
        Awake = on;
        if (!on)
        {
            Clear();
            Speaking = false;
            _quietSince = now;
        }
    }

    public void Clear()
    {
        _queue.Clear();
        _holdUntil = 0;
        HomeRequested = false;
    }

    /// <summary>Called after an action tool finishes to hold briefly before drifting home.</summary>
    public void HoldAfterAction(double now, double seconds = 1.5)
    {
        _holdUntil = now + seconds;
        if (!Speaking) _quietSince = now;
    }

    public ChoreographStep Step(double now, bool isHome)
    {
        if (now >= _holdUntil && _queue.Count > 0)
        {
            var (spot, thing) = _queue.Dequeue();
            if (!Speaking) _quietSince = now;
            _holdUntil = now + FlightSeconds + MinimumHoldSeconds;
            return ChoreographStep.FlyTo(spot, thing);
        }

        if (_queue.Count > 0 || now < _holdUntil) return ChoreographStep.Wait;

        if (isHome)
        {
            HomeRequested = false;
            return ChoreographStep.Stop;
        }

        var quietFor = Speaking ? 0 : now - _quietSince;
        if ((HomeRequested && quietFor > HomeAfterStopSeconds) || quietFor > IdleHomeSeconds)
        {
            HomeRequested = false;
            return ChoreographStep.GoHome;
        }

        return ChoreographStep.Wait;
    }
}

/// <summary>Placed cloud frame (top-left cloud body rect in screen DIPs, plus curved-tail geometry).</summary>
public readonly record struct SpeechPlacement(
    Pt Origin,
    double Width,
    double Height,
    bool TailUp,
    double CornerRadius,
    double BaseX,
    double TipX,
    double TailLength,
    double TailHalf);

/// <summary>
/// Pure placement ladder & tail math for Bluey's speech cloud (port of
/// <c>CursorView.renderSpeech</c> in <c>Mac/CursorOverlay.swift</c>): above pointed thing →
/// below cursor tail-up when out of room at top → above phone when idle.
/// </summary>
public static class SpeechCloudLayout
{
    public const double PadX = 24;
    public const double PadY = 15;
    public const double TailLength = 18;
    public const double Margin = 14;
    public const double MaxCornerRadius = 24;
    public const double TailHalfWidth = 13;

    public static SpeechPlacement Place(
        double width,
        double height,
        Sz bounds,
        bool pointing,
        Pt tip,
        double cursorSize,
        double phonePosition,
        RectBox? targetRect,
        double age)
    {
        Pt target;
        Pt origin;
        var tailUp = false;

        if (pointing)
        {
            var thing = targetRect ?? new RectBox(tip.X - 12, tip.Y - 30, 24, 24);
            target = new Pt(thing.MidX, thing.MinY - 10);
            origin = new Pt(target.X - width / 2, target.Y - TailLength - height);
            if (origin.Y < Margin)
            {
                target = new Pt(tip.X + cursorSize * 0.5, tip.Y + cursorSize * 1.35);
                origin = new Pt(target.X - width / 2, target.Y + TailLength);
                tailUp = true;
            }
        }
        else
        {
            target = new Pt(bounds.Width * phonePosition, bounds.Height - cursorSize * 0.9);
            origin = new Pt(target.X - width / 2, target.Y - TailLength - height);
        }

        var maxX = Math.Max(Margin, bounds.Width - width - Margin);
        var maxY = Math.Max(Margin, bounds.Height - height - Margin);
        origin = new Pt(Math.Clamp(origin.X, Margin, maxX), Math.Clamp(origin.Y, Margin, maxY));

        var bob = Math.Sin(Math.Max(0, age) * 2.2) * 2;
        origin = new Pt(origin.X, origin.Y + bob);
        target = new Pt(target.X, target.Y + bob * 0.5);

        var r = Math.Min(MaxCornerRadius, height / 2);
        var localX = target.X - origin.X;
        var minBase = r + TailHalfWidth + 2;
        var maxBase = Math.Max(minBase, width - r - TailHalfWidth - 2);
        var baseX = Math.Clamp(localX, minBase, maxBase);
        var lean = Math.Clamp(localX - baseX, -TailLength * 1.4, TailLength * 1.4);
        var tipX = baseX + lean;

        return new SpeechPlacement(origin, width, height, tailUp, r, baseX, tipX, TailLength, TailHalfWidth);
    }
}

public readonly record struct SpeechBubbleVisualState(bool Visible, double Opacity, double Scale, double Age);

/// <summary>Tracks the speech cloud's spring pop-in (0.55 → 1, k=260, damping=12, 0.12 s fade-in),
/// gentle bob clock, and 0.22 s ease-in shrink fade-out (1 → 0.85).</summary>
public sealed class SpeechBubbleAnimator
{
    private static readonly TimingCurve FadeOutCurve = new(0.42, 0, 1, 1);
    private const double PopStiffness = 260;
    private static readonly double PopDampingRatio = 12.0 / (2 * Math.Sqrt(PopStiffness));

    private enum Phase { Hidden, Showing, Hiding }

    private Phase _phase = Phase.Hidden;
    private double _born;
    private double _hideStart;
    private double _hideStartOpacity;
    private double _hideStartScale;
    private double _opacity;
    private double _scale = 1;
    private double _scaleVel;

    public bool IsActive => _phase != Phase.Hidden;

    public void Show(double now)
    {
        if (_phase != Phase.Showing)
        {
            _born = now;
            _scale = 0.55;
            _scaleVel = 4 * (1 - 0.55); // CASpringAnimation initialVelocity 4 normalized to (1 - 0.55)
            _opacity = 0;
            _phase = Phase.Showing;
        }
    }

    public void Hide(double now)
    {
        if (_phase != Phase.Showing) return;
        _phase = Phase.Hiding;
        _hideStart = now;
        _hideStartOpacity = _opacity;
        _hideStartScale = _scale;
    }

    public void SnapHidden()
    {
        _phase = Phase.Hidden;
        _opacity = 0;
        _scale = 1;
        _scaleVel = 0;
    }

    public SpeechBubbleVisualState Step(double now, double dt)
    {
        switch (_phase)
        {
            case Phase.Showing:
            {
                var age = Math.Max(0, now - _born);
                _opacity = Math.Clamp(age / 0.12, 0, 1);
                var steps = Math.Max(1, (int)Math.Ceiling(dt * 240));
                var stepDt = dt / steps;
                for (var i = 0; i < steps; i++)
                    EffectCurves.StepDampedSpring(ref _scale, ref _scaleVel, 1.0, PopStiffness, PopDampingRatio, stepDt);
                return new SpeechBubbleVisualState(true, _opacity, Math.Max(0.1, _scale), age);
            }

            case Phase.Hiding:
            {
                var elapsed = now - _hideStart;
                if (elapsed >= 0.22)
                {
                    SnapHidden();
                    return new SpeechBubbleVisualState(false, 0, 1, 0);
                }
                var e = FadeOutCurve.Value(Math.Clamp(elapsed / 0.22, 0, 1));
                _opacity = _hideStartOpacity * (1 - e);
                _scale = _hideStartScale + (0.85 - _hideStartScale) * e;
                return new SpeechBubbleVisualState(true, _opacity, _scale, Math.Max(0, now - _born));
            }

            default:
                return new SpeechBubbleVisualState(false, 0, 1, 0);
        }
    }
}
