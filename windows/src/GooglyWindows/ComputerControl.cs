using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using GooglyRealtime;
using Microsoft.Win32;

namespace GooglyWindows;

/// <summary>
/// Win32 mouse/keyboard injection and Windows app/URL launching for M4 actions.
/// Port of <c>Mac/ComputerControl.swift</c>.
/// </summary>
internal static class ComputerControl
{
    private static readonly object DragGate = new();
    private static bool _dragHeld;

    public static bool IsTrustedForForeground() => !ControlsReader.IsForegroundBlockedByAdmin();

    public static NativeMethods.POINT GetMousePositionPx() =>
        NativeMethods.GetCursorPos(out var pt) ? pt : default;

    public static void WarpToPx(NativeMethods.POINT pt) =>
        _ = NativeMethods.SetCursorPos(pt.X, pt.Y);

    public static async Task EnsureWindowAtPointForwardAsync(
        NativeMethods.POINT pxPt,
        IntPtr fallbackHwnd,
        CancellationToken ct)
    {
        var atPt = NativeMethods.WindowFromPoint(pxPt);
        var root = atPt != IntPtr.Zero ? NativeMethods.GetAncestor(atPt, NativeMethods.GA_ROOT) : IntPtr.Zero;
        if (NativeMethods.IsShellOrDesktopWindow(root))
            return; // Intentional click on taskbar / desktop — don't focus another app over it.

        if (root == IntPtr.Zero || NativeMethods.IsSystemShellOrSelfWindow(root))
            root = fallbackHwnd;

        if (root != IntPtr.Zero && root != NativeMethods.GetForegroundWindow() && !NativeMethods.IsSystemShellOrSelfWindow(root))
        {
            _ = NativeMethods.BringWindowForward(root);
            await Task.Delay(35, ct).ConfigureAwait(false);
        }
    }

    public static async Task EnsureKeyboardTargetForegroundAsync(IntPtr preferredHwnd, CancellationToken ct)
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (!NativeMethods.IsSystemShellOrSelfWindow(fg)) return;

        var target = preferredHwnd;
        if (target == IntPtr.Zero || !NativeMethods.IsWindowVisible(target) || NativeMethods.IsSystemShellOrSelfWindow(target))
            target = NativeMethods.EnumerateVisibleAppWindows(includeMinimized: false).FirstOrDefault().Hwnd;

        if (target != IntPtr.Zero)
        {
            _ = NativeMethods.BringWindowForward(target);
            await Task.Delay(45, ct).ConfigureAwait(false);
        }
    }

    public static async Task ClickAsync(
        NativeMethods.POINT pxPt,
        bool right,
        int count,
        IntPtr fallbackHwnd,
        CancellationToken ct)
    {
        await EnsureWindowAtPointForwardAsync(pxPt, fallbackHwnd, ct).ConfigureAwait(false);

        var downFlag = right ? NativeMethods.MOUSEEVENTF_RIGHTDOWN : NativeMethods.MOUSEEVENTF_LEFTDOWN;
        var upFlag = right ? NativeMethods.MOUSEEVENTF_RIGHTUP : NativeMethods.MOUSEEVENTF_LEFTUP;
        var clicks = Math.Max(1, count);

        for (var i = 1; i <= clicks; i++)
        {
            // Capture the user's real pointer right when injecting so hand motion stays undisturbed.
            var saved = GetMousePositionPx();
            try
            {
                SendMouseFlags(pxPt, downFlag);
                await Task.Delay(18, ct).ConfigureAwait(false);
                SendInputs([MouseAbsInput(pxPt, upFlag), MouseAbsInput(saved, 0)]);
                WarpToPx(saved);
            }
            catch
            {
                SendInputs([MouseAbsInput(pxPt, upFlag), MouseAbsInput(saved, 0)]);
                WarpToPx(saved);
                throw;
            }
            if (i < clicks)
                await Task.Delay(30, ct).ConfigureAwait(false);
        }
    }

    public static void DragBegin(NativeMethods.POINT pxPt)
    {
        lock (DragGate) { _dragHeld = true; }
        SendMouseFlags(pxPt, NativeMethods.MOUSEEVENTF_LEFTDOWN);
    }

    public static void DragMove(NativeMethods.POINT pxPt) =>
        SendMouseFlags(pxPt, 0);

    public static void DragEnd(NativeMethods.POINT pxPt, NativeMethods.POINT restorePx)
    {
        SendInputs([MouseAbsInput(pxPt, NativeMethods.MOUSEEVENTF_LEFTUP), MouseAbsInput(restorePx, 0)]);
        WarpToPx(restorePx);
        lock (DragGate) { _dragHeld = false; }
    }

    /// <summary>Executes a compact isolated hardware drag so the target app tracks drag start/drop while holding the OS cursor under ~0.2 s.</summary>
    public static async Task PerformDragAsync(
        NativeMethods.POINT fromPx,
        NativeMethods.POINT toPx,
        IntPtr fallbackHwnd,
        CancellationToken ct)
    {
        await EnsureWindowAtPointForwardAsync(fromPx, fallbackHwnd, ct).ConfigureAwait(false);
        var saved = GetMousePositionPx();
        try
        {
            DragBegin(fromPx);
            await Task.Delay(25, ct).ConfigureAwait(false);

            const int steps = 10;
            for (var i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                var t = i / (double)steps;
                var x = (int)Math.Round(fromPx.X + (toPx.X - fromPx.X) * t);
                var y = (int)Math.Round(fromPx.Y + (toPx.Y - fromPx.Y) * t);
                DragMove(new NativeMethods.POINT { X = x, Y = y });
                await Task.Delay(12, ct).ConfigureAwait(false);
            }

            await Task.Delay(20, ct).ConfigureAwait(false);
            DragEnd(toPx, saved);
        }
        finally
        {
            AbortDragIfNeeded();
            WarpToPx(saved);
        }
    }

    public static void AbortDragIfNeeded()
    {
        lock (DragGate)
        {
            if (!_dragHeld) return;
            _dragHeld = false;
        }
        var here = GetMousePositionPx();
        SendMouseFlags(here, NativeMethods.MOUSEEVENTF_LEFTUP);
    }

    public static async Task ScrollAsync(
        ComputerControlLogic.ScrollSpec scroll,
        NativeMethods.POINT pxPt,
        IntPtr fallbackHwnd,
        CancellationToken ct)
    {
        // Prefer 100% cursor-free UIA scrolling when the control visibly moves.
        if (ControlsReader.TryScrollViaUia(pxPt.X, pxPt.Y, scroll.Dx, scroll.Dy))
            return;

        await EnsureWindowAtPointForwardAsync(pxPt, fallbackHwnd, ct).ConfigureAwait(false);

        const int bursts = 4;
        var stepY = -scroll.Dy / bursts;
        var stepX = scroll.Dx / bursts;

        for (var i = 0; i < bursts; i++)
        {
            ct.ThrowIfCancellationRequested();
            // Atomic [MOVE(target)+WHEEL, MOVE(userNow)] per burst takes <0.1 ms so user's physical mouse is never pulled.
            var userNow = GetMousePositionPx();
            var list = new List<NativeMethods.INPUT>(3);
            if (stepY != 0)
                list.Add(MouseAbsInput(pxPt, NativeMethods.MOUSEEVENTF_WHEEL, stepY));
            if (stepX != 0)
                list.Add(MouseAbsInput(pxPt, NativeMethods.MOUSEEVENTF_HWHEEL, stepX));
            if (list.Count > 0)
            {
                list.Add(MouseAbsInput(userNow, 0));
                SendInputs(list.ToArray());
                WarpToPx(userNow);
            }
            if (i + 1 < bursts)
                await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    public static async Task TypeAsync(
        string text,
        Action<string> onChunk,
        CancellationToken ct)
    {
        var (_, pauseMs, steps) = ComputerControlLogic.BuildTypingPlan(text);
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            switch (step.Kind)
            {
                case ComputerControlLogic.TypingStepKind.Text:
                    SendUnicodeText(step.Text);
                    onChunk(step.Text);
                    break;
                case ComputerControlLogic.TypingStepKind.Return:
                    PressVirtualKey(0x0D, extended: false);
                    break;
                case ComputerControlLogic.TypingStepKind.Tab:
                    PressVirtualKey(0x09, extended: false);
                    break;
            }
            await Task.Delay(pauseMs, ct).ConfigureAwait(false);
        }
    }

    public static void PressKeyCombo(ComputerControlLogic.ParsedKeyCombo combo)
    {
        var inputs = new List<NativeMethods.INPUT>(combo.ModifierVirtualKeys.Count * 2 + 2);
        foreach (var modVk in combo.ModifierVirtualKeys)
            inputs.Add(KeyInput(modVk, extended: modVk == 0x5B, keyUp: false));

        inputs.Add(KeyInput(combo.PrimaryVirtualKey, extended: combo.IsExtendedKey, keyUp: false));
        inputs.Add(KeyInput(combo.PrimaryVirtualKey, extended: combo.IsExtendedKey, keyUp: true));

        for (var i = combo.ModifierVirtualKeys.Count - 1; i >= 0; i--)
        {
            var modVk = combo.ModifierVirtualKeys[i];
            inputs.Add(KeyInput(modVk, extended: modVk == 0x5B, keyUp: true));
        }

        SendInputs(inputs.ToArray());
    }

    public static Task<(string Message, IntPtr WindowHwnd)> OpenAppAsync(string name, CancellationToken ct = default) =>
        Task.Run(() => OpenAppSync(name, ct), ct);

    private static (string Message, IntPtr WindowHwnd) OpenAppSync(string name, CancellationToken ct)
    {
        var candidates = CollectAppCandidates();
        var match = ComputerControlLogic.MatchApp(name, candidates);
        if (match is null)
            return ($"I couldn't find an app called {name}.", IntPtr.Zero);

        var chosen = match.Value;
        var existingHwnd = (IntPtr)chosen.WindowHandle;
        if (existingHwnd == IntPtr.Zero && chosen.IsRunning && chosen.ProcessId > 0)
            existingHwnd = FindWindowForProcessOrName(chosen.ProcessId, chosen.Name);

        if (existingHwnd != IntPtr.Zero)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (NativeMethods.BringWindowForward(existingHwnd))
                    break;
                Thread.Sleep(60);
            }
            return ($"Switched to {chosen.Name}.", existingHwnd);
        }

        var beforeWindows = NativeMethods.EnumerateVisibleAppWindows(includeMinimized: false)
            .Select(w => w.Hwnd)
            .ToHashSet();

        try
        {
            Process? launched;
            if (chosen.LaunchTarget.StartsWith("appsfolder:", StringComparison.Ordinal))
            {
                var shellTarget = "shell:AppsFolder\\" + chosen.LaunchTarget["appsfolder:".Length..];
                launched = Process.Start(new ProcessStartInfo("explorer.exe", shellTarget) { UseShellExecute = true });
            }
            else
            {
                launched = Process.Start(new ProcessStartInfo(chosen.LaunchTarget) { UseShellExecute = true });
            }

            var targetHwnd = WaitAndBringLaunchedWindowForward(beforeWindows, launched?.Id ?? 0, chosen.Name, chosen.LaunchTarget, ct);
            launched?.Dispose();
            return ($"Opened {chosen.Name}.", targetHwnd);
        }
        catch (Exception ex)
        {
            return ($"I couldn't open {name}: {ex.Message}", IntPtr.Zero);
        }
    }

    public static async Task<(bool Ok, string Message, string? Host, IntPtr BrowserHwnd)> OpenUrlAsync(
        string rawUrl,
        CancellationToken ct)
    {
        if (!ComputerControlLogic.TryNormalizeWebUrl(rawUrl, out var normalized, out var host))
            return (false, "That doesn't look like a web address.", null, IntPtr.Zero);

        var beforeWindows = NativeMethods.EnumerateVisibleAppWindows(includeMinimized: false);
        var beforeHandles = beforeWindows.Select(w => w.Hwnd).ToHashSet();
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(normalized) { UseShellExecute = true });
            var browserHwnd = IntPtr.Zero;
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
                var nowWindows = NativeMethods.EnumerateVisibleAppWindows(includeMinimized: false);
                var fresh = nowWindows.FirstOrDefault(w => !beforeHandles.Contains(w.Hwnd));
                if (fresh.Hwnd != IntPtr.Zero)
                {
                    browserHwnd = fresh.Hwnd;
                    break;
                }
                var browser = nowWindows.FirstOrDefault(w => IsBrowserProcessName(w.ProcessName));
                if (browser.Hwnd != IntPtr.Zero)
                {
                    browserHwnd = browser.Hwnd;
                    if (NativeMethods.GetForegroundWindow() == browserHwnd)
                        break;
                }
            }
            if (browserHwnd != IntPtr.Zero)
                _ = NativeMethods.BringWindowForward(browserHwnd);
            return (true, $"Opened {host}.", host, browserHwnd);
        }
        catch (Exception ex)
        {
            return (false, $"Couldn't open {host}: {ex.Message}", host, IntPtr.Zero);
        }
    }

    private static bool IsBrowserProcessName(string pname) =>
        pname.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
        pname.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
        pname.Equals("firefox", StringComparison.OrdinalIgnoreCase) ||
        pname.Equals("brave", StringComparison.OrdinalIgnoreCase) ||
        pname.Equals("opera", StringComparison.OrdinalIgnoreCase) ||
        pname.Equals("vivaldi", StringComparison.OrdinalIgnoreCase);

    private static IntPtr FindWindowForProcessOrName(int pid, string appName)
    {
        var visible = NativeMethods.EnumerateVisibleAppWindows(includeMinimized: true);
        var byPid = visible.FirstOrDefault(w => w.ProcessId == pid);
        if (byPid.Hwnd != IntPtr.Zero) return byPid.Hwnd;

        var query = ComputerControlLogic.NormalizeAppQuery(appName);
        if (string.IsNullOrEmpty(query)) return IntPtr.Zero;
        return visible.FirstOrDefault(w =>
            w.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            w.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase)).Hwnd;
    }

    private static IntPtr WaitAndBringLaunchedWindowForward(
        HashSet<IntPtr> beforeWindows,
        int launchedPid,
        string appName,
        string launchTarget,
        CancellationToken ct)
    {
        var stem = Path.GetFileNameWithoutExtension(launchTarget);
        var normalizedName = ComputerControlLogic.NormalizeAppQuery(appName);
        for (var i = 0; i < 16 && !ct.IsCancellationRequested; i++)
        {
            Thread.Sleep(125);
            var current = NativeMethods.EnumerateVisibleAppWindows(includeMinimized: true);
            // 1. Prefer any newly created visible window
            var fresh = current.FirstOrDefault(w => !beforeWindows.Contains(w.Hwnd));
            if (fresh.Hwnd != IntPtr.Zero)
            {
                _ = NativeMethods.BringWindowForward(fresh.Hwnd);
                return fresh.Hwnd;
            }
            // 2. Otherwise match single-instance apps (e.g. Chrome/Edge/Code delegating IPC to existing process)
            var matched = current.FirstOrDefault(w =>
                (launchedPid > 0 && w.ProcessId == launchedPid) ||
                (!string.IsNullOrEmpty(stem) && w.ProcessName.Contains(stem, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(normalizedName) && (w.Title.Contains(normalizedName, StringComparison.OrdinalIgnoreCase) ||
                                                          w.ProcessName.Contains(normalizedName, StringComparison.OrdinalIgnoreCase))));
            if (matched.Hwnd != IntPtr.Zero && NativeMethods.GetForegroundWindow() == matched.Hwnd)
                return matched.Hwnd;
            if (i >= 4 && matched.Hwnd != IntPtr.Zero)
            {
                _ = NativeMethods.BringWindowForward(matched.Hwnd);
                return matched.Hwnd;
            }
        }
        return IntPtr.Zero;
    }

    private static IReadOnlyList<ComputerControlLogic.AppCandidate> CollectAppCandidates()
    {
        var list = new List<ComputerControlLogic.AppCandidate>();

        // 1. Visible/minimized app windows via EnumWindows (handles multi-process Chrome/Electron accurately).
        foreach (var win in NativeMethods.EnumerateVisibleAppWindows(includeMinimized: true))
        {
            var display = win.Title;
            var target = win.ProcessName;
            try
            {
                using var proc = Process.GetProcessById(win.ProcessId);
                var desc = proc.MainModule?.FileVersionInfo.FileDescription?.Trim();
                if (!string.IsNullOrEmpty(desc))
                    display = desc;
                target = proc.MainModule?.FileName ?? win.ProcessName;
            }
            catch { /* protected module */ }

            if (string.IsNullOrWhiteSpace(display))
                display = win.ProcessName;

            list.Add(new ComputerControlLogic.AppCandidate(
                display,
                target,
                IsRunning: true,
                ProcessId: win.ProcessId,
                WindowHandle: win.Hwnd.ToInt64()));
        }

        // 2. Start Menu, Desktop & Taskbar Pinned shortcuts (.lnk / .url / .exe).
        var shortcutRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
        };
        foreach (var root in shortcutRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".url", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var appName = Path.GetFileNameWithoutExtension(file);
                    if (appName.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(new ComputerControlLogic.AppCandidate(appName, file));
                }
            }
            catch { /* partial folder permissions */ }
        }

        // 3. Per-user %LocalAppData%\Programs top 2 levels (VS Code, Cursor, Obsidian, Postman, etc.).
        var localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        if (Directory.Exists(localPrograms))
        {
            try
            {
                foreach (var appDir in Directory.EnumerateDirectories(localPrograms))
                {
                    foreach (var exe in Directory.EnumerateFiles(appDir, "*.exe", SearchOption.TopDirectoryOnly))
                    {
                        var appName = Path.GetFileNameWithoutExtension(exe);
                        if (appName.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
                            appName.Contains("update", StringComparison.OrdinalIgnoreCase))
                            continue;
                        list.Add(new ComputerControlLogic.AppCandidate(appName, exe));
                    }
                }
            }
            catch { /* ignore access errors */ }
        }

        // 4. Windows shell:AppsFolder (Store/UWP apps like Calculator, Settings, Terminal, Paint, WhatsApp, etc.).
        foreach (var item in EnumerateAppsFolderSta())
            list.Add(item);

        // 5. Registry App Paths + built-in Windows shell targets.
        foreach (var regRoot in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var key = regRoot.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (key is null) continue;
                foreach (var subName in key.GetSubKeyNames())
                {
                    using var sub = key.OpenSubKey(subName);
                    var path = (sub?.GetValue(null) as string)?.Trim(' ', '"');
                    if (string.IsNullOrEmpty(path)) continue;
                    list.Add(new ComputerControlLogic.AppCandidate(Path.GetFileNameWithoutExtension(subName), path));
                }
            }
            catch { /* registry read guarded */ }
        }

        list.Add(new ComputerControlLogic.AppCandidate("Settings", "ms-settings:"));
        list.Add(new ComputerControlLogic.AppCandidate("File Explorer", "explorer.exe"));
        return list;
    }

    private static List<ComputerControlLogic.AppCandidate> EnumerateAppsFolderSta()
    {
        var results = new List<ComputerControlLogic.AppCandidate>();
        var thread = new Thread(() =>
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is null) return;
                dynamic? shell = Activator.CreateInstance(shellType);
                if (shell is null) return;
                dynamic? folder = shell.NameSpace("shell:AppsFolder");
                if (folder is null) return;
                foreach (dynamic item in folder.Items())
                {
                    string itemName = item.Name ?? "";
                    string itemPath = item.Path ?? "";
                    if (string.IsNullOrWhiteSpace(itemName) || string.IsNullOrWhiteSpace(itemPath)) continue;
                    var launch = File.Exists(itemPath) ? itemPath : "appsfolder:" + itemPath;
                    results.Add(new ComputerControlLogic.AppCandidate(itemName, launch));
                }
            }
            catch
            {
                // Fall back to Start Menu + App Paths if Shell COM is unavailable.
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(1200);
        return results;
    }

    private static NativeMethods.INPUT MouseAbsInput(NativeMethods.POINT pxPt, uint flags, int data = 0)
    {
        var (absX, absY) = ToAbs(pxPt);
        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    mouseData = data,
                    // MOUSEEVENTF_MOVE must accompany MOUSEEVENTF_ABSOLUTE so Win32 applies dx/dy rather than current hardware pointer.
                    dwFlags = flags | NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                },
            },
        };
    }

    private static void SendMouseFlags(NativeMethods.POINT pxPt, uint flags) =>
        SendInputs([MouseAbsInput(pxPt, flags)]);

    private static void SendUnicodeText(string text)
    {
        var inputs = new NativeMethods.INPUT[text.Length * 2];
        for (var i = 0; i < text.Length; i++)
        {
            var codeUnit = (ushort)text[i];
            inputs[i * 2] = new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                u = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT { wScan = codeUnit, dwFlags = NativeMethods.KEYEVENTF_UNICODE },
                },
            };
            inputs[i * 2 + 1] = new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                u = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT { wScan = codeUnit, dwFlags = NativeMethods.KEYEVENTF_UNICODE | NativeMethods.KEYEVENTF_KEYUP },
                },
            };
        }
        SendInputs(inputs);
    }

    private static void PressVirtualKey(ushort vk, bool extended) =>
        SendInputs([KeyInput(vk, extended, keyUp: false), KeyInput(vk, extended, keyUp: true)]);

    private static NativeMethods.INPUT KeyInput(ushort vk, bool extended, bool keyUp)
    {
        var flags = 0u;
        if (extended) flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= NativeMethods.KEYEVENTF_KEYUP;
        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT { wVk = vk, dwFlags = flags },
            },
        };
    }

    private static (int AbsX, int AbsY) ToAbs(NativeMethods.POINT pxPt)
    {
        var vLeft = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        var vTop = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        var vW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        var vH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        return ComputerControlLogic.ToAbsoluteVirtualCoords(pxPt.X, pxPt.Y, vLeft, vTop, vW, vH);
    }

    private static void SendInputs(NativeMethods.INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        _ = NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }
}
