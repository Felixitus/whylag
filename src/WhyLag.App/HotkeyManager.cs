using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace WhyLag.App;

/// <summary>Global hotkey via RegisterHotKey on a message-only window.</summary>
internal sealed class HotkeyManager : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 0x574C; // "WL"
    private const uint ModNoRepeat = 0x4000;

    private readonly HwndSource _source;
    private bool _registered;

    public HotkeyManager()
    {
        _source = new HwndSource(new HwndSourceParameters("WhyLagHotkey") { ParentWindow = new IntPtr(-3) }); // HWND_MESSAGE
        _source.AddHook(WndProc);
    }

    public event Action? Pressed;

    /// <summary>Registers e.g. "Ctrl+Alt+L". Returns an error message, or null on success.</summary>
    public string? Register(string gesture)
    {
        Unregister();
        if (!TryParse(gesture, out var modifiers, out var key)) return Core.Localization.Loc.T("set.err.hotkey");
        _registered = RegisterHotKey(_source.Handle, HotkeyId, modifiers | ModNoRepeat, (uint)KeyInterop.VirtualKeyFromKey(key));
        return _registered ? null : Core.Localization.Loc.T("err.hotkey.busy", gesture);
    }

    internal static bool TryParse(string gesture, out uint modifiers, out Key key) => HotkeyGesture.TryParse(gesture, out modifiers, out key);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            Pressed?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void Unregister()
    {
        if (_registered) UnregisterHotKey(_source.Handle, HotkeyId);
        _registered = false;
    }

    public void Dispose()
    {
        Unregister();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
