using System.Globalization;

namespace GooglyRealtime;

/// <summary>
/// Pure, platform-neutral computer-control decisions for M4: refusal gates, Windows
/// virtual-key shortcut parsing (with D10 cmd→Ctrl mapping), dangerous shortcut blocking,
/// typing pacing chunks, scroll plans, URL normalization, app matching, and multi-monitor
/// absolute pointer math. Port of <c>Mac/ComputerControl.swift</c> + <c>RealtimeHost.swift</c>.
/// </summary>
public static class ComputerControlLogic
{
    public const double StopRefusalSeconds = 6.0;

    public static class RefusalMessages
    {
        public const string ControlDisabled =
            "The user has turned off computer control in the menu bar. You can still look and point.";

        public const string EmergencyStopped =
            "The user pressed stop. Don't do anything else until they ask again.";

        public const string PasswordField =
            "That's a password field. Ask the user to type it themselves.";

        public const string DangerousShortcut =
            "I won't press that one (it logs out, locks or force-quits). Ask the user to do it.";

        public const string ElevatedWindow =
            "I can't click or type in an administrator window unless Bluey is also run as administrator. You can still look and point, or ask the user to handle it.";

        public static string UnknownKey(string key) => $"I don't know the key \"{key}\".";
    }

    /// <summary>Evaluates action guardrails before executing any of the 7 control tools.</summary>
    public static string? CheckActionGate(
        bool computerControlEnabled,
        double nowSeconds,
        double stoppedUntilSeconds,
        bool canControlForeground = true,
        string? cannotControlMessage = null)
    {
        if (!computerControlEnabled)
            return RefusalMessages.ControlDisabled;
        if (nowSeconds < stoppedUntilSeconds)
            return RefusalMessages.EmergencyStopped;
        if (!canControlForeground)
            return string.IsNullOrWhiteSpace(cannotControlMessage)
                ? RefusalMessages.ElevatedWindow
                : cannotControlMessage;
        return null;
    }

    /// <summary>Exact D10/Mac refused shortcuts (canonicalized: modifier order-independent).</summary>
    private static readonly HashSet<string> RefusedCanonicalCombos = new(StringComparer.Ordinal)
    {
        // Mac set (PARITY.md §M4)
        "cmd+shift+q",
        "alt+cmd+shift+q",
        "cmd+ctrl+q",
        "alt+cmd+escape",
        // Windows equivalents (PARITY.md §M4)
        "win+l",
        "alt+ctrl+delete",
        "alt+f4",
        "ctrl+shift+escape",
    };

    /// <summary>True for shortcuts that log out, lock, close apps via Alt+F4, or open Task Manager / SAS.</summary>
    public static bool IsRefusedShortcut(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return false;
        var tokens = TokenizeCombo(combo);
        if (tokens.Count == 0) return false;

        var mods = new SortedSet<string>(StringComparer.Ordinal);
        string? primary = null;
        foreach (var raw in tokens)
        {
            switch (raw)
            {
                case "cmd" or "command" or "⌘" or "meta" or "super":
                    mods.Add("cmd");
                    break;
                case "ctrl" or "control" or "⌃":
                    mods.Add("ctrl");
                    break;
                case "option" or "opt" or "alt" or "⌥":
                    mods.Add("alt");
                    break;
                case "shift" or "⇧":
                    mods.Add("shift");
                    break;
                case "win" or "windows":
                    mods.Add("win");
                    break;
                default:
                    primary = raw switch
                    {
                        "esc" => "escape",
                        "del" or "forwarddelete" => "delete",
                        _ => raw,
                    };
                    break;
            }
        }

        if (primary is null) return false;
        var canonical = mods.Count == 0 ? primary : $"{string.Join('+', mods)}+{primary}";
        return RefusedCanonicalCombos.Contains(canonical);
    }

    /// <summary>Maps parsed Windows virtual-key chords ready for <c>SendInput</c>.</summary>
    public readonly record struct ParsedKeyCombo(
        IReadOnlyList<ushort> ModifierVirtualKeys,
        ushort PrimaryVirtualKey,
        bool IsExtendedKey,
        string DisplayLabel);

    /// <summary>Parses a key combo string such as <c>"cmd+t"</c>, <c>"ctrl+shift+n"</c>, or <c>"return"</c>.</summary>
    public static bool TryParseKeyCombo(string? combo, out ParsedKeyCombo parsed, out string error)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(combo))
        {
            error = RefusalMessages.UnknownKey("");
            return false;
        }

        var tokens = TokenizeCombo(combo);
        var modVks = new List<ushort>();
        var displayMods = new List<string>();
        ushort? keyVk = null;
        string? keyLabel = null;
        var isExtended = false;

        foreach (var token in tokens)
        {
            switch (token)
            {
                case "cmd" or "command" or "⌘" or "meta" or "super" or "ctrl" or "control" or "⌃":
                    if (!modVks.Contains(0x11))
                    {
                        modVks.Add(0x11); // VK_CONTROL
                        displayMods.Add("Ctrl");
                    }
                    break;
                case "shift" or "⇧":
                    if (!modVks.Contains(0x10))
                    {
                        modVks.Add(0x10); // VK_SHIFT
                        displayMods.Add("Shift");
                    }
                    break;
                case "option" or "opt" or "alt" or "⌥":
                    if (!modVks.Contains(0x12))
                    {
                        modVks.Add(0x12); // VK_MENU
                        displayMods.Add("Alt");
                    }
                    break;
                case "win" or "windows":
                    if (!modVks.Contains(0x5B))
                    {
                        modVks.Add(0x5B); // VK_LWIN
                        displayMods.Add("Win");
                    }
                    break;
                case "fn":
                    break;
                default:
                    if (!VirtualKeys.TryGetValue(token, out var entry))
                    {
                        error = RefusalMessages.UnknownKey(token);
                        return false;
                    }
                    keyVk = entry.Vk;
                    isExtended = entry.Extended;
                    keyLabel = entry.Label ?? token.ToUpperInvariant();
                    break;
            }
        }

        if (keyVk is null || keyLabel is null)
        {
            error = RefusalMessages.UnknownKey(combo.Trim());
            return false;
        }

        var label = displayMods.Count == 0 ? keyLabel : string.Join('+', displayMods) + "+" + keyLabel;
        parsed = new ParsedKeyCombo(modVks, keyVk.Value, isExtended, label);
        error = "";
        return true;
    }

    private static List<string> TokenizeCombo(string combo)
    {
        var clean = combo.Trim().ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
        if (clean == "+") return ["plus"];

        var result = new List<string>();
        var current = "";
        for (var i = 0; i < clean.Length; i++)
        {
            var ch = clean[i];
            if (ch == '+')
            {
                if (current.Length > 0)
                {
                    result.Add(current);
                    current = "";
                }
                else if (i == clean.Length - 1 || (i > 0 && clean[i - 1] == '+'))
                {
                    // Trailing/double '+' in e.g. "ctrl++" means the '+' key itself.
                    result.Add("plus");
                }
            }
            else
            {
                current += ch;
            }
        }
        if (current.Length > 0) result.Add(current);
        return result;
    }

    private static readonly Dictionary<string, (ushort Vk, bool Extended, string? Label)> VirtualKeys = BuildVirtualKeys();

    private static Dictionary<string, (ushort Vk, bool Extended, string? Label)> BuildVirtualKeys()
    {
        var map = new Dictionary<string, (ushort, bool, string?)>(StringComparer.Ordinal);
        for (var c = 'a'; c <= 'z'; c++)
            map[c.ToString()] = ((ushort)('A' + (c - 'a')), false, null);
        for (var c = '0'; c <= '9'; c++)
            map[c.ToString()] = ((ushort)c, false, null);
        for (var f = 1; f <= 12; f++)
            map[$"f{f}"] = ((ushort)(0x70 + (f - 1)), false, $"F{f}");

        map["return"] = (0x0D, false, "↩");
        map["enter"] = (0x0D, false, "↩");
        map["tab"] = (0x09, false, "⇥");
        map["space"] = (0x20, false, "Space");
        map["spacebar"] = (0x20, false, "Space");
        map["backspace"] = (0x08, false, "⌫");
        map["delete"] = (0x08, false, "⌫");
        map["forwarddelete"] = (0x2E, true, "⌦");
        map["del"] = (0x2E, true, "⌦");
        map["escape"] = (0x1B, false, "Esc");
        map["esc"] = (0x1B, false, "Esc");
        map["left"] = (0x25, true, "←");
        map["up"] = (0x26, true, "↑");
        map["right"] = (0x27, true, "→");
        map["down"] = (0x28, true, "↓");
        map["home"] = (0x24, true, "↖");
        map["end"] = (0x23, true, "↘");
        map["pageup"] = (0x21, true, "⇞");
        map["pgup"] = (0x21, true, "⇞");
        map["pagedown"] = (0x22, true, "⇟");
        map["pgdn"] = (0x22, true, "⇟");
        map["-"] = (0xBD, false, "-");
        map["minus"] = (0xBD, false, "-");
        map["="] = (0xBB, false, "=");
        map["equal"] = (0xBB, false, "=");
        map["plus"] = (0xBB, false, "+");
        map["["] = (0xDB, false, "[");
        map["]"] = (0xDD, false, "]");
        map[";"] = (0xBA, false, ";");
        map["'"] = (0xDE, false, "'");
        map[","] = (0xBC, false, ",");
        map["comma"] = (0xBC, false, ",");
        map["."] = (0xBE, false, ".");
        map["period"] = (0xBE, false, ".");
        map["/"] = (0xBF, false, "/");
        map["slash"] = (0xBF, false, "/");
        map["\\"] = (0xDC, false, "\\");
        map["`"] = (0xC0, false, "`");
        return map;
    }

    public enum TypingStepKind { Text, Return, Tab }
    public readonly record struct TypingStep(TypingStepKind Kind, string Text);

    /// <summary>Splits text into exact pacing chunks (1 char/22 ms up to 160 chars, 6 chars/12 ms over 160).</summary>
    public static (int ChunkSize, int PauseMs, IReadOnlyList<TypingStep> Steps) BuildTypingPlan(string text)
    {
        if (string.IsNullOrEmpty(text))
            return (1, 22, Array.Empty<TypingStep>());

        var chunkSize = text.Length > 160 ? 6 : 1;
        var pauseMs = text.Length > 160 ? 12 : 22;
        var steps = new List<TypingStep>();
        var buffer = new char[chunkSize];
        var buffered = 0;

        void Flush()
        {
            if (buffered > 0)
            {
                steps.Add(new TypingStep(TypingStepKind.Text, new string(buffer, 0, buffered)));
                buffered = 0;
            }
        }

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r' || ch == '\n')
            {
                Flush();
                steps.Add(new TypingStep(TypingStepKind.Return, "\n"));
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++; // Treat CRLF as one Return keypress.
                continue;
            }
            if (ch == '\t')
            {
                Flush();
                steps.Add(new TypingStep(TypingStepKind.Tab, "\t"));
                continue;
            }

            buffer[buffered++] = ch;
            if (buffered >= chunkSize)
                Flush();
        }

        Flush();
        return (chunkSize, pauseMs, steps);
    }

    public readonly record struct ScrollSpec(int Dx, int Dy, string Arrow, int Steps, int StepDelayMs, string DirectionName);

    /// <summary>Computes scroll delta (1..10 × 120 px over 12 × 16 ms steps) matching upstream phrasing.</summary>
    public static ScrollSpec ComputeScroll(string? direction, double? amount)
    {
        var dir = (direction ?? "down").Trim().ToLowerInvariant();
        var clamped = Math.Clamp(amount ?? 3.0, 1.0, 10.0);
        var pixels = (int)(clamped * 120.0);
        return dir switch
        {
            "up" => new ScrollSpec(0, -pixels, "↑", 12, 16, "up"),
            "left" => new ScrollSpec(-pixels, 0, "←", 12, 16, "left"),
            "right" => new ScrollSpec(pixels, 0, "→", 12, 16, "right"),
            _ => new ScrollSpec(0, pixels, "↓", 12, 16, "down"),
        };
    }

    public readonly record struct AppCandidate(
        string Name,
        string LaunchTarget,
        bool IsRunning = false,
        int ProcessId = 0,
        long WindowHandle = 0);

    private static readonly IReadOnlyDictionary<string, string[]> AppAliases =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["chrome"] = ["google chrome", "chrome"],
            ["edge"] = ["microsoft edge", "msedge"],
            ["ms edge"] = ["microsoft edge", "msedge"],
            ["vs code"] = ["visual studio code", "vscode", "code"],
            ["vscode"] = ["visual studio code", "vscode", "code"],
            ["code"] = ["visual studio code", "code"],
            ["file explorer"] = ["explorer", "file explorer", "windows explorer"],
            ["files"] = ["file explorer", "explorer"],
            ["explorer"] = ["file explorer", "explorer", "windows explorer"],
            ["terminal"] = ["windows terminal", "terminal", "wt"],
            ["wt"] = ["windows terminal", "wt"],
            ["cmd"] = ["command prompt", "cmd"],
            ["command prompt"] = ["command prompt", "cmd"],
            ["powershell"] = ["windows powershell", "powershell", "pwsh"],
            ["calc"] = ["calculator", "calc"],
            ["paint"] = ["paint", "mspaint"],
            ["settings"] = ["settings", "ms-settings"],
            ["word"] = ["microsoft word", "winword"],
            ["excel"] = ["microsoft excel", "excel"],
            ["powerpoint"] = ["microsoft powerpoint", "powerpnt"],
        };

    /// <summary>Matches running windows/installed apps in exact → prefix → executable stem → contains priority.</summary>
    public static AppCandidate? MatchApp(string? wantedRaw, IReadOnlyList<AppCandidate> candidates)
    {
        var baseQuery = NormalizeAppQuery(wantedRaw);
        if (string.IsNullOrEmpty(baseQuery) || candidates.Count == 0) return null;

        var queries = new List<string> { baseQuery };
        if (AppAliases.TryGetValue(baseQuery, out var extra))
        {
            foreach (var alias in extra)
            {
                if (!queries.Contains(alias, StringComparer.Ordinal))
                    queries.Add(alias);
            }
        }

        var running = candidates.Where(c => c.IsRunning).ToArray();
        var installed = candidates.Where(c => !c.IsRunning).ToArray();

        static string TargetStem(AppCandidate c)
        {
            var raw = c.LaunchTarget;
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("appsfolder:", StringComparison.OrdinalIgnoreCase))
                return "";
            var colon = raw.LastIndexOf(':');
            if (colon > 1 && raw.EndsWith(":", StringComparison.Ordinal))
                return raw.TrimEnd(':').ToLowerInvariant();
            var slash = Math.Max(raw.LastIndexOf('\\'), raw.LastIndexOf('/'));
            var file = slash >= 0 ? raw[(slash + 1)..] : raw;
            return NormalizeAppQuery(file);
        }

        static AppCandidate? SearchPoolForQuery(IReadOnlyList<AppCandidate> pool, string q)
        {
            // Skip background updater/helper helpers if non-exact when exact/cleaner app exists.
            foreach (var c in pool)
                if (NormalizeAppQuery(c.Name).Equals(q, StringComparison.Ordinal))
                    return c;

            foreach (var c in pool)
            {
                var stem = TargetStem(c);
                if (!string.IsNullOrEmpty(stem) && stem.Equals(q, StringComparison.Ordinal))
                    return c;
            }

            AppCandidate? prefixBest = null;
            foreach (var c in pool)
            {
                if (NormalizeAppQuery(c.Name).StartsWith(q, StringComparison.Ordinal) &&
                    (prefixBest is null || c.Name.Length < prefixBest.Value.Name.Length))
                    prefixBest = c;
            }
            if (prefixBest is not null) return prefixBest;

            AppCandidate? containsBest = null;
            foreach (var c in pool)
            {
                if (NormalizeAppQuery(c.Name).Contains(q, StringComparison.Ordinal) &&
                    (containsBest is null || c.Name.Length < containsBest.Value.Name.Length))
                    containsBest = c;
            }
            if (containsBest is not null) return containsBest;

            AppCandidate? stemContains = null;
            foreach (var c in pool)
            {
                var stem = TargetStem(c);
                if (!string.IsNullOrEmpty(stem) && stem.Contains(q, StringComparison.Ordinal) &&
                    (stemContains is null || c.Name.Length < stemContains.Value.Name.Length))
                    stemContains = c;
            }
            return stemContains;
        }

        foreach (var pool in new[] { running, installed })
        {
            foreach (var q in queries)
            {
                if (SearchPoolForQuery(pool, q) is { } found)
                    return found;
            }
        }

        return null;
    }

    public static string NormalizeAppQuery(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var clean = name.Trim().ToLowerInvariant();
        foreach (var suffix in new[] { ".app", ".exe", ".lnk" })
        {
            if (clean.EndsWith(suffix, StringComparison.Ordinal))
                clean = clean[..^suffix.Length];
        }
        return clean.Trim();
    }

    /// <summary>Validates and normalizes URLs per <c>ComputerControl.openURL</c> (https prefix; http/https only).</summary>
    public static bool TryNormalizeWebUrl(string? raw, out string normalizedUrl, out string host)
    {
        normalizedUrl = "";
        host = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var address = raw.Trim();
        if (!address.Contains("://", StringComparison.Ordinal))
            address = "https://" + address;

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(uri.Host)) return false;

        normalizedUrl = uri.AbsoluteUri;
        host = uri.Host;
        return true;
    }

    /// <summary>Maps physical screen pixels into Win32 <c>SendInput</c> absolute virtual-desktop coordinates [0, 65535].</summary>
    public static (int AbsX, int AbsY) ToAbsoluteVirtualCoords(
        int pxX, int pxY, int virtualLeft, int virtualTop, int virtualWidth, int virtualHeight)
    {
        var w = Math.Max(1, virtualWidth);
        var h = Math.Max(1, virtualHeight);
        // Win32 maps [0, 65535] across [virtualLeft, virtualLeft + w) pixel centers cleanly via 65535.0 * (x - left + 0.5) / w.
        var nx = Math.Clamp((int)Math.Floor((pxX - virtualLeft + 0.5) * 65535.0 / w), 0, 65535);
        var ny = Math.Clamp((int)Math.Floor((pxY - virtualTop + 0.5) * 65535.0 / h), 0, 65535);
        return (nx, ny);
    }
}
