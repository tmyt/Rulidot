using System.Globalization;
using Avalonia.Input;

namespace Rulidot.Desktop.Avalonia;

/// <summary>
/// Maps Avalonia's physical keys (the key's place on the keyboard, whatever the layout: what the platform's scan code
/// or key code says) to Linux evdev key codes, which the compositor's keymap gives their meaning.
/// </summary>
internal static class KeyCodes
{
    /// <summary>The evdev code of a physical key, 0 when it has none.</summary>
    public static uint FromPhysicalKey(PhysicalKey key) => key switch
    {
        PhysicalKey.Escape => 1,
        PhysicalKey.Digit1 => 2, PhysicalKey.Digit2 => 3, PhysicalKey.Digit3 => 4, PhysicalKey.Digit4 => 5,
        PhysicalKey.Digit5 => 6, PhysicalKey.Digit6 => 7, PhysicalKey.Digit7 => 8, PhysicalKey.Digit8 => 9,
        PhysicalKey.Digit9 => 10, PhysicalKey.Digit0 => 11,
        PhysicalKey.Minus => 12, PhysicalKey.Equal => 13, PhysicalKey.Backspace => 14, PhysicalKey.Tab => 15,
        PhysicalKey.Q => 16, PhysicalKey.W => 17, PhysicalKey.E => 18, PhysicalKey.R => 19, PhysicalKey.T => 20,
        PhysicalKey.Y => 21, PhysicalKey.U => 22, PhysicalKey.I => 23, PhysicalKey.O => 24, PhysicalKey.P => 25,
        PhysicalKey.BracketLeft => 26, PhysicalKey.BracketRight => 27, PhysicalKey.Enter => 28, PhysicalKey.ControlLeft => 29,
        PhysicalKey.A => 30, PhysicalKey.S => 31, PhysicalKey.D => 32, PhysicalKey.F => 33, PhysicalKey.G => 34,
        PhysicalKey.H => 35, PhysicalKey.J => 36, PhysicalKey.K => 37, PhysicalKey.L => 38,
        PhysicalKey.Semicolon => 39, PhysicalKey.Quote => 40,
        PhysicalKey.Backquote => 41, // also Hankaku/Zenkaku on a Japanese keyboard
        PhysicalKey.ShiftLeft => 42, PhysicalKey.Backslash => 43,
        PhysicalKey.Z => 44, PhysicalKey.X => 45, PhysicalKey.C => 46, PhysicalKey.V => 47, PhysicalKey.B => 48,
        PhysicalKey.N => 49, PhysicalKey.M => 50, PhysicalKey.Comma => 51, PhysicalKey.Period => 52, PhysicalKey.Slash => 53,
        PhysicalKey.ShiftRight => 54, PhysicalKey.NumPadMultiply => 55, PhysicalKey.AltLeft => 56, PhysicalKey.Space => 57,
        PhysicalKey.CapsLock => 58,
        PhysicalKey.F1 => 59, PhysicalKey.F2 => 60, PhysicalKey.F3 => 61, PhysicalKey.F4 => 62, PhysicalKey.F5 => 63,
        PhysicalKey.F6 => 64, PhysicalKey.F7 => 65, PhysicalKey.F8 => 66, PhysicalKey.F9 => 67, PhysicalKey.F10 => 68,
        PhysicalKey.NumLock => 69, PhysicalKey.ScrollLock => 70,
        PhysicalKey.NumPad7 => 71, PhysicalKey.NumPad8 => 72, PhysicalKey.NumPad9 => 73, PhysicalKey.NumPadSubtract => 74,
        PhysicalKey.NumPad4 => 75, PhysicalKey.NumPad5 => 76, PhysicalKey.NumPad6 => 77, PhysicalKey.NumPadAdd => 78,
        PhysicalKey.NumPad1 => 79, PhysicalKey.NumPad2 => 80, PhysicalKey.NumPad3 => 81, PhysicalKey.NumPad0 => 82,
        PhysicalKey.NumPadDecimal => 83,
        PhysicalKey.Lang5 => 85, // Zenkaku/Hankaku
        PhysicalKey.IntlBackslash => 86, // the key between left Shift and Z (ISO)
        PhysicalKey.F11 => 87, PhysicalKey.F12 => 88,
        PhysicalKey.IntlRo => 89, // Ro (\ _)
        PhysicalKey.Lang3 => 90, PhysicalKey.Lang4 => 91, // Katakana, Hiragana
        PhysicalKey.Convert => 92, // Henkan
        PhysicalKey.KanaMode => 93, // Hiragana/Katakana
        PhysicalKey.NonConvert => 94, // Muhenkan
        PhysicalKey.NumPadEnter => 96, PhysicalKey.ControlRight => 97, PhysicalKey.NumPadDivide => 98,
        PhysicalKey.PrintScreen => 99, PhysicalKey.AltRight => 100,
        PhysicalKey.Home => 102, PhysicalKey.ArrowUp => 103, PhysicalKey.PageUp => 104, PhysicalKey.ArrowLeft => 105,
        PhysicalKey.ArrowRight => 106, PhysicalKey.End => 107, PhysicalKey.ArrowDown => 108, PhysicalKey.PageDown => 109,
        PhysicalKey.Insert => 110, PhysicalKey.Delete => 111,
        PhysicalKey.AudioVolumeMute => 113, PhysicalKey.AudioVolumeDown => 114, PhysicalKey.AudioVolumeUp => 115,
        PhysicalKey.Power => 116, PhysicalKey.NumPadEqual => 117, PhysicalKey.Pause => 119,
        PhysicalKey.NumPadComma => 121,
        // A Mac's JIS keyboard: Kana and Eisu, as Henkan and Muhenkan (what the keymap has for them)
        PhysicalKey.Lang1 => 92, PhysicalKey.Lang2 => 94,
        PhysicalKey.IntlYen => 124,
        PhysicalKey.MetaLeft => 125, PhysicalKey.MetaRight => 126, PhysicalKey.ContextMenu => 127,
        PhysicalKey.BrowserStop => 128, PhysicalKey.Again => 129, PhysicalKey.Props => 130, PhysicalKey.Undo => 131,
        PhysicalKey.Copy => 133, PhysicalKey.Open => 134, PhysicalKey.Paste => 135, PhysicalKey.Find => 136,
        PhysicalKey.Cut => 137, PhysicalKey.Help => 138, PhysicalKey.LaunchApp2 => 140, PhysicalKey.Sleep => 142,
        PhysicalKey.WakeUp => 143, PhysicalKey.LaunchApp1 => 144, PhysicalKey.LaunchMail => 155,
        PhysicalKey.BrowserFavorites => 156, PhysicalKey.BrowserBack => 158, PhysicalKey.BrowserForward => 159,
        PhysicalKey.Eject => 161, PhysicalKey.MediaTrackNext => 163, PhysicalKey.MediaPlayPause => 164,
        PhysicalKey.MediaTrackPrevious => 165, PhysicalKey.MediaStop => 166, PhysicalKey.BrowserHome => 172,
        PhysicalKey.BrowserRefresh => 173, PhysicalKey.NumPadParenLeft => 179, PhysicalKey.NumPadParenRight => 180,
        PhysicalKey.F13 => 183, PhysicalKey.F14 => 184, PhysicalKey.F15 => 185, PhysicalKey.F16 => 186,
        PhysicalKey.F17 => 187, PhysicalKey.F18 => 188, PhysicalKey.F19 => 189, PhysicalKey.F20 => 190,
        PhysicalKey.F21 => 191, PhysicalKey.F22 => 192, PhysicalKey.F23 => 193, PhysicalKey.F24 => 194,
        PhysicalKey.BrowserSearch => 217, PhysicalKey.MediaSelect => 226, PhysicalKey.Select => 353,
        _ => 0,
    };

    /// <summary>
    /// The keymap layout for the host's keyboard: "jp" for a Japanese one, else "us". On Windows the current keyboard
    /// layout says (its keys, not its language); elsewhere (no portable way to ask) the user's language does, and <c>--keymap</c> overrides it.
    /// </summary>
    public static string CurrentLayout()
    {
        if (OperatingSystem.IsWindows()) return Win32.JapaneseKeyboard() ? "jp" : "us";
        if (Environment.GetEnvironmentVariable("XKB_DEFAULT_LAYOUT") is { Length: > 0 } xkb)
            return xkb.Split(',')[0].Trim() == "jp" ? "jp" : "us";
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? "jp" : "us";
    }
}
