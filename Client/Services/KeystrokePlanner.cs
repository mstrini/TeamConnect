using System.Runtime.InteropServices;
using System.Text;

namespace TeamConnect.Client.Services;

/// <summary>One key event for a remote session: virtual-key code, scan code (with the extended-key flag) and direction.</summary>
public readonly record struct KeyStroke(int VirtualKey, int ScanCode, bool Extended, bool KeyUp)
{
    /// <summary>Shift, Ctrl or Alt: the remote side needs a moment after these before the next key, or drops them.</summary>
    public bool IsModifier => VirtualKey is 0x10 or 0x11 or 0x12 or >= 0xA0 and <= 0xA5;
}

/// <summary>
/// Turns text into the key presses that type it on a keyboard with the given layout. A remote session interprets scan
/// codes with its own keyboard layout, which is the client's layout unless the remote user changed it, so the local
/// layout is used: a German "z" is sent as the key that types "z" on a German keyboard, with Shift or AltGr as needed.
/// Dead keys (^, ´, ` on German keyboards) are followed by a space so that the character itself is typed. Characters
/// the layout has no key for are left out and reported.
/// </summary>
public static class KeystrokePlanner
{
    public const int MaximumLength = 20_000;

    private const int VkTab = 0x09, VkReturn = 0x0D, VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12, VkSpace = 0x20;
    private const int VkLShift = 0xA0, VkLControl = 0xA2, VkRMenu = 0xA5;
    private const int ScanTab = 0x0F, ScanReturn = 0x1C, ScanLShift = 0x2A, ScanLControl = 0x1D, ScanAlt = 0x38, ScanSpace = 0x39;

    /// <summary>The key strokes for each typable character, and the characters that cannot be typed (each listed once).</summary>
    public sealed record Plan(IReadOnlyList<KeyStroke[]> Characters, string Unsupported);

    /// <summary>The keyboard layout of the calling (UI) thread.</summary>
    public static IntPtr CurrentLayout => GetKeyboardLayout(0);

    public static string LayoutDisplayName(IntPtr layout)
    {
        try
        {
            return System.Globalization.CultureInfo.GetCultureInfo((int)((long)layout & 0xFFFF)).DisplayName;
        }
        catch (System.Globalization.CultureNotFoundException)
        {
            return "your keyboard layout";
        }
    }

    public static Plan Create(string text, IntPtr layout)
    {
        var characters = new List<KeyStroke[]>();
        var unsupported = new StringBuilder();
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace(' ', ' ');
        foreach (var rune in normalized.EnumerateRunes())
        {
            var strokes = !rune.IsBmp ? null : (char)rune.Value switch
            {
                '\n' => Press(VkReturn, ScanReturn),
                '\t' => Press(VkTab, ScanTab),
                var character => ForCharacter(character, layout)
            };
            if (strokes is not null)
                characters.Add(strokes);
            else if (!unsupported.ToString().Contains(rune.ToString(), StringComparison.Ordinal))
                unsupported.Append(rune.ToString());
        }
        return new Plan(characters, unsupported.ToString());
    }

    private static KeyStroke[]? ForCharacter(char character, IntPtr layout)
    {
        if (char.IsControl(character))
            return null;
        var result = VkKeyScanExW(character, layout);
        if (result == -1)
            return null;
        var virtualKey = result & 0xFF;
        var shift = (result & 0x100) != 0;
        var control = (result & 0x200) != 0;
        var alt = (result & 0x400) != 0;
        // Ctrl or Alt alone would be a shortcut, not a character; other states (Kana etc.) are not supported.
        if (control != alt || (result & 0xF800) != 0)
            return null;
        var scanCode = (int)MapVirtualKeyExW((uint)virtualKey, MapVkToVscEx, layout);
        if (scanCode == 0)
            return null;
        var extended = (scanCode & 0xFF00) is 0xE000 or 0xE100;
        scanCode &= 0xFF;

        var strokes = new List<KeyStroke>();
        if (shift) strokes.Add(new KeyStroke(VkLShift, ScanLShift, false, false));
        // AltGr is sent as a real keyboard sends it: left Ctrl and right Alt. Left Alt would make programs see a
        // Ctrl+Alt shortcut (Notepad: Ctrl+Alt+2 = heading) instead of the AltGr character.
        if (control) strokes.Add(new KeyStroke(VkLControl, ScanLControl, false, false));
        if (alt) strokes.Add(new KeyStroke(VkRMenu, ScanAlt, true, false));
        strokes.Add(new KeyStroke(virtualKey, scanCode, extended, false));
        strokes.Add(new KeyStroke(virtualKey, scanCode, extended, true));
        if (alt) strokes.Add(new KeyStroke(VkRMenu, ScanAlt, true, true));
        if (control) strokes.Add(new KeyStroke(VkLControl, ScanLControl, false, true));
        if (shift) strokes.Add(new KeyStroke(VkLShift, ScanLShift, false, true));
        if (IsDeadKey(virtualKey, scanCode, shift, control && alt, layout))
            strokes.AddRange(Press(VkSpace, ScanSpace));
        return [.. strokes];
    }

    private static KeyStroke[] Press(int virtualKey, int scanCode) =>
        [new KeyStroke(virtualKey, scanCode, false, false), new KeyStroke(virtualKey, scanCode, false, true)];

    private static bool IsDeadKey(int virtualKey, int scanCode, bool shift, bool altGr, IntPtr layout)
    {
        var state = new byte[256];
        if (shift)
            state[VkShift] = state[VkLShift] = 0x80;
        if (altGr)
            state[VkControl] = state[VkLControl] = state[VkMenu] = state[VkRMenu] = 0x80;
        var buffer = new StringBuilder(8);
        // Flag 4: do not change the thread's keyboard state, so no dead key stays pending in this process.
        return ToUnicodeEx((uint)virtualKey, (uint)scanCode, state, buffer, buffer.Capacity, 4, layout) < 0;
    }

    private const uint MapVkToVscEx = 4;

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanExW(char character, IntPtr layout);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyExW(uint code, uint mapType, IntPtr layout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint virtualKey, uint scanCode, byte[] keyState, StringBuilder buffer, int bufferSize, uint flags, IntPtr layout);
}
