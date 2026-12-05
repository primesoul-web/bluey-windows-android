using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using GooglyRealtime;

namespace GooglyWindows;

/// <summary>
/// Reads clickable UIA controls and focused password-field state of the foreground Windows app.
/// Port of <c>Mac/ControlsReader.swift</c>.
/// </summary>
internal static class ControlsReader
{
    public readonly record struct ReadResult(
        string? AppName,
        IReadOnlyList<ScreenControl> Controls,
        bool BlockedByAdmin,
        IntPtr TargetHwnd = default);
    public readonly record struct FocusedFieldInfo(RectBox? FrameDip, bool Secure);

    private const int MaxVisited = 5000;
    private const int MaxChildrenPerElement = 400;
    private static readonly bool CurrentProcessElevated =
        NativeMethods.IsProcessElevated(Environment.ProcessId) == true;

    /// <summary>Resolves the active desktop app window, falling back to topmost visible app window when foreground is empty, Bluey, Desktop, or Taskbar.</summary>
    public static (IntPtr Hwnd, int Pid) ResolveActiveWindow()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (!NativeMethods.IsSystemShellOrSelfWindow(fg))
        {
            _ = NativeMethods.GetWindowThreadProcessId(fg, out var pid);
            if (pid > 0 && pid != Environment.ProcessId)
                return (fg, pid);
        }

        var top = NativeMethods.EnumerateVisibleAppWindows(includeMinimized: false).FirstOrDefault();
        return top.Hwnd != IntPtr.Zero ? (top.Hwnd, top.ProcessId) : (IntPtr.Zero, 0);
    }

    public static bool IsForegroundBlockedByAdmin()
    {
        var (_, pid) = ResolveActiveWindow();
        if (pid <= 0 || pid == Environment.ProcessId) return false;
        return !CurrentProcessElevated && NativeMethods.IsProcessElevated(pid) == true;
    }

    public static ReadResult Read(
        Sz screenDip,
        double scaleX,
        double scaleY,
        int limit = ScreenLayoutMath.MaxControls,
        int budgetMs = 450)
    {
        var (fg, pid) = ResolveActiveWindow();
        if (fg == IntPtr.Zero || pid <= 0 || pid == Environment.ProcessId)
            return new ReadResult(null, Array.Empty<ScreenControl>(), false);

        var blockedByAdmin = !CurrentProcessElevated && NativeMethods.IsProcessElevated(pid) == true;
        var appName = ResolveAppName(fg, pid);
        if (blockedByAdmin)
            return new ReadResult(appName, Array.Empty<ScreenControl>(), true, fg);

        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(fg);
        }
        catch
        {
            return new ReadResult(appName, Array.Empty<ScreenControl>(), false, fg);
        }

        if (string.Equals(appName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            var title = SafeGet(() => root.Current.Name)?.Trim();
            if (!string.IsNullOrEmpty(title)) appName = title;
        }

        var sw = Stopwatch.StartNew();
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<AutomationElement>();
        queue.Enqueue(root);

        var visited = 0;
        var rawControls = new List<RawControlItem>();

        while (queue.Count > 0 && visited < MaxVisited && sw.ElapsedMilliseconds < budgetMs)
        {
            var el = queue.Dequeue();
            visited++;

            AutomationElement.AutomationElementInformation cur;
            try
            {
                cur = el.Current;
                if (cur.IsOffscreen) continue;
            }
            catch
            {
                continue;
            }

            var kind = MapControlKind(cur);
            if (kind is not null)
            {
                var rect = cur.BoundingRectangle;
                if (!rect.IsEmpty && rect.Width > 3 && rect.Height > 3)
                {
                    var rectDip = new RectBox(
                        rect.Left / scaleX,
                        rect.Top / scaleY,
                        rect.Width / scaleX,
                        rect.Height / scaleY);
                    var label = Describe(el, cur, kind);
                    rawControls.Add(new RawControlItem(kind, label, rectDip));
                }
            }

            // Menu bar items hold whole menus; don't walk into closed menus (parity with AXMenuBarItem skip).
            if (cur.ControlType == ControlType.MenuItem)
                continue;

            try
            {
                var child = walker.GetFirstChild(el);
                var count = 0;
                while (child is not null && count < MaxChildrenPerElement)
                {
                    count++;
                    queue.Enqueue(child);
                    child = walker.GetNextSibling(child);
                }
            }
            catch
            {
                // Transient UIA node removed mid-scan; skip its children safely.
            }
        }

        var controls = ScreenLayoutMath.BuildControls(rawControls, screenDip, limit);
        return new ReadResult(appName, controls, false, fg);
    }

    /// <summary>Attempts a cursor-free UIA scroll at physical point <paramref name="pxPt"/> and returns true only if scroll position visibly changed.</summary>
    public static bool TryScrollViaUia(int pxX, int pxY, int dx, int dy)
    {
        try
        {
            var el = AutomationElement.FromPoint(new Point(pxX, pxY));
            var walker = TreeWalker.ControlViewWalker;
            for (var depth = 0; depth < 8 && el is not null; depth++)
            {
                if (el.TryGetCurrentPattern(ScrollPattern.Pattern, out var spObj) && spObj is ScrollPattern sp)
                {
                    var cur = sp.Current;
                    if (dy != 0 && cur.VerticallyScrollable)
                    {
                        var before = cur.VerticalScrollPercent;
                        var amount = Math.Abs(dy) >= 600
                            ? (dy > 0 ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement)
                            : (dy > 0 ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement);
                        var repeats = Math.Clamp(Math.Abs(dy) >= 600 ? Math.Abs(dy) / 360 : Math.Max(1, Math.Abs(dy) / 120), 1, 5);
                        for (var r = 0; r < repeats; r++)
                            sp.ScrollVertical(amount);
                        var after = sp.Current.VerticalScrollPercent;
                        if (Math.Abs(after - before) > 0.05) return true;
                    }
                    if (dx != 0 && cur.HorizontallyScrollable)
                    {
                        var before = cur.HorizontalScrollPercent;
                        var amount = Math.Abs(dx) >= 600
                            ? (dx > 0 ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement)
                            : (dx > 0 ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement);
                        var repeats = Math.Clamp(Math.Abs(dx) >= 600 ? Math.Abs(dx) / 360 : Math.Max(1, Math.Abs(dx) / 120), 1, 5);
                        for (var r = 0; r < repeats; r++)
                            sp.ScrollHorizontal(amount);
                        var after = sp.Current.HorizontalScrollPercent;
                        if (Math.Abs(after - before) > 0.05) return true;
                    }
                }
                el = walker.GetParent(el);
            }
        }
        catch
        {
            // Fall back to atomic SendInput wheel on Chromium / custom surfaces.
        }
        return false;
    }

    public static FocusedFieldInfo FocusedField(double scaleX, double scaleY)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null) return new FocusedFieldInfo(null, false);

            var cur = focused.Current;
            var rect = cur.BoundingRectangle;
            RectBox? frameDip = (!rect.IsEmpty && rect.Width > 1 && rect.Height > 1)
                ? new RectBox(rect.Left / scaleX, rect.Top / scaleY, rect.Width / scaleX, rect.Height / scaleY)
                : null;

            var secure = cur.IsPassword ||
                (cur.ControlType == ControlType.Edit &&
                 (cur.ClassName?.Contains("PasswordBox", StringComparison.OrdinalIgnoreCase) ?? false));

            return new FocusedFieldInfo(frameDip, secure);
        }
        catch
        {
            return new FocusedFieldInfo(null, false);
        }
    }

    private static string? MapControlKind(AutomationElement.AutomationElementInformation cur)
    {
        var type = cur.ControlType;
        if (type == ControlType.Button) return "button";
        if (type == ControlType.SplitButton) return "menu button";
        if (type == ControlType.Menu) return "pop-up";
        if (type == ControlType.ComboBox) return "combo box";
        if (type == ControlType.CheckBox) return "checkbox";
        if (type == ControlType.RadioButton) return "option";
        if (type == ControlType.Hyperlink) return "link";
        if (type == ControlType.Slider) return "slider";
        if (type == ControlType.Spinner) return "stepper";
        if (type == ControlType.TabItem) return "tab";
        if (type == ControlType.MenuItem) return "menu";
        if (type == ControlType.TreeItem) return "disclosure";
        if (type == ControlType.Document) return "text area";
        if (type == ControlType.Edit)
        {
            var hint = $"{cur.AutomationId} {cur.Name}".ToLowerInvariant();
            if (hint.Contains("search", StringComparison.Ordinal))
                return "search field";
            if (!cur.BoundingRectangle.IsEmpty && cur.BoundingRectangle.Height > 56)
                return "text area";
            return "text field";
        }
        return null;
    }

    private static string Describe(
        AutomationElement el,
        AutomationElement.AutomationElementInformation cur,
        string kind)
    {
        string? value = null;
        if (!cur.IsPassword)
        {
            try
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
                    value = vp.Current.Value;
            }
            catch
            {
                // Ignore value-read failure on write-only or virtualized controls.
            }
        }

        return ScreenLayoutMath.FormatControlLabel(
            kind,
            cur.Name,
            cur.HelpText,
            cur.ItemStatus,
            cur.AcceleratorKey,
            value,
            isPassword: cur.IsPassword);
    }

    private static string ResolveAppName(IntPtr hwnd, int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            try
            {
                var desc = proc.MainModule?.FileVersionInfo.FileDescription?.Trim();
                if (!string.IsNullOrEmpty(desc))
                    return desc;
            }
            catch
            {
                // Protected / cross-bitness modules fall back cleanly to process name or window title.
            }

            if (!string.IsNullOrWhiteSpace(proc.ProcessName))
                return proc.ProcessName;
        }
        catch
        {
            // Process exited mid-read.
        }

        return "App";
    }

    private static T? SafeGet<T>(Func<T> getter) where T : class
    {
        try { return getter(); }
        catch { return null; }
    }
}
