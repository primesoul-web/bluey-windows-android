using GooglyRealtime;
using Xunit;

namespace GooglyProtocol.Tests;

/// <summary>
/// M3.3 pure math & integration tests: FIFO pointing queue, minimum-hold and quiet
/// timers, captionDone reading-time hold integration, grid mapping, speech-cloud
/// placement ladder (above target → below cursor tail-up → above phone), and pop/fade
/// spring curves.
/// </summary>
public class PointingMathTests
{
    [Fact]
    public void Fifo_queue_pops_in_order_and_enforces_flight_plus_min_hold()
    {
        var c = new PointingChoreographer();
        var s1 = new Pt(200, 300);
        var s2 = new Pt(600, 400);
        var s3 = new Pt(1000, 500);
        var r1 = GridMath.SpotRect(s1);
        var r2 = GridMath.SpotRect(s2);
        var r3 = GridMath.SpotRect(s3);

        c.Enqueue(s1, r1);
        var step1 = c.Step(10.0, isHome: true);
        Assert.Equal(ChoreographKind.FlyTo, step1.Kind);
        Assert.Equal(s1, step1.Spot);
        Assert.Equal(0, c.PendingCount);

        c.Enqueue(s2, r2);
        c.Enqueue(s3, r3);
        Assert.Equal(2, c.PendingCount);

        // Within 0.9 + 1.0 = 1.9 s hold window: must wait before popping Spot 2.
        Assert.Equal(ChoreographKind.Wait, c.Step(11.85, isHome: false).Kind);
        Assert.Equal(2, c.PendingCount);

        // At 11.9 s, pops Spot 2 (FIFO).
        var step2 = c.Step(11.9, isHome: false);
        Assert.Equal(ChoreographKind.FlyTo, step2.Kind);
        Assert.Equal(s2, step2.Spot);
        Assert.Equal(1, c.PendingCount);

        // At 13.8 s, pops Spot 3.
        var step3 = c.Step(13.8, isHome: false);
        Assert.Equal(ChoreographKind.FlyTo, step3.Kind);
        Assert.Equal(s3, step3.Spot);
        Assert.Equal(0, c.PendingCount);
    }

    [Fact]
    public void CaptionDone_read_time_keeps_pointing_until_finished_then_goes_home()
    {
        var c = new PointingChoreographer();
        var spot = new Pt(400, 300);
        c.Enqueue(spot, GridMath.SpotRect(spot));
        Assert.Equal(ChoreographKind.FlyTo, c.Step(10.0, isHome: true).Kind); // holdUntil = 11.9

        // Model streams caption while pointing, requests stop_pointing, then captionDone arms readTime.
        c.SetSpeaking(true, 10.5);
        c.RequestHome();
        var readTime = CaptionGeometry.ReadTimeSeconds("Right there, top left button."); // 5 words → 5.8 s

        // Past the 1.9 s min-hold (t=12.5), cursor MUST stay on the spot while still speaking/reading.
        Assert.Equal(ChoreographKind.Wait, c.Step(12.5, isHome: false).Kind);

        // Read timer fires at 10.5 + readTime (= 16.3): Speaking flips false → stamps quietSince = 16.3.
        var doneAt = 10.5 + readTime;
        c.SetSpeaking(false, doneAt);
        // Must wait > 0.35 s after quiet before heading home.
        Assert.Equal(ChoreographKind.Wait, c.Step(doneAt + 0.3, isHome: false).Kind);
        Assert.Equal(ChoreographKind.GoHome, c.Step(doneAt + 0.4, isHome: false).Kind);
        Assert.Equal(ChoreographKind.Stop, c.Step(doneAt + 0.7, isHome: true).Kind);
    }

    [Fact]
    public void Idle_pointing_without_stop_pointing_returns_home_promptly()
    {
        var c = new PointingChoreographer();
        c.Enqueue(new Pt(300, 300), GridMath.SpotRect(new Pt(300, 300)));
        Assert.Equal(ChoreographKind.FlyTo, c.Step(0.0, isHome: true).Kind); // quietSince = 0.0, holdUntil = 1.9

        Assert.Equal(ChoreographKind.Wait, c.Step(1.85, isHome: false).Kind);
        Assert.Equal(ChoreographKind.Wait, c.Step(2.35, isHome: false).Kind);
        Assert.Equal(ChoreographKind.GoHome, c.Step(2.45, isHome: false).Kind);
    }

    [Fact]
    public void SetAwake_false_clears_queue_speaking_and_pending_home()
    {
        var c = new PointingChoreographer();
        c.SetAwake(true, 1.0);
        c.Enqueue(new Pt(200, 200), GridMath.SpotRect(new Pt(200, 200)));
        c.Step(1.0, isHome: true);
        c.Enqueue(new Pt(400, 400), GridMath.SpotRect(new Pt(400, 400)));
        c.SetSpeaking(true, 1.2);
        c.RequestHome();

        c.SetAwake(false, 2.0);
        Assert.Equal(0, c.PendingCount);
        Assert.False(c.Speaking);
        Assert.False(c.HomeRequested);
        Assert.Equal(ChoreographKind.Stop, c.Step(2.0, isHome: true).Kind);
    }

    [Fact]
    public void Grid_mapping_spot_parsing_and_snapshot_lookup_work()
    {
        var screen = new Sz(1920, 1080);
        Assert.Equal(new Pt(0, 1080), GridMath.GridPoint(-50, 1200, screen));
        Assert.Equal(new Pt(960, 270), GridMath.GridPoint(500, 250, screen));

        Assert.True(GridMath.TryParseSpotTarget("@350, 420", out var x, out var y));
        Assert.Equal(350, x, 6);
        Assert.Equal(420, y, 6);
        Assert.False(GridMath.TryParseSpotTarget("W12", out _, out _));

        var snap = new ScreenSnapshot(screen, [new ScreenTarget("W12", "Submit", new RectBox(100, 200, 80, 24))]);
        Assert.Equal("Submit", snap.Find("w12")?.Text);
        Assert.Null(snap.Find("C99"));
    }

    [Fact]
    public void Read_time_clamps_short_and_long_replies_like_the_original()
    {
        Assert.Equal(2.8 + 3, CaptionGeometry.ReadTimeSeconds("Hi."), 6); // 1 word clamps to 2.8 + 3
        Assert.Equal(1.2 + 20 * 0.32 + 3, CaptionGeometry.ReadTimeSeconds(string.Join(" ", Enumerable.Repeat("word", 20))), 6);
        Assert.Equal(12 + 3, CaptionGeometry.ReadTimeSeconds(string.Join(" ", Enumerable.Repeat("word", 60))), 6); // >33 words caps cleanly
    }

    [Fact]
    public void Speech_cloud_placement_ladder_chooses_above_then_below_then_phone()
    {
        var bounds = new Sz(1920, 1080);

        // 1. Pointing with plenty of space above the thing: tail points down above target.
        var midTarget = new RectBox(576, 594, 90, 22);
        var above = SpeechCloudLayout.Place(320, 90, bounds, pointing: true, new Pt(621, 619), 72, 0.5, midTarget, age: 0);
        Assert.False(above.TailUp);
        Assert.Equal(576 + 45 - 160.0, above.Origin.X, 6);
        Assert.Equal(594 - 10 - 18 - 90, above.Origin.Y, 6);

        // 2. Pointing near the top edge (not enough room above): flips below cursor with tail up!
        var topTarget = new RectBox(576, 40, 90, 22);
        var tipAtTop = new Pt(621, 65);
        var below = SpeechCloudLayout.Place(320, 90, bounds, pointing: true, tipAtTop, 72, 0.5, topTarget, age: 0);
        Assert.True(below.TailUp);
        Assert.Equal(tipAtTop.Y + 72 * 1.35 + 18, below.Origin.Y, 6);

        // 3. Not pointing (home): anchors over the phone bottom-center (or phonePosition), tail pointing down.
        var phone = SpeechCloudLayout.Place(320, 90, bounds, pointing: false, new Pt(960, 1050), 72, 0.5, targetRect: null, age: 0);
        Assert.False(phone.TailUp);
        Assert.Equal(960 - 160.0, phone.Origin.X, 6);
        Assert.Equal(1080 - 72 * 0.9 - 18 - 90, phone.Origin.Y, 6);

        // 4. Right-edge clamp keeps cloud inside 14 pt margin and bounds tail lean to ±1.4 * tail.
        var edgeTarget = new RectBox(1870, 500, 40, 20);
        var clamped = SpeechCloudLayout.Place(320, 90, bounds, pointing: true, new Pt(1890, 523), 72, 0.5, edgeTarget, age: 0);
        Assert.Equal(1920 - 320 - SpeechCloudLayout.Margin, clamped.Origin.X, 6);
        Assert.InRange(clamped.TipX - clamped.BaseX, -SpeechCloudLayout.TailLength * 1.4 - 1e-6, SpeechCloudLayout.TailLength * 1.4 + 1e-6);
    }

    [Fact]
    public void Speech_animator_pops_with_overshoot_and_fades_out_shrinking()
    {
        var anim = new SpeechBubbleAnimator();
        Assert.False(anim.IsActive);

        anim.Show(0.0);
        var peakScale = 0.0;
        var t = 0.0;
        for (var i = 0; i < 40; i++)
        {
            t += 1.0 / 60;
            var s = anim.Step(t, 1.0 / 60);
            Assert.True(s.Visible);
            if (t >= 0.12) Assert.Equal(1.0, s.Opacity, 6);
            peakScale = Math.Max(peakScale, s.Scale);
        }
        Assert.True(peakScale > 1.01, $"expected pop spring overshoot > 1.01, got {peakScale}");

        anim.Hide(t);
        var midHide = anim.Step(t + 0.11, 0.11);
        Assert.True(midHide.Visible);
        Assert.True(midHide.Opacity is > 0.05 and < 0.95);
        Assert.True(midHide.Scale < 1.0);

        var doneHide = anim.Step(t + 0.25, 0.14);
        Assert.False(doneHide.Visible);
        Assert.False(anim.IsActive);
    }
}
