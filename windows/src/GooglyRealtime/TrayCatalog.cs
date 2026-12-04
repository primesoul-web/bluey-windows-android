namespace GooglyRealtime;

/// <summary>Identifier for each global Ctrl+Alt hotkey registered by the Windows host.</summary>
public enum HotKeyAction
{
    WakeSleep = 1,
    PointHere = 2,
    FollowMouse = 3,
    StopPointing = 4,
    TalkTest = 5,
    ShowCursor = 6,
    StopHim = 7,
}

/// <summary>Static specification for a global Ctrl+Alt hotkey.</summary>
public sealed record HotKeySpec(HotKeyAction Action, uint VirtualKey, string GestureText)
{
    public int Id => (int)Action;
}

/// <summary>Labeled selectable tray submenu option.</summary>
public sealed record TrayOption<T>(T Value, string Label);

/// <summary>Shared M3.4 tray menu catalogs, hotkey bindings, and folder paths matching upstream AppDelegate.</summary>
public static class TrayCatalog
{
    public const string NotesFolderName = "Bluey Notes";

    public static IReadOnlyList<HotKeySpec> HotKeys { get; } =
    [
        new(HotKeyAction.WakeSleep, 0x20, "Ctrl+Alt+Space"),
        new(HotKeyAction.PointHere, 0x50, "Ctrl+Alt+P"),
        new(HotKeyAction.FollowMouse, 0x46, "Ctrl+Alt+F"),
        new(HotKeyAction.StopPointing, 0x44, "Ctrl+Alt+D"),
        new(HotKeyAction.TalkTest, 0x54, "Ctrl+Alt+T"),
        new(HotKeyAction.ShowCursor, 0x48, "Ctrl+Alt+H"),
        new(HotKeyAction.StopHim, 0x53, "Ctrl+Alt+S"),
    ];

    public static IReadOnlyList<TrayOption<string>> Moods { get; } =
    [
        new("listening", "Listening"),
        new("resting", "Resting"),
        new("thinking", "Thinking"),
        new("happy", "Happy"),
    ];

    public static IReadOnlyList<TrayOption<double>> CursorSizes { get; } =
    [
        new(48, "Small (48 pt)"),
        new(72, "Medium (72 pt)"),
        new(96, "Large (96 pt)"),
        new(120, "Huge (120 pt)"),
    ];

    public static IReadOnlyList<TrayOption<double>> PhonePositions { get; } =
    [
        new(0.20, "Left"),
        new(0.50, "Center"),
        new(0.80, "Right"),
    ];

    public static IReadOnlyList<TrayOption<string>> Trails { get; } =
    [
        new("comet", "Comet"),
        new("string", "String"),
        new("none", "None"),
    ];

    public static IReadOnlyList<string> LiveModels { get; } =
    [
        "gemini-3.8-live",
        "gemini-3.8-live-extended-thinking",
        "gemini-4-live",
        "gemini-3.1-flash-live-preview",
        "gemini-2.5-flash-native-audio-preview-12-2025",
    ];

    public static IReadOnlyList<string> ResearchModels { get; } =
    [
        WebResearchClient.DefaultModel,
        "gemini-3.8-flash",
        "gemini-4-hydrogen",
        "gemini-3.5-flash-lite",
    ];

    public static string NotesDirectory(string documentsDirectory) =>
        Path.Combine(documentsDirectory, NotesFolderName);

    public static string GestureFor(HotKeyAction action)
    {
        foreach (var spec in HotKeys)
        {
            if (spec.Action == action)
                return spec.GestureText;
        }
        return "";
    }
}
