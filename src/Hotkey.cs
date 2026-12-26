namespace BabaClips;

/// <summary>Parses strings such as "F9", "Ctrl+Alt+C", "Tilde" or "Shift+Insert".</summary>
public readonly record struct Hotkey(uint Modifiers, uint Key)
{
    private const uint NoRepeat = 0x4000;

    public bool HasModifiers => (Modifiers & ~NoRepeat) != 0;

    /// <summary>
    /// Where the key is, for the ones whose code depends on the keyboard layout, or 0. The names stand for a place on a US
    /// keyboard, as in the clip window: "Tilde" is the key left of 1, which has another code on a German or British one.
    /// </summary>
    public uint ScanCode => Key switch
    {
        0xC0 => 0x29, 0xBD => 0x0C, 0xBB => 0x0D, 0xDB => 0x1A, 0xDD => 0x1B, 0xDC => 0x2B,
        0xBA => 0x27, 0xDE => 0x28, 0xBC => 0x33, 0xBE => 0x34, 0xBF => 0x35, _ => 0,
    };

    /// <param name="scanCode">Where the pressed key is, or 0 if that isn't known, as from some macro programs.</param>
    /// <param name="loose">Also accept Shift or Ctrl held on top of a plain key, as when sprinting or crouching.</param>
    public bool Matches(uint key, uint scanCode, uint held, bool loose) =>
        Key != 0 && (ScanCode != 0 && scanCode != 0 ? scanCode == ScanCode : key == Key) && (held == (Modifiers & ~NoRepeat) || (loose && !HasModifiers && (held & ~6u) == 0));

    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        hotkey = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        uint mods = NoRepeat, key = 0;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries))
        {
            switch (part.ToUpperInvariant())
            {
                case "ALT": mods |= 1; continue;
                case "CTRL" or "CONTROL": mods |= 2; continue;
                case "SHIFT": mods |= 4; continue;
                case "WIN": mods |= 8; continue;
            }

            if (key != 0) return false; // two non-modifier keys
            key = part.ToUpperInvariant() switch
            {
                [var c] when c is >= 'A' and <= 'Z' or >= '0' and <= '9' => c,
                ['F', .. var n] when uint.TryParse(n, out var f) && f is >= 1 and <= 24 => 0x6F + f,
                "INSERT" => 0x2D, "DELETE" => 0x2E, "HOME" => 0x24, "END" => 0x23,
                "PAGEUP" => 0x21, "PAGEDOWN" => 0x22, "PAUSE" => 0x13, "SCROLLLOCK" => 0x91,
                "PRINTSCREEN" => 0x2C,
                "TILDE" or "~" or "`" => 0xC0, // the key left of 1 on a US keyboard
                "MINUS" => 0xBD, "EQUALS" => 0xBB, "COMMA" => 0xBC, "PERIOD" => 0xBE, "SLASH" => 0xBF,
                "SEMICOLON" => 0xBA, "QUOTE" => 0xDE, "BACKSLASH" => 0xDC, "LEFTBRACKET" => 0xDB, "RIGHTBRACKET" => 0xDD,
                ['N', 'U', 'M', var d] when d is >= '0' and <= '9' => 0x60u + (uint)(d - '0'),
                "NUMPLUS" => 0x6B, "NUMMINUS" => 0x6D, "NUMMULTIPLY" => 0x6A, "NUMDIVIDE" => 0x6F, "NUMDECIMAL" => 0x6E,
                _ => 0,
            };
            if (key == 0) return false;
        }

        hotkey = new Hotkey(mods, key);
        return key != 0;
    }
}
