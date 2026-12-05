using GooglyRealtime;
using Xunit;

namespace GooglyProtocol.Tests;

/// <summary>
/// Unit tests for M4 computer-control decisions, safety refusals, key parsing,
/// OCR/UIA reading-order math, and <c>ScreenSnapshot</c> formatting.
/// </summary>
public class ComputerControlTests
{
    [Fact]
    public void ActionGate_RefusesInPriorityOrderWithExactWording()
    {
        Assert.Equal(
            "The user has turned off computer control in the menu bar. You can still look and point.",
            ComputerControlLogic.CheckActionGate(false, nowSeconds: 1, stoppedUntilSeconds: 10, canControlForeground: false));

        Assert.Equal(
            "The user pressed stop. Don't do anything else until they ask again.",
            ComputerControlLogic.CheckActionGate(true, nowSeconds: 5.0, stoppedUntilSeconds: 11.0, canControlForeground: false));

        Assert.Equal(
            ComputerControlLogic.RefusalMessages.ElevatedWindow,
            ComputerControlLogic.CheckActionGate(true, nowSeconds: 12.0, stoppedUntilSeconds: 11.0, canControlForeground: false));

        Assert.Equal(
            "Custom admin message",
            ComputerControlLogic.CheckActionGate(true, nowSeconds: 12.0, stoppedUntilSeconds: 11.0, canControlForeground: false, "Custom admin message"));

        Assert.Null(ComputerControlLogic.CheckActionGate(true, nowSeconds: 12.0, stoppedUntilSeconds: 11.0, canControlForeground: true));
    }

    [Theory]
    [InlineData("cmd+shift+q", true)]
    [InlineData("command+shift+Q", true)]
    [InlineData("cmd+option+shift+q", true)]
    [InlineData("shift+alt+command+q", true)]
    [InlineData("ctrl+cmd+q", true)]
    [InlineData("cmd+option+escape", true)]
    [InlineData("cmd+option+esc", true)]
    [InlineData("win+l", true)]
    [InlineData("windows+L", true)]
    [InlineData("ctrl+alt+delete", true)]
    [InlineData("alt+ctrl+del", true)]
    [InlineData("alt+f4", true)]
    [InlineData("option+F4", true)]
    [InlineData("ctrl+shift+escape", true)]
    [InlineData("ctrl+shift+esc", true)]
    [InlineData("cmd+l", false)]      // browser address bar -> Ctrl+L, allowed
    [InlineData("cmd+t", false)]      // new tab -> Ctrl+T, allowed
    [InlineData("ctrl+shift+n", false)]
    [InlineData("return", false)]
    public void RefusedShortcuts_MatchMacAndWindowsSetsOrderIndependently(string combo, bool expectedRefused)
    {
        Assert.Equal(expectedRefused, ComputerControlLogic.IsRefusedShortcut(combo));
    }

    [Fact]
    public void TryParseKeyCombo_MapsCmdMetaSuperToCtrlAndRejectsUnknown()
    {
        Assert.True(ComputerControlLogic.TryParseKeyCombo("cmd+t", out var cmdT, out _));
        Assert.Equal("Ctrl+T", cmdT.DisplayLabel);
        Assert.Equal([(ushort)0x11], cmdT.ModifierVirtualKeys);
        Assert.Equal((ushort)'T', cmdT.PrimaryVirtualKey);

        Assert.True(ComputerControlLogic.TryParseKeyCombo("meta+shift+n", out var metaShiftN, out _));
        Assert.Equal("Ctrl+Shift+N", metaShiftN.DisplayLabel);
        Assert.Equal([(ushort)0x11, (ushort)0x10], metaShiftN.ModifierVirtualKeys);

        Assert.True(ComputerControlLogic.TryParseKeyCombo("super+c", out var superC, out _));
        Assert.Equal("Ctrl+C", superC.DisplayLabel);

        Assert.True(ComputerControlLogic.TryParseKeyCombo("down", out var down, out _));
        Assert.Equal("↓", down.DisplayLabel);
        Assert.True(down.IsExtendedKey);
        Assert.Equal((ushort)0x28, down.PrimaryVirtualKey);

        Assert.True(ComputerControlLogic.TryParseKeyCombo("return", out var ret, out _));
        Assert.Equal("↩", ret.DisplayLabel);
        Assert.Equal((ushort)0x0D, ret.PrimaryVirtualKey);

        Assert.False(ComputerControlLogic.TryParseKeyCombo("ctrl+nonexistent", out _, out var err));
        Assert.Equal("I don't know the key \"nonexistent\".", err);

        Assert.False(ComputerControlLogic.TryParseKeyCombo("ctrl+shift", out _, out var modOnlyErr));
        Assert.Equal("I don't know the key \"ctrl+shift\".", modOnlyErr);
    }

    [Fact]
    public void BuildTypingPlan_MatchesShortVsLongPacingAndHandlesNewlinesAndTabs()
    {
        var shortPlan = ComputerControlLogic.BuildTypingPlan("ab\r\nc\td");
        Assert.Equal(1, shortPlan.ChunkSize);
        Assert.Equal(22, shortPlan.PauseMs);
        Assert.Equal(
            [
                new ComputerControlLogic.TypingStep(ComputerControlLogic.TypingStepKind.Text, "a"),
                new ComputerControlLogic.TypingStep(ComputerControlLogic.TypingStepKind.Text, "b"),
                new ComputerControlLogic.TypingStep(ComputerControlLogic.TypingStepKind.Return, "\n"),
                new ComputerControlLogic.TypingStep(ComputerControlLogic.TypingStepKind.Text, "c"),
                new ComputerControlLogic.TypingStep(ComputerControlLogic.TypingStepKind.Tab, "\t"),
                new ComputerControlLogic.TypingStep(ComputerControlLogic.TypingStepKind.Text, "d"),
            ],
            shortPlan.Steps);

        var longText = new string('x', 161);
        var longPlan = ComputerControlLogic.BuildTypingPlan(longText);
        Assert.Equal(6, longPlan.ChunkSize);
        Assert.Equal(12, longPlan.PauseMs);
        Assert.Equal(27, longPlan.Steps.Count); // 26*6 + 1*5 = 161
        Assert.Equal(5, longPlan.Steps[^1].Text.Length);
    }

    [Fact]
    public void ComputeScroll_ClampsAmountAndProducesArrowAndDeltas()
    {
        var def = ComputerControlLogic.ComputeScroll("down", null);
        Assert.Equal((0, 360, "↓", 12, 16, "down"), (def.Dx, def.Dy, def.Arrow, def.Steps, def.StepDelayMs, def.DirectionName));

        var upMax = ComputerControlLogic.ComputeScroll("up", 99);
        Assert.Equal((0, -1200, "↑", 12, 16, "up"), (upMax.Dx, upMax.Dy, upMax.Arrow, upMax.Steps, upMax.StepDelayMs, upMax.DirectionName));

        var leftMin = ComputerControlLogic.ComputeScroll("left", 0);
        Assert.Equal((-120, 0, "←", 12, 16, "left"), (leftMin.Dx, leftMin.Dy, leftMin.Arrow, leftMin.Steps, leftMin.StepDelayMs, leftMin.DirectionName));

        var right = ComputerControlLogic.ComputeScroll("right", 2);
        Assert.Equal((240, 0, "→", 12, 16, "right"), (right.Dx, right.Dy, right.Arrow, right.Steps, right.StepDelayMs, right.DirectionName));
    }

    [Fact]
    public void MatchApp_And_UrlNormalizer_FollowUpstreamPrecedenceAndSafety()
    {
        var candidates = new List<ComputerControlLogic.AppCandidate>
        {
            new("Notepad++", @"C:\Apps\npp.exe", IsRunning: false),
            new("Notepad", "notepad.exe", IsRunning: false),
            new("Microsoft Edge", "msedge.exe", IsRunning: true, ProcessId: 42),
            new("Google Chrome Helper", "chrome_helper.exe", IsRunning: false),
            new("Google Chrome", "chrome.exe", IsRunning: false),
        };

        // Running apps match before installed apps in exact → prefix → contains order; exact beats prefix/contains.
        Assert.Equal("Microsoft Edge", ComputerControlLogic.MatchApp("Microsoft Edge", candidates)?.Name);
        Assert.Equal("Notepad", ComputerControlLogic.MatchApp("notepad.exe", candidates)?.Name);
        Assert.Equal("Google Chrome", ComputerControlLogic.MatchApp("google chrome", candidates)?.Name); // exact match wins over prefix
        Assert.Equal("Google Chrome Helper", ComputerControlLogic.MatchApp("google chrome h", candidates)?.Name); // prefix
        Assert.Equal("Google Chrome", ComputerControlLogic.MatchApp("chrome", candidates)?.Name); // contains finds Chrome (after helper prefix miss -> contains scans order? Helper also contains chrome)

        Assert.True(ComputerControlLogic.TryNormalizeWebUrl("excalidraw.com", out var excali, out var host1));
        Assert.Equal("https://excalidraw.com/", excali);
        Assert.Equal("excalidraw.com", host1);

        Assert.True(ComputerControlLogic.TryNormalizeWebUrl("http://localhost:8080/test", out var local, out var host2));
        Assert.Equal("localhost", host2);
        Assert.StartsWith("http://localhost:8080/", local);

        Assert.False(ComputerControlLogic.TryNormalizeWebUrl("javascript:alert(1)", out _, out _));
        Assert.False(ComputerControlLogic.TryNormalizeWebUrl("file:///C:/Windows/System32", out _, out _));
        Assert.False(ComputerControlLogic.TryNormalizeWebUrl("not a url", out _, out _));
    }

    [Fact]
    public void ToAbsoluteVirtualCoords_HandlesPrimaryAndNegativeSecondaryMonitors()
    {
        var (cx, cy) = ComputerControlLogic.ToAbsoluteVirtualCoords(960, 540, 0, 0, 1920, 1080);
        Assert.InRange(cx, 32700, 32850);
        Assert.InRange(cy, 32700, 32850);

        // Multi-monitor where left screen spans [-1920, 0) and primary starts at x = 0 (total width = 3840):
        var (px0, _) = ComputerControlLogic.ToAbsoluteVirtualCoords(0, 0, -1920, 0, 3840, 1080);
        Assert.InRange(px0, 32750, 32800);
    }

    [Fact]
    public void ScreenLayoutMath_OrdersSortsDedupesCapsAndFormatsControlLabels()
    {
        // Lines within 1 % Y tolerance sort left-to-right; outside 1 % sort top-to-bottom.
        var rawLines = new List<RawOcrLine>
        {
            new("RightTop", NormTop: 0.105, NormLeft: 0.7, new RectBox(700, 105, 80, 20), [new("RightTop", new RectBox(700, 105, 80, 20))]),
            new("LeftTop", NormTop: 0.100, NormLeft: 0.1, new RectBox(100, 100, 80, 20), [new("LeftTop", new RectBox(100, 100, 80, 20))]),
            new("Bottom", NormTop: 0.500, NormLeft: 0.05, new RectBox(50, 500, 60, 20), [new("Bottom", new RectBox(50, 500, 60, 20))]),
        };

        var ocrEntries = ScreenLayoutMath.BuildOcrEntries(rawLines);
        Assert.Equal(["LeftTop", "RightTop", "Bottom"], ocrEntries.Select(e => e.Line.Text).ToArray());
        Assert.Equal(["L1", "L2", "L3"], ocrEntries.Select(e => e.Line.Id).ToArray());
        Assert.Equal("W1", ocrEntries[0].Words[0].Id);

        // Dedupe & 140 cap + 6 pt vertical band sorting for UIA controls:
        var controls = ScreenLayoutMath.BuildControls(
            [
                new("button", "TinyIgnored", new RectBox(10, 10, 2, 2)),
                new("button", "Offscreen", new RectBox(2000, 10, 50, 20)),
                new("button", "DuplicateFirst", new RectBox(100, 52, 80, 30)),
                new("button", "DuplicateSecond", new RectBox(100, 52, 80, 30)),
                new("text field", "contains: hello", new RectBox(200, 50, 200, 24)),
                new("button", "TopFirst", new RectBox(20, 20, 60, 24)),
            ],
            new Sz(1920, 1080));

        Assert.Equal(3, controls.Count);
        Assert.Equal(("C1", "TopFirst"), (controls[0].Id, controls[0].Label));
        Assert.Equal(("C2", "DuplicateFirst"), (controls[1].Id, controls[1].Label));
        Assert.Equal(("C3", "contains: hello"), (controls[2].Id, controls[2].Label));

        // Password field value MUST never leak into label text!
        Assert.Equal("Password", ScreenLayoutMath.FormatControlLabel("text field", "Password", null, null, null, "s3cr3t", isPassword: true));
        Assert.Equal("Search, contains: bluey", ScreenLayoutMath.FormatControlLabel("search field", "Search", null, null, null, "bluey", isPassword: false));

        Assert.Equal((1100, 619), ScreenLayoutMath.FitMaxEdge(1920, 1080));
        Assert.Equal((800, 600), ScreenLayoutMath.FitMaxEdge(800, 600));
    }

    [Fact]
    public void ScreenSnapshot_TargetListAndFindNear_MatchUpstreamFormat()
    {
        var snap = new ScreenSnapshot(
            new Sz(1000, 1000),
            "Google Chrome",
            [new ScreenControl("C1", "button", "Search", new RectBox(450, 90, 100, 20))],
            [
                new OcrLineEntry(
                    new ScreenTarget("L1", "Hello world", new RectBox(100, 200, 200, 40)),
                    [
                        new ScreenTarget("W1", "Hello", new RectBox(100, 200, 90, 40)),
                        new ScreenTarget("W2", "world", new RectBox(200, 200, 100, 40)),
                    ]),
            ]);

        Assert.Equal("C1", snap.Find("c1")?.Id);
        Assert.Equal("W2", snap.Find("w2")?.Id);
        // Word inside line has smaller area than the full line -> FindNear picks W1!
        Assert.Equal("W1", snap.FindNear(new Pt(140, 220))?.Id);
        // Spot within 60 pt edge distance picks Search button C1.
        Assert.Equal("C1", snap.FindNear(new Pt(500, 130))?.Id);
        // Far away spot returns null.
        Assert.Null(snap.FindNear(new Pt(900, 900)));

        var text = snap.FormatLookResult("Clicked \"Search\".", new Pt(140, 220));
        Assert.StartsWith("Clicked \"Search\".\nHere's the screen now (ids have changed):\nFrontmost app: Google Chrome\nControls (click these by id):", text);
        Assert.Contains("C1 button @500,100 \"Search\"", text);
        Assert.Contains("L1 @200,220 \"Hello world\" | W1=Hello W2=world", text);
        Assert.Contains("The user's mouse pointer is at @140,220, on W1 \"Hello\". When they say \"this\", \"that\" or \"here\", they mean what's at their mouse pointer.", text);
    }

    [Fact]
    public void MatchApp_ResolvesAliasesStemsAndWindowHandles()
    {
        var candidates = new List<ComputerControlLogic.AppCandidate>
        {
            new("Work Browser", @"C:\Program Files\Google\Chrome\Application\chrome.exe", IsRunning: false),
            new("Visual Studio Code", @"C:\Users\User\AppData\Local\Programs\Microsoft VS Code\Code.exe", IsRunning: true, ProcessId: 101, WindowHandle: 999),
            new("Settings", "ms-settings:", IsRunning: false),
            new("File Explorer", "explorer.exe", IsRunning: false),
        };

        var vs = ComputerControlLogic.MatchApp("vs code", candidates);
        Assert.NotNull(vs);
        Assert.Equal("Visual Studio Code", vs!.Value.Name);
        Assert.Equal(999, vs.Value.WindowHandle);

        Assert.Equal("Work Browser", ComputerControlLogic.MatchApp("chrome", candidates)?.Name);
        Assert.Equal("Settings", ComputerControlLogic.MatchApp("settings", candidates)?.Name);
        Assert.Equal("File Explorer", ComputerControlLogic.MatchApp("files", candidates)?.Name);
    }
}
