using System;
using System.Collections.Generic;
using System.Globalization;

namespace PowerDesk.Modules.ColorPicker.Services;

/// <summary>
/// Color parsing, formatting, conversion and history bookkeeping, independent of WPF and Win32.
/// </summary>
internal static class ColorLogic
{
    public const int DefaultHistoryLimit = 12;

    /// <summary>
    /// Parses CSS-style hex colors: #RGB, #RGBA, #RRGGBB, #RRGGBBAA, with or without the leading '#'
    /// (a "0x" prefix is tolerated too). Alpha digits are accepted and ignored. Surrounding whitespace
    /// is trimmed. Returns false for anything else, including partial input while typing.
    /// </summary>
    public static bool TryParseHex(string? value, out int r, out int g, out int b)
    {
        r = g = b = 0;
        var s = (value ?? string.Empty).Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        else if (s.StartsWith('#')) s = s[1..];

        if (s.Length is not (3 or 4 or 6 or 8)) return false;
        foreach (var c in s)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }

        if (s.Length is 3 or 4)
            s = string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]);

        r = int.Parse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        g = int.Parse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        b = int.Parse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return true;
    }

    public static bool TryChannel(string value, out int channel)
        => int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out channel)
           && channel is >= 0 and <= 255;

    public static bool TryParseRgb(string value, out int r, out int g, out int b)
    {
        r = g = b = 0;
        var parts = Components(value, "rgb(");
        return parts.Length == 3 && TryChannel(parts[0], out r) && TryChannel(parts[1], out g)
            && TryChannel(parts[2], out b);
    }

    // Accept the comma-separated form shown in the picker. Fractional HSL input is allowed.
    public static bool TryParseHsl(string value, out int r, out int g, out int b)
    {
        r = g = b = 0;
        var parts = Components(value, "hsl(");
        if (parts.Length != 3 || !parts[1].EndsWith('%') || !parts[2].EndsWith('%') ||
            !Number(parts[0], 360, out var hue) || !Number(parts[1][..^1], 100, out var sat) ||
            !Number(parts[2][..^1], 100, out var light))
            return false;

        (r, g, b) = FromHsl(hue, sat, light);
        return true;

        static bool Number(string text, int max, out double number) =>
            double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number)
            && number >= 0 && number <= max;
    }

    internal static (int Red, int Green, int Blue) FromHsl(double hue, double sat, double light)
    {
        light /= 100;
        var chroma = (1 - Math.Abs(2 * light - 1)) * sat / 100;
        var x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        var offset = light - chroma / 2;
        var (red, green, blue) = hue switch
        {
            < 60 => (chroma, x, 0d),
            < 120 => (x, chroma, 0d),
            < 180 => (0d, chroma, x),
            < 240 => (0d, x, chroma),
            < 300 => (x, 0d, chroma),
            _ => (chroma, 0d, x)
        };
        return (Channel(red), Channel(green), Channel(blue));

        int Channel(double v) => (int)Math.Round((v + offset) * 255, MidpointRounding.AwayFromZero);
    }

    private static string[] Components(string value, string prefix)
    {
        var text = value.Trim();
        return text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && text.EndsWith(')')
            ? text[prefix.Length..^1].Split(',', StringSplitOptions.TrimEntries)
            : [];
    }

    public static int Clamp(int value) => Math.Clamp(value, 0, 255);

    public static string FormatHex(int r, int g, int b)
        => $"#{Clamp(r):x2}{Clamp(g):x2}{Clamp(b):x2}";

    public static string FormatRgb(int r, int g, int b)
        => $"rgb({Clamp(r)}, {Clamp(g)}, {Clamp(b)})";

    public static string FormatHsl(int r, int g, int b)
    {
        var exact = HslValues(r, g, b);
        var (h, s, l) = RoundHsl(exact);
        // Keep whole numbers when they recover the pixel. Otherwise retain enough precision
        // to reproduce the same 8-bit channels, even near black or a hue of 360 degrees.
        if (FromHsl(h, s, l) == (Clamp(r), Clamp(g), Clamp(b)))
            return $"hsl({h}, {s}%, {l}%)";
        return FormattableString.Invariant($"hsl({exact.Hue:0.##}, {exact.Saturation:0.##}%, {exact.Lightness:0.##}%)");
    }

    /// <summary>
    /// Converts RGB to integer HSL (hue 0-359, saturation and lightness 0-100). Rounds half away
    /// from zero (not banker's rounding) and wraps a hue that rounds to 360 back to 0.
    /// </summary>
    public static (int Hue, int Saturation, int Lightness) ToHsl(int r, int g, int b)
        => RoundHsl(HslValues(r, g, b));

    private static (int, int, int) RoundHsl((double Hue, double Saturation, double Lightness) hsl)
    {
        static int Round(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return (Round(hsl.Hue) % 360, Round(hsl.Saturation), Round(hsl.Lightness));
    }

    internal static (double Hue, double Saturation, double Lightness) HslValues(int r, int g, int b)
    {
        var rd = Clamp(r) / 255d;
        var gd = Clamp(g) / 255d;
        var bd = Clamp(b) / 255d;
        var max = Math.Max(rd, Math.Max(gd, bd));
        var min = Math.Min(rd, Math.Min(gd, bd));
        var light = (max + min) / 2d;
        double hue = 0;
        double sat = 0;

        var delta = max - min;
        if (delta > 0)
        {
            sat = light > 0.5 ? delta / (2d - max - min) : delta / (max + min);
            if (max == rd) hue = (gd - bd) / delta + (gd < bd ? 6 : 0);
            else if (max == gd) hue = (bd - rd) / delta + 2;
            else hue = (rd - gd) / delta + 4;
        }

        return (hue * 60, sat * 100, light * 100);
    }

    /// <summary>Decodes a GDI COLORREF (0x00BBGGRR). Returns false for CLR_INVALID (0xFFFFFFFF).</summary>
    public static bool TryDecodeColorRef(int colorRef, out int r, out int g, out int b)
    {
        r = g = b = 0;
        if (colorRef == -1) return false;
        r = colorRef & 0xFF;
        g = (colorRef >> 8) & 0xFF;
        b = (colorRef >> 16) & 0xFF;
        return true;
    }

    /// <summary>
    /// Pushes a color onto the front of a most-recent-first history, removing any earlier duplicate
    /// (case-insensitive) and trimming to <paramref name="limit"/>. Returns true when the list changed.
    /// </summary>
    public static bool PushHistory(IList<string> history, string hex, int limit = DefaultHistoryLimit)
    {
        if (string.IsNullOrWhiteSpace(hex) || limit <= 0) return false;

        if (history.Count > 0 && string.Equals(history[0], hex, StringComparison.OrdinalIgnoreCase))
            return false;

        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (string.Equals(history[i], hex, StringComparison.OrdinalIgnoreCase))
                history.RemoveAt(i);
        }

        history.Insert(0, hex);
        while (history.Count > limit) history.RemoveAt(history.Count - 1);
        return true;
    }
}
