using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using PowerDesk.Core.Models;
using Application = System.Windows.Application;
using MediaColor = System.Windows.Media.Color;

namespace PowerDesk.Core.Theming;

public sealed class ThemeService
{
    public event EventHandler<AppTheme>? ThemeChanged;

    public AppTheme Current { get; private set; } = AppTheme.Dark;

    public void Apply(AppTheme theme)
    {
        Current = theme;
        var src = theme switch
        {
            AppTheme.Light    => "Resources/Themes/Light.xaml",
            AppTheme.OledDark => "Resources/Themes/OledDark.xaml",
            _                 => "Resources/Themes/Dark.xaml",
        };
        var uri = new Uri(src, UriKind.Relative);
        var newDict = new ResourceDictionary { Source = uri };

        var app = Application.Current;
        if (app is null) return;

        // Replace the first theme dictionary (we place it at index 0 in App.xaml).
        if (app.Resources.MergedDictionaries.Count > 0)
            app.Resources.MergedDictionaries[0] = newDict;
        else
            app.Resources.MergedDictionaries.Add(newDict);

        ThemeChanged?.Invoke(this, theme);
    }

    internal void ApplyTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            var dark = Current != AppTheme.Light;
            var useDark = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));

            if (window.TryFindResource("SurfaceColor") is MediaColor captionColor)
            {
                var caption = ToColorRef(captionColor);
                _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
            }

            if (window.TryFindResource("TextPrimaryColor") is MediaColor textColor)
            {
                var text = ToColorRef(textColor);
                _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));
            }

            if (window.TryFindResource("DividerColor") is MediaColor borderColor)
            {
                var border = ToColorRef(borderColor);
                _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
            }
        }
        catch
        {
            // Native caption theming is best-effort and should never block a window.
        }
    }

    private static int ToColorRef(MediaColor color)
        => color.R | (color.G << 8) | (color.B << 16);

    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
