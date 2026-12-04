using GooglyRealtime;
using Xunit;

namespace GooglyProtocol.Tests;

/// <summary>
/// Pure math & lifetime tests for M3.2: redirect velocity carry, comet width/opacity
/// envelopes, balloon string spring/slack, transient effects (soft land, puff, click burst,
/// typed glyphs), label bubbles (replacement, spring overshoot, fade, edge flip), and
/// Windows key labels.
/// </summary>
public class CursorEffectsTests
{
    [Fact]
    public void Redirect_carries_previous_flight_heading_without_a_kink()
    {
        var engine = new CursorEngine { Size = 72, PhonePosition = 0.5 };
        var bounds = new Sz(1920, 1080);
        var now = 10.0;
        engine.Step(1.0 / 60, now, new Pt(960, 540), bounds);

        // Launch nearly straight right/up across the screen until velocity > 60 pt/s.
        engine.SetMode(CursorMode.Pinned(1600, 300));
        for (var i = 0; i < 20; i++)
        {
            now += 1.0 / 60;
            engine.Step(1.0 / 60, now, new Pt(960, 540), bounds);
        }
        var pre = engine.Velocity;
        Assert.True(pre.Length > 60, $"expected fast flight before redirect, got {pre.Length}");

        // Redirect sharply down-left; initial velocity should remain forward-aligned (no sharp reversal on step 1).
        engine.SetMode(CursorMode.Pinned(300, 800));
        now += 1.0 / 60;
        engine.Step(1.0 / 60, now, new Pt(960, 540), bounds);
        var post = engine.Velocity;
        var dot = (pre.X * post.X + pre.Y * post.Y) / (pre.Length * Math.Max(post.Length, 1e-6));
        Assert.True(dot > 0.7, $"redirect kinked heading: dot={dot}");
    }

    [Fact]
    public void Star_vertices_alternate_outer_and_inner_radii()
    {
        var pts = EffectCurves.StarVertices(10);
        Assert.Equal(8, pts.Length);
        Assert.Equal(0, pts[0].X, 6);
        Assert.Equal(-10, pts[0].Y, 6); // starts pointing straight up
        Assert.Equal(10, pts[0].Length, 6);
        Assert.Equal(4, pts[1].Length, 6); // 0.4 × radius
        Assert.Equal(10, pts[2].Length, 6);
        Assert.Equal(4, pts[3].Length, 6);
    }

    [Fact]
    public void Comet_trail_respects_speed_envelope_sample_window_and_twinkles()
    {
        var trail = new CometTrail();
        var t = 1.0;

        // First two frames (< 3 samples) or slow speed stay empty even if visible.
        Assert.Empty(trail.Update(new Pt(100, 100), t, speed: 500, size: 72, cursorOpacity: 1, visible: true, "comet").Vertices);
        Assert.Empty(trail.Update(new Pt(120, 100), t + 0.016, speed: 500, size: 72, cursorOpacity: 1, visible: true, "comet").Vertices);
        Assert.Empty(trail.Update(new Pt(140, 100), t + 0.032, speed: 200, size: 72, cursorOpacity: 1, visible: true, "comet").Vertices);

        // Above 260 pt/s with ≥ 3 samples yields a closed 2*n polygon whose opacity ramps to 0.26 at 1160 pt/s.
        var mid = trail.Update(new Pt(180, 100), t + 0.048, speed: 710, size: 100, cursorOpacity: 1, visible: true, "comet");
        Assert.Equal(8, mid.Vertices.Length);
        Assert.Equal((710 - 260) / 900.0 * 0.26, mid.Opacity, 6);
        Assert.False(mid.SpawnTwinkle);

        // Width at the head (index 3 / 4) equals size * 0.42; width at tail index 0 is 0.
        Assert.Equal(0, (mid.Vertices[0] - mid.Vertices[^1]).Length, 6);
        Assert.Equal(42.0, (mid.Vertices[3] - mid.Vertices[4]).Length, 6);

        // Speed > 900 pt/s fires a twinkle at 50 ms cadence and caps opacity at 0.26.
        var fast1 = trail.Update(new Pt(220, 100), t + 0.064, speed: 1500, size: 100, cursorOpacity: 1, visible: true, "comet");
        Assert.True(fast1.SpawnTwinkle);
        Assert.Equal(0.26, fast1.Opacity, 6);
        var fastSoon = trail.Update(new Pt(250, 100), t + 0.090, speed: 1500, size: 100, cursorOpacity: 1, visible: true, "comet");
        Assert.False(fastSoon.SpawnTwinkle); // within 50 ms throttle
        var fastLater = trail.Update(new Pt(290, 100), t + 0.130, speed: 1500, size: 100, cursorOpacity: 1, visible: true, "comet");
        Assert.True(fastLater.SpawnTwinkle);

        // Samples older than 0.2 s are pruned.
        var afterPrune = trail.Update(new Pt(320, 100), t + 0.40, speed: 500, size: 100, cursorOpacity: 1, visible: true, "comet");
        Assert.Empty(afterPrune.Vertices);
        Assert.Equal(1, trail.SampleCount);
    }

    [Fact]
    public void String_trail_anchors_to_phone_relaxes_slack_and_resets_when_disabled()
    {
        var s = new CursorString();
        var bounds = new Sz(1920, 1080);

        // Close to phone: slack stays positive and pulls mid slightly down.
        var near = s.Update(new Pt(960, 900), bounds, phonePosition: 0.5, now: 0, dt: 1.0 / 60, cursorOpacity: 1, visible: true, "string");
        Assert.NotNull(near);
        Assert.Equal(960, near!.Value.From.X, 6);
        Assert.Equal(1084, near.Value.From.Y, 6);
        Assert.True(near.Value.Control.Y > (near.Value.From.Y + near.Value.To.Y) / 2);

        // Switching away clears state cleanly.
        Assert.Null(s.Update(new Pt(960, 400), bounds, phonePosition: 0.5, now: 1, dt: 1.0 / 60, cursorOpacity: 1, visible: true, "comet"));
        Assert.Null(s.Update(new Pt(960, 400), bounds, phonePosition: 0.5, now: 2, dt: 1.0 / 60, cursorOpacity: 0.01, visible: true, "string"));
    }

    [Fact]
    public void Transient_effects_spawn_evaluate_and_expire_cleanly()
    {
        var timeline = new EffectTimeline(new Random(42));
        var now = 10.0;

        timeline.SoftLand(new Pt(300, 400), now);
        timeline.Puff(new Pt(960, 1080), showCursor: true, now);
        timeline.ClickBurst(new Pt(500, 500), right: true, now);
        timeline.Typed("a b", new Pt(500, 500), size: 72, cursorOpacity: 1, showCursor: true, now);

        Assert.Equal(3, timeline.RingCount); // SoftLand + Puff + ClickBurst
        Assert.Equal(9, timeline.StarCount); // 3 Puff + 6 ClickBurst
        Assert.Equal(2, timeline.GlyphCount); // space in "a b" skipped

        var rings = new List<RingFrame>();
        var stars = new List<StarFrame>();
        var glyphs = new List<GlyphFrame>();

        timeline.Step(now + 0.3, 0.3);
        timeline.Evaluate(now + 0.3, rings, stars, glyphs, out var bubble);
        Assert.Null(bubble);
        Assert.Equal(BerryColor.Berry3, rings[2].Color); // right-click uses Berry3
        Assert.All(rings, r => Assert.InRange(r.Scale, 0.3, 1.0));
        Assert.All(stars, st => Assert.InRange(st.Scale, 0.4, 1.0));
        Assert.All(glyphs, g => Assert.InRange(g.Center.Y, 440, 495)); // rises upward (y-down)

        // Past max duration (0.9 s), everything clears cleanly.
        timeline.Step(now + 1.0, 0.7);
        Assert.False(timeline.HasActive);
    }

    [Fact]
    public void Typed_effect_stays_quiet_when_hidden_or_faded()
    {
        var timeline = new EffectTimeline();
        timeline.Typed("hello", new Pt(100, 100), 72, cursorOpacity: 0.05, showCursor: true, now: 1.0);
        timeline.Typed("hello", new Pt(100, 100), 72, cursorOpacity: 1.0, showCursor: false, now: 1.0);
        Assert.Equal(0, timeline.GlyphCount);
    }

    [Fact]
    public void Multi_char_typed_effect_keeps_letters_ordered_and_separated()
    {
        var timeline = new EffectTimeline(new Random(7));
        timeline.Typed("Bluey", new Pt(400, 300), size: 72, cursorOpacity: 1, showCursor: true, now: 1.0);
        Assert.Equal(5, timeline.GlyphCount);

        var rings = new List<RingFrame>();
        var stars = new List<StarFrame>();
        var glyphs = new List<GlyphFrame>();
        timeline.Step(1.45, 0.45);
        timeline.Evaluate(1.45, rings, stars, glyphs, out _);

        Assert.Equal(new[] { "B", "l", "u", "e", "y" }, glyphs.Select(g => g.Text));
        for (var i = 1; i < glyphs.Count; i++)
        {
            var gap = glyphs[i].Center.X - glyphs[i - 1].Center.X;
            Assert.True(gap >= 11.0, $"glyphs[{i - 1}..{i}] too close / swapped: gap={gap}");
        }
    }

    [Fact]
    public void Label_bubble_replaces_previous_springs_and_flips_near_right_edge()
    {
        var timeline = new EffectTimeline();
        timeline.ShowBubble("First", showCursor: true, now: 0.0, life: 1.4);
        timeline.ShowBubble("Ctrl+T", showCursor: true, now: 0.1, life: 1.4);

        var rings = new List<RingFrame>();
        var stars = new List<StarFrame>();
        var glyphs = new List<GlyphFrame>();

        var peakScale = 0.0;
        var t = 0.1;
        for (var i = 0; i < 40; i++)
        {
            t += 1.0 / 60;
            timeline.Step(t, 1.0 / 60);
            timeline.Evaluate(t, rings, stars, glyphs, out var b);
            Assert.NotNull(b);
            Assert.Equal("Ctrl+T", b!.Value.Text);
            peakScale = Math.Max(peakScale, b.Value.Scale);
        }
        Assert.True(peakScale > 1.02, $"expected spring overshoot > 1.02, got {peakScale}");

        // Expiry at 0.1 + 1.4 = 1.5 s.
        timeline.Step(1.6, 0.1);
        Assert.False(timeline.HasBubble);

        // Edge flip check: near right edge, anchor flips to the left of the tip.
        var bounds = new Sz(1920, 1080);
        var normal = EffectTimeline.LabelBubbleOrigin(100, age: 0.3, new Pt(500, 400), 72, 1.0, bounds, 0.5);
        Assert.Equal(500 + 72 * 1.05, normal.X, 6);
        Assert.Equal(400 - 72 * 0.1 - 6, normal.Y, 6); // rises 6 pt by 0.3 s

        var flipped = EffectTimeline.LabelBubbleOrigin(100, age: 0.3, new Pt(1850, 400), 72, 1.0, bounds, 0.5);
        Assert.True(flipped.X < 1850, $"expected bubble to flip left near right edge, got {flipped.X}");
    }

    [Fact]
    public void Key_label_formatter_maps_mac_and_windows_tokens_cleanly()
    {
        Assert.Equal("Ctrl+T", KeyLabel.Format("cmd+t"));
        Assert.Equal("Ctrl+Shift+P", KeyLabel.Format("ctrl+shift+p"));
        Assert.Equal("Alt+F4", KeyLabel.Format("option+f4"));
        Assert.Equal("↩", KeyLabel.Format("return"));
        Assert.Equal("↑", KeyLabel.Format("up"));
        Assert.Equal("Esc", KeyLabel.Format("escape"));
    }
}
