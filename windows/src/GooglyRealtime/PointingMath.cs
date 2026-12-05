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

/// <summary>One identified thing on screen (text line L#, word W#, or control C#).</summary>
public readonly record struct ScreenTarget(string Id, string Text, RectBox Rect);

/// <summary>One interactive accessibility control on screen (C1..C140), in overlay DIPs.</summary>
public readonly record struct ScreenControl(string Id, string Kind, string Label, RectBox Rect);

/// <summary>One OCR line paired with its constituent word bounding boxes.</summary>
public readonly record struct OcrLineEntry(ScreenTarget Line, IReadOnlyList<ScreenTarget> Words);

/// <summary>Raw OCR observation before reading-order sorting and ID assignment.</summary>
public readonly record struct RawOcrWord(string Text, RectBox RectDip);

/// <summary>Raw OCR line observation with normalized top-down rect (0..1) and DIP rect.</summary>
public readonly record struct RawOcrLine(
    string Text,
    double NormTop,
    double NormLeft,
    RectBox RectDip,
    IReadOnlyList<RawOcrWord> Words);

/// <summary>Raw UIA control observation prior to reading-order sort and deduplication.</summary>
public readonly record struct RawControlItem(string Kind, string Label, RectBox RectDip);

/// <summary>Snapshot of identified screen targets from the latest <c>look_at_screen</c>.</summary>
public sealed class ScreenSnapshot
{
    public Sz Size { get; }
    public string? AppName { get; }
    public IReadOnlyList<ScreenControl> Controls { get; }
    public IReadOnlyList<OcrLineEntry> Lines { get; }
    private readonly IReadOnlyList<ScreenTarget> _targets;

    public ScreenSnapshot(Sz size, IReadOnlyList<ScreenTarget> targets)
    {
        Size = size;
        _targets = targets;
        Controls = Array.Empty<ScreenControl>();
        Lines = Array.Empty<OcrLineEntry>();
    }

    public ScreenSnapshot(
        Sz size,
        string? appName,
        IReadOnlyList<ScreenControl> controls,
        IReadOnlyList<OcrLineEntry> lines)
    {
        Size = size;
        AppName = string.IsNullOrWhiteSpace(appName) ? null : appName.Trim();
        Controls = controls;
        Lines = lines;
        _targets = Array.Empty<ScreenTarget>();
    }

    public IReadOnlyList<ScreenTarget> Targets => _targets;

    /// <summary>First <paramref name="maxLines"/> visible text snippets joined by " / " for research context.</summary>
    public string? ContextSummary(int maxLines = 40)
    {
        var source = Lines.Count > 0 ? Lines.Select(l => l.Line.Text) : _targets.Select(t => t.Text);
        var items = source
            .Select(t => t?.Trim() ?? "")
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(maxLines)
            .ToArray();
        return items.Length == 0 ? null : string.Join(" / ", items);
    }

    public ScreenTarget? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var wanted = id.Trim();

        for (var i = 0; i < Controls.Count; i++)
        {
            var c = Controls[i];
            if (string.Equals(c.Id, wanted, StringComparison.OrdinalIgnoreCase))
                return new ScreenTarget(c.Id, string.IsNullOrEmpty(c.Label) ? c.Kind : c.Label, c.Rect);
        }

        for (var i = 0; i < Lines.Count; i++)
        {
            var entry = Lines[i];
            if (string.Equals(entry.Line.Id, wanted, StringComparison.OrdinalIgnoreCase))
                return entry.Line;
            for (var j = 0; j < entry.Words.Count; j++)
            {
                if (string.Equals(entry.Words[j].Id, wanted, StringComparison.OrdinalIgnoreCase))
                    return entry.Words[j];
            }
        }

        for (var i = 0; i < _targets.Count; i++)
        {
            if (string.Equals(_targets[i].Id, wanted, StringComparison.OrdinalIgnoreCase))
                return _targets[i];
        }
        return null;
    }

    /// <summary>What's under (or within 60 pt of) <paramref name="point"/>: smallest matching target first.</summary>
    public ScreenTarget? FindNear(Pt point)
    {
        var candidates = EnumerateAllTargets().ToList();
        if (candidates.Count == 0) return null;

        ScreenTarget? insideSmallest = null;
        var smallestArea = double.PositiveInfinity;
        foreach (var c in candidates)
        {
            var left = c.Rect.X - 6;
            var top = c.Rect.Y - 6;
            var right = c.Rect.Right + 6;
            var bottom = c.Rect.Bottom + 6;
            if (point.X >= left && point.X <= right && point.Y >= top && point.Y <= bottom)
            {
                var area = c.Rect.Width * c.Rect.Height;
                if (area < smallestArea)
                {
                    smallestArea = area;
                    insideSmallest = c;
                }
            }
        }
        if (insideSmallest is not null) return insideSmallest;

        ScreenTarget? nearest = null;
        var bestDist = 60.0;
        foreach (var c in candidates)
        {
            var dx = Math.Max(0, Math.Max(c.Rect.X - point.X, point.X - c.Rect.Right));
            var dy = Math.Max(0, Math.Max(c.Rect.Y - point.Y, point.Y - c.Rect.Bottom));
            var d = Math.Sqrt(dx * dx + dy * dy);
            if (d < bestDist)
            {
                bestDist = d;
                nearest = c;
            }
        }
        return nearest;
    }

    /// <summary>Upstream <c>ScreenSnapshot.targetList</c> string fed to the model on the 0–1000 grid.</summary>
    public string FormatTargetList()
    {
        string Grid(RectBox r)
        {
            var x = (int)(Math.Clamp(r.MidX / Math.Max(1, Size.Width), 0, 1) * 1000);
            var y = (int)(Math.Clamp(r.MidY / Math.Max(1, Size.Height), 0, 1) * 1000);
            return $"@{x},{y}";
        }

        var outLines = new List<string>();
        if (AppName is not null)
            outLines.Add($"Frontmost app: {AppName}");
        if (Controls.Count > 0)
        {
            outLines.Add("Controls (click these by id):");
            foreach (var c in Controls)
            {
                var labelSuffix = string.IsNullOrEmpty(c.Label) ? "" : $" \"{c.Label}\"";
                outLines.Add($"{c.Id} {c.Kind} {Grid(c.Rect)}{labelSuffix}");
            }
        }

        outLines.Add("Text on screen (L = line, W = word, @x,y on a 0-1000 grid):");
        if (Lines.Count == 0 && _targets.Count == 0)
        {
            outLines.Add("(no text found)");
        }
        else if (Lines.Count > 0)
        {
            foreach (var entry in Lines)
            {
                var wordsSuffix = entry.Words.Count > 1
                    ? " | " + string.Join(" ", entry.Words.Select(w => $"{w.Id}={w.Text}"))
                    : "";
                outLines.Add($"{entry.Line.Id} {Grid(entry.Line.Rect)} \"{entry.Line.Text}\"{wordsSuffix}");
            }
        }
        else
        {
            foreach (var t in _targets)
                outLines.Add($"{t.Id} {Grid(t.Rect)} \"{t.Text}\"");
        }

        return string.Join("\n", outLines);
    }

    /// <summary>Formats the full <c>look_at_screen</c> or post-action screen report (mouse coords + optional prefix).</summary>
    public string FormatLookResult(string? prefix, Pt mouseDip, string? permissionNotice = null)
    {
        var mx = (int)(Math.Clamp(mouseDip.X / Math.Max(1, Size.Width), 0, 1) * 1000);
        var my = (int)(Math.Clamp(mouseDip.Y / Math.Max(1, Size.Height), 0, 1) * 1000);

        var text = FormatTargetList() + $"\nThe user's mouse pointer is at @{mx},{my}";
        if (FindNear(mouseDip) is { } under)
            text += $", on {under.Id} \"{under.Text}\"";
        text += ". When they say \"this\", \"that\" or \"here\", they mean what's at their mouse pointer.";

        if (!string.IsNullOrEmpty(prefix))
            text = prefix + "\nHere's the screen now (ids have changed):\n" + text;

        if (!string.IsNullOrEmpty(permissionNotice))
            text += "\n" + permissionNotice;

        return text;
    }

    private IEnumerable<ScreenTarget> EnumerateAllTargets()
    {
        foreach (var c in Controls)
            yield return new ScreenTarget(c.Id, string.IsNullOrEmpty(c.Label) ? c.Kind : c.Label, c.Rect);
        foreach (var entry in Lines)
        {
            yield return entry.Line;
            foreach (var w in entry.Words)
                yield return w;
        }
        foreach (var t in _targets)
            yield return t;
    }
}

/// <summary>Reading-order sorting, capping, deduplication, and scaling for <c>look_at_screen</c>.</summary>
public static class ScreenLayoutMath
{
    public const int MaxOcrLines = 400;
    public const int MaxOcrWords = 600;
    public const int MaxControls = 140;
    public const int MaxImageEdgePx = 1100;

    /// <summary>Sorts OCR lines top-to-bottom within 1 % vertical bands then left-to-right, assigning <c>L#</c>/<c>W#</c>.</summary>
    public static IReadOnlyList<OcrLineEntry> BuildOcrEntries(IReadOnlyList<RawOcrLine> rawLines)
    {
        var sorted = rawLines
            .Where(l => !string.IsNullOrWhiteSpace(l.Text))
            .OrderBy(l => l, Comparer<RawOcrLine>.Create((a, b) =>
                Math.Abs(a.NormTop - b.NormTop) > 0.01
                    ? a.NormTop.CompareTo(b.NormTop)
                    : a.NormLeft.CompareTo(b.NormLeft)))
            .Take(MaxOcrLines);

        var result = new List<OcrLineEntry>();
        var lineIndex = 0;
        var wordCount = 0;
        foreach (var raw in sorted)
        {
            lineIndex++;
            var lineTarget = new ScreenTarget($"L{lineIndex}", raw.Text, raw.RectDip);
            var words = new List<ScreenTarget>();
            if (wordCount < MaxOcrWords)
            {
                foreach (var w in raw.Words)
                {
                    if (string.IsNullOrWhiteSpace(w.Text)) continue;
                    wordCount++;
                    words.Add(new ScreenTarget($"W{wordCount}", w.Text, w.RectDip));
                }
            }
            result.Add(new OcrLineEntry(lineTarget, words));
        }
        return result;
    }

    /// <summary>Deduplicates UIA controls by rounded DIP frame, sorts top-to-bottom (6 pt bands) then left-to-right.</summary>
    public static IReadOnlyList<ScreenControl> BuildControls(
        IReadOnlyList<RawControlItem> rawControls,
        Sz screenSize,
        int limit = MaxControls)
    {
        var visible = new RectBox(0, 0, screenSize.Width, screenSize.Height);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<RawControlItem>();

        foreach (var item in rawControls)
        {
            if (item.RectDip.Width <= 3 || item.RectDip.Height <= 3) continue;
            if (!Intersects(item.RectDip, visible)) continue;
            if (string.IsNullOrEmpty(item.Label) && !IsFieldKind(item.Kind)) continue;

            var key = string.Create(
                CultureInfo.InvariantCulture,
                $"{(int)item.RectDip.X},{(int)item.RectDip.Y},{(int)item.RectDip.Width},{(int)item.RectDip.Height}");
            if (seen.Add(key))
                unique.Add(item);
        }

        unique.Sort((a, b) =>
            Math.Abs(a.RectDip.Y - b.RectDip.Y) > 6
                ? a.RectDip.Y.CompareTo(b.RectDip.Y)
                : a.RectDip.X.CompareTo(b.RectDip.X));

        return unique
            .Take(limit)
            .Select((item, idx) => new ScreenControl($"C{idx + 1}", item.Kind, item.Label, item.RectDip))
            .ToArray();
    }

    public static bool IsFieldKind(string kind) =>
        kind is "text field" or "text area" or "combo box" or "search field";

    /// <summary>Builds a compact single-line control label from priority metadata and optional field value.</summary>
    public static string FormatControlLabel(
        string kind,
        string? title,
        string? description,
        string? placeholder,
        string? help,
        string? value,
        bool isPassword = false)
    {
        var parts = new List<string>();
        foreach (var candidate in new[] { title, description, placeholder, help })
        {
            var clean = candidate?.Trim();
            if (!string.IsNullOrEmpty(clean))
            {
                parts.Add(clean);
                break;
            }
        }

        if (!isPassword)
        {
            var cleanVal = value?.Trim();
            if (!string.IsNullOrEmpty(cleanVal))
            {
                var truncated = cleanVal.Length <= 40 ? cleanVal : cleanVal[..40];
                if (IsFieldKind(kind))
                    parts.Add($"contains: {truncated}");
                else if (parts.Count == 0)
                    parts.Add(truncated);
            }
        }

        return string.Join(", ", parts).Replace('\r', ' ').Replace('\n', ' ');
    }

    /// <summary>Computes JPEG dimensions scaled so the longest edge is at most <paramref name="maxEdge"/> px.</summary>
    public static (int Width, int Height) FitMaxEdge(int width, int height, int maxEdge = MaxImageEdgePx)
    {
        if (width <= 0 || height <= 0) return (1, 1);
        var longest = Math.Max(width, height);
        if (longest <= maxEdge) return (width, height);
        var scale = (double)maxEdge / longest;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static bool Intersects(RectBox a, RectBox b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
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
/// FIFO pointing queue and return-home scheduler (adapted from <c>RealtimeHost.swift</c>):
/// flights reserve <c>0.9 s</c> + <c>1.0 s</c> minimum hold, stay pinned briefly while speaking/reading,
/// and return home <c>0.35 s</c> after quiet once <c>stop_pointing</c> was requested or after
/// <c>2.4 s</c> idle so Bluey never lingers on screen longer than needed.
/// </summary>
public sealed class PointingChoreographer
{
    public const double FlightSeconds = 0.9;
    public const double MinimumHoldSeconds = 1.0;
    public const double HomeAfterStopSeconds = 0.35;
    public const double IdleHomeSeconds = 2.4;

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
    public void HoldAfterAction(double now, double seconds = 0.9)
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
