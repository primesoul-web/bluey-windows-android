using GooglyRealtime;

namespace GooglyWindows;

/// <summary>
/// Global hotkeys via RegisterHotKey for the full M3.4 Ctrl+Alt set
/// (Space, P, F, D, T, H, S — PARITY.md D1–D2).
/// </summary>
public sealed class HotKeys : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly Dictionary<int, HotKeyAction> _byId = new();
    private bool _disposed;

    /// <summary>Raised when any registered global Ctrl+Alt hotkey is pressed.</summary>
    public event Action<HotKeyAction>? Pressed;

    public HotKeys(IntPtr hwnd)
    {
        _hwnd = hwnd;
        foreach (var spec in TrayCatalog.HotKeys)
        {
            _byId[spec.Id] = spec.Action;
            NativeMethods.RegisterHotKey(
                hwnd,
                spec.Id,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT,
                spec.VirtualKey);
        }
    }

    /// <summary>Feeds a WM_HOTKEY id (forwarded by the tray window); raises Pressed when it matches.</summary>
    public void Handle(int id)
    {
        if (_byId.TryGetValue(id, out var action))
            Pressed?.Invoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var id in _byId.Keys)
            NativeMethods.UnregisterHotKey(_hwnd, id);
    }
}
