using System;
using System.IO;
using System.Linq;
using GooglyProtocol;
using GooglyRealtime;
using Xunit;

namespace GooglyProtocol.Tests;

/// <summary>
/// Pins the M3.4 tray menu catalog, 7 global Ctrl+Alt hotkey definitions, meeting-notes
/// path, and HostSettings persistence for all tray-controlled fields.
/// </summary>
public class TrayCatalogTests : IDisposable
{
    private readonly string _settingsPath = Path.Combine(
        Path.GetTempPath(), $"googly-tray-settings-{Guid.NewGuid():N}.json");

    [Fact]
    public void HotKeys_CoverAllSevenActionsWithUniqueIdsAndVirtualKeys()
    {
        var actions = Enum.GetValues<HotKeyAction>();
        Assert.Equal(7, actions.Length);
        Assert.Equal(7, TrayCatalog.HotKeys.Count);

        Assert.Equal(7, TrayCatalog.HotKeys.Select(h => h.Id).Distinct().Count());
        Assert.Equal(7, TrayCatalog.HotKeys.Select(h => h.VirtualKey).Distinct().Count());

        Assert.Equal("Ctrl+Alt+Space", TrayCatalog.GestureFor(HotKeyAction.WakeSleep));
        Assert.Equal("Ctrl+Alt+P", TrayCatalog.GestureFor(HotKeyAction.PointHere));
        Assert.Equal("Ctrl+Alt+F", TrayCatalog.GestureFor(HotKeyAction.FollowMouse));
        Assert.Equal("Ctrl+Alt+D", TrayCatalog.GestureFor(HotKeyAction.StopPointing));
        Assert.Equal("Ctrl+Alt+T", TrayCatalog.GestureFor(HotKeyAction.TalkTest));
        Assert.Equal("Ctrl+Alt+H", TrayCatalog.GestureFor(HotKeyAction.ShowCursor));
        Assert.Equal("Ctrl+Alt+S", TrayCatalog.GestureFor(HotKeyAction.StopHim));
    }

    [Fact]
    public void Moods_MatchUpstreamTrayOrderAndExcludeTransientStates()
    {
        Assert.Equal(
            ["listening", "resting", "thinking", "happy"],
            TrayCatalog.Moods.Select(m => m.Value).ToArray());

        foreach (var option in TrayCatalog.Moods)
        {
            var mood = Enum.Parse<Mood>(option.Value);
            Assert.Equal(option.Label, mood.Title());
        }
    }

    [Fact]
    public void CursorSizes_PhonePositions_AndTrails_MatchUpstreamOptions()
    {
        Assert.Equal([48d, 72d, 96d, 120d], TrayCatalog.CursorSizes.Select(s => s.Value).ToArray());
        Assert.Equal(
            ["Small (48 pt)", "Medium (72 pt)", "Large (96 pt)", "Huge (120 pt)"],
            TrayCatalog.CursorSizes.Select(s => s.Label).ToArray());

        Assert.Equal([0.20, 0.50, 0.80], TrayCatalog.PhonePositions.Select(p => p.Value).ToArray());
        Assert.Equal(["Left", "Center", "Right"], TrayCatalog.PhonePositions.Select(p => p.Label).ToArray());

        Assert.Equal(["comet", "string", "none"], TrayCatalog.Trails.Select(t => t.Value).ToArray());
        Assert.Equal(["Comet", "String", "None"], TrayCatalog.Trails.Select(t => t.Label).ToArray());
    }

    [Fact]
    public void NotesDirectory_PointsToBlueyNotesUnderDocuments()
    {
        var docs = Path.Combine(Path.GetTempPath(), "FakeDocs");
        Assert.Equal(Path.Combine(docs, "Bluey Notes"), TrayCatalog.NotesDirectory(docs));
    }

    [Fact]
    public void HostSettings_M34TrayFields_HaveUpstreamDefaultsAndRoundTrip()
    {
        using (var defaults = HostSettings.CreateForTest(_settingsPath))
        {
            Assert.True(defaults.ComputerControl);
            Assert.True(defaults.FollowMouse);
            Assert.Equal("listening", defaults.Mood);
            Assert.Equal(72.0, defaults.CursorSize);
            Assert.Equal(0.5, defaults.PhonePosition);
            Assert.Equal("comet", defaults.Trail);
            Assert.False(defaults.Glow);
            Assert.True(defaults.ShowCursor);
            Assert.Equal("", defaults.Personality);
            Assert.Equal("gemini-3.8-live", defaults.RealtimeModel);
            Assert.Equal("gemini-3.5-flash-lite", defaults.ResearchModel);
        }

        using (var updated = HostSettings.CreateForTest(_settingsPath))
        {
            updated.ComputerControl = false;
            updated.FollowMouse = false;
            updated.Mood = "happy";
            updated.CursorSize = 120;
            updated.PhonePosition = 0.80;
            updated.Trail = "string";
            updated.Glow = true;
            updated.ShowCursor = false;
            updated.Personality = "Crisp helper";
            updated.RealtimeModel = "gemini-4-live";
            updated.ResearchModel = "gemini-4-hydrogen";
        }

        using (var reloaded = HostSettings.CreateForTest(_settingsPath))
        {
            Assert.False(reloaded.ComputerControl);
            Assert.False(reloaded.FollowMouse);
            Assert.Equal("happy", reloaded.Mood);
            Assert.Equal(120.0, reloaded.CursorSize);
            Assert.Equal(0.80, reloaded.PhonePosition);
            Assert.Equal("string", reloaded.Trail);
            Assert.True(reloaded.Glow);
            Assert.False(reloaded.ShowCursor);
            Assert.Equal("Crisp helper", reloaded.Personality);
            Assert.Equal("gemini-4-live", reloaded.RealtimeModel);
            Assert.Equal("gemini-4-hydrogen", reloaded.ResearchModel);
        }

        Assert.Contains("gemini-3.8-live", TrayCatalog.LiveModels);
        Assert.Contains("gemini-4-live", TrayCatalog.LiveModels);
        Assert.Contains("gemini-3.5-flash-lite", TrayCatalog.ResearchModels);
        Assert.Equal(TrayCatalog.ResearchModels.Count, TrayCatalog.ResearchModels.Distinct().Count());
    }

    public void Dispose()
    {
        try { File.Delete(_settingsPath); } catch { /* temp cleanup */ }
    }
}
