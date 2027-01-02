namespace DeskHub.Clipboard;

internal readonly record struct HotkeyChord(uint Modifiers, uint VirtualKey, string DisplayText);

internal static class ClipboardHotkey
{
    internal const uint ModAlt = 0x0001;
    internal const uint ModControl = 0x0002;
    internal const uint ModShift = 0x0004;
    internal const uint ModWin = 0x0008;
    internal const uint ModNoRepeat = 0x4000;

    internal static string? Normalize(string? text) =>
        TryParse(text, out var chord) ? chord.DisplayText : null;

    internal static bool TryParse(string? text, out HotkeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        uint mods = 0;
        uint? vk = null;
        string? keyDisplay = null;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in parts)
        {
            var part = raw.Trim();
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                mods |= ModControl;
            }
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                mods |= ModAlt;
            }
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                mods |= ModShift;
            }
            else if (part.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                     part.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                     part.Equals("Meta", StringComparison.OrdinalIgnoreCase))
            {
                mods |= ModWin;
            }
            else if (vk == null && TryParseKey(part, out var parsedVk, out var display))
            {
                vk = parsedVk;
                keyDisplay = display;
            }
            else
            {
                return false;
            }
        }

        if (mods == 0 || vk == null || keyDisplay == null) return false;

        List<string> ordered = [];
        if ((mods & ModControl) != 0) ordered.Add("Ctrl");
        if ((mods & ModAlt) != 0) ordered.Add("Alt");
        if ((mods & ModShift) != 0) ordered.Add("Shift");
        if ((mods & ModWin) != 0) ordered.Add("Win");
        ordered.Add(keyDisplay);

        chord = new HotkeyChord(mods, vk.Value, string.Join("+", ordered));
        return true;
    }

    static bool TryParseKey(string part, out uint vk, out string display)
    {
        vk = 0;
        display = "";
        if (part.Length == 1)
        {
            char c = char.ToUpperInvariant(part[0]);
            if (c is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                vk = c;
                display = c.ToString();
                return true;
            }
        }

        if (part.Length is >= 2 and <= 3 && (part[0] is 'F' or 'f') &&
            int.TryParse(part[1..], out int fn) && fn is >= 1 and <= 24)
        {
            vk = (uint)(0x70 + fn - 1);
            display = $"F{fn}";
            return true;
        }

        if (part.Equals("Space", StringComparison.OrdinalIgnoreCase))
        {
            vk = 0x20;
            display = "Space";
            return true;
        }

        return false;
    }
}
