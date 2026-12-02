using System.Windows.Input;

namespace WhyLag.App;

/// <summary>Reads and writes hotkeys such as "Ctrl+Alt+L" or "Ctrl+Shift+1".</summary>
internal static class HotkeyGesture
{
    public const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8;

    /// <summary>
    /// Parses a gesture with at least one modifier and exactly one key. A digit means the digit key: the key names of
    /// WPF would read "1" as the key with the number 1 (Cancel), which never fires as a hotkey.
    /// </summary>
    public static bool TryParse(string gesture, out uint modifiers, out Key key)
    {
        modifiers = 0;
        key = Key.None;
        foreach (var part in gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control" or "strg": modifiers |= ModControl; break;
                case "alt": modifiers |= ModAlt; break;
                case "shift": modifiers |= ModShift; break;
                case "win": modifiers |= ModWin; break;
                default:
                    if (key != Key.None) return false; // two keys
                    if (part.Length == 1 && char.IsAsciiDigit(part[0])) key = Key.D0 + (part[0] - '0');
                    else if (part.All(char.IsAsciiDigit) || !Enum.TryParse(part, ignoreCase: true, out key) || !Enum.IsDefined(key)) return false;
                    break;
            }
        }
        return key is not (Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
               && modifiers != 0;
    }

    /// <summary>The gesture for pressed keys, or null while only modifiers are held or no modifier is.</summary>
    public static string? Format(ModifierKeys modifiers, Key key)
    {
        if (key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            || modifiers == ModifierKeys.None) return null;
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key is >= Key.D0 and <= Key.D9 ? ((char)('0' + (key - Key.D0))).ToString() : key.ToString());
        return string.Join('+', parts);
    }
}
