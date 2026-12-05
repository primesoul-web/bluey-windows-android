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

    public static async Task ClickAsync(
        NativeMethods.POINT pxPt,
        bool right,
        int count,
        CancellationToken ct)
    {
        MovePointer(pxPt);
        await Task.Delay(30, ct).ConfigureAwait(false);

        var downFlag = right ? NativeMethods.MOUSEEVENTF_RIGHTDOWN : NativeMethods.MOUSEEVENTF_LEFTDOWN;
        var upFlag = right ? NativeMethods.MOUSEEVENTF_RIGHTUP : NativeMethods.MOUSEEVENTF_LEFTUP;
        var clicks = Math.Max(1, count);

        for (var i = 1; i <= clicks; i++)
        {
            SendMouseFlags(pxPt, downFlag);
            await Task.Delay(35, ct).ConfigureAwait(false);
            SendMouseFlags(pxPt, upFlag);
            if (i < clicks)
                await Task.Delay(80, ct).ConfigureAwait(false);
        }
    }

    public static void DragBegin(NativeMethods.POINT pxPt)
    {
        MovePointer(pxPt);
        lock (DragGate) { _dragHeld = true; }
        SendMouseFlags(pxPt, NativeMethods.MOUSEEVENTF_LEFTDOWN);
    }

    public static void DragMove(NativeMethods.POINT pxPt)
    {
        MovePointer(pxPt);
    }

    public static void DragEnd(NativeMethods.POINT pxPt)
    {
        MovePointer(pxPt);
        SendMouseFlags(pxPt, NativeMethods.MOUSEEVENTF_LEFTUP);
        lock (DragGate) { _dragHeld = false; }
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
        CancellationToken ct)
    {
        MovePointer(pxPt);
        var wheelY = -scroll.Dy / Math.Max(1, scroll.Steps);
        var wheelX = scroll.Dx / Math.Max(1, scroll.Steps);

        for (var i = 0; i < scroll.Steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (wheelY != 0) SendWheel(pxPt, wheelY, horizontal: false);
            if (wheelX != 0) SendWheel(pxPt, wheelX, horizontal: true);
            await Task.Delay(scroll.StepDelayMs, ct).ConfigureAwait(false);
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

    public static Task<string> OpenAppAsync(string name) => Task.Run(() => OpenAppSync(name));

    private static string OpenAppSync(string name)
    {
        var candidates = CollectAppCandidates();
        var match = ComputerControlLogic.MatchApp(name, candidates);
        if (match is null)
            return $"I couldn't find an app called {name}.";

        var chosen = match.Value;
        if (chosen.IsRunning && chosen.ProcessId > 0)
        {
            try
            {
                using var proc = Process.GetProcessById(chosen.ProcessId);
                var hwnd = proc.MainWindowHandle;
                if (hwnd != IntPtr.Zero)
                {
                    NativeMethods.BringWindowForward(hwnd);
                    return $"Switched to {chosen.Name}.";
                }
            }
            catch
            {
                // Window closed between enumeration and activation; fall through to launch if target exists.
            }
        }

        try
        {
            if (chosen.LaunchTarget.StartsWith("appsfolder:", StringComparison.Ordinal))
            {
                var shellTarget = "shell:AppsFolder\\" + chosen.LaunchTarget["appsfolder:".Length..];
                Process.Start(new ProcessStartInfo("explorer.exe", shellTarget) { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo(chosen.LaunchTarget) { UseShellExecute = true });
            }
            return $"Opened {chosen.Name}.";
        }
        catch (Exception ex)
        {
            return $"I couldn't open {name}: {ex.Message}";
        }
    }

    public static (bool Ok, string Message, string? Host) OpenUrl(string rawUrl)
    {
        if (!ComputerControlLogic.TryNormalizeWebUrl(rawUrl, out var normalized, out var host))
            return (false, "That doesn't look like a web address.", null);

        try
        {
            Process.Start(new ProcessStartInfo(normalized) { UseShellExecute = true });
            return (true, $"Opened {host}.", host);
        }
        catch (Exception ex)
        {
            return (false, $"Couldn't open {host}: {ex.Message}", host);
        }
    }

    private static IReadOnlyList<ComputerControlLogic.AppCandidate> CollectAppCandidates()
    {
        var list = new List<ComputerControlLogic.AppCandidate>();

        // 1. Running windowed apps (except Bluey itself).
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == Environment.ProcessId || proc.MainWindowHandle == IntPtr.Zero) continue;
                var display = "";
                try { display = proc.MainModule?.FileVersionInfo.FileDescription?.Trim() ?? ""; }
                catch { /* protected module */ }
                if (string.IsNullOrEmpty(display))
                    display = proc.ProcessName;

                var target = proc.ProcessName;
                try { target = proc.MainModule?.FileName ?? proc.ProcessName; }
                catch { /* protected */ }

                list.Add(new ComputerControlLogic.AppCandidate(display, target, IsRunning: true, ProcessId: proc.Id));
            }
            catch
            {
                // Ignored transient process.
            }
            finally
            {
                proc.Dispose();
            }
        }

        // 2. Start Menu shortcuts (.lnk / .url).
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
        })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    if (!ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var appName = Path.GetFileNameWithoutExtension(file);
                    if (appName.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(new ComputerControlLogic.AppCandidate(appName, file));
                }
            }
            catch { /* partial folder permissions */ }
        }

        // 3. Windows shell:AppsFolder (captures Store/UWP apps like Calculator, Settings, Terminal, Paint).
        foreach (var item in EnumerateAppsFolderSta())
            list.Add(item);

        // 4. Registry App Paths & common install dirs.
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

    private static void MovePointer(NativeMethods.POINT pxPt)
    {
        _ = NativeMethods.SetCursorPos(pxPt.X, pxPt.Y);
        var (absX, absY) = ToAbs(pxPt);
        SendInputs([
            new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_MOUSE,
                u = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dx = absX,
                        dy = absY,
                        dwFlags = NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                    },
                },
            },
        ]);
    }

    private static void SendMouseFlags(NativeMethods.POINT pxPt, uint flags)
    {
        var (absX, absY) = ToAbs(pxPt);
        SendInputs([
            new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_MOUSE,
                u = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dx = absX,
                        dy = absY,
                        dwFlags = flags | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                    },
                },
            },
        ]);
    }

    private static void SendWheel(NativeMethods.POINT pxPt, int delta, bool horizontal)
    {
        var (absX, absY) = ToAbs(pxPt);
        SendInputs([
            new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_MOUSE,
                u = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dx = absX,
                        dy = absY,
                        mouseData = delta,
                        dwFlags = (horizontal ? NativeMethods.MOUSEEVENTF_HWHEEL : NativeMethods.MOUSEEVENTF_WHEEL)
                                  | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                    },
                },
            },
        ]);
    }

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
