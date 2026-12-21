using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PowerDesk.Core.Models;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using TextBlock = System.Windows.Controls.TextBlock;

namespace PowerDesk.Tests.Core;

public sealed class ThemeContrastTests
{
    [Theory]
    [InlineData(AppTheme.Dark)]
    [InlineData(AppTheme.Light)]
    [InlineData(AppTheme.OledDark)]
    public void LabelsAndActions_KeepReadableContrast(AppTheme theme)
    {
        var palette = Load($"Themes/{theme}");
        var failures = new List<string>();
        void Check(string foreground, string background)
        {
            var a = Luminance(((SolidColorBrush)palette[foreground + "Brush"]).Color);
            var b = Luminance(((SolidColorBrush)palette[background + "Brush"]).Color);
            var contrast = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
            if (contrast < 4.5) failures.Add($"{foreground} on {background} {contrast:F2}");
        }

        foreach (var background in new[] { "SurfaceBase", "Surface", "SurfaceAlt", "SurfaceRaised",
                                           "SurfaceHover", "SurfaceActive", "AccentSoft" })
        {
            foreach (var label in new[] { "TextPrimary", "TextSecondary", "Accent", "Warning", "Danger", "Success", "Info" })
                Check(label, background);
        }
        foreach (var fill in new[] { "Accent", "AccentHover", "AccentPressed", "Danger" })
            Check("OnAccent", fill);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public Task GeneratedButtonLabels_InheritTheActionForegroundAcrossThemeChanges()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var panel = new System.Windows.Controls.StackPanel();
                var dictionaries = panel.Resources.MergedDictionaries;
                dictionaries.Add(Load("Themes/Dark"));
                dictionaries.Add(Load("Styles"));
                var buttons = new[] { "PrimaryButton", "DangerButton" }
                    .Select(key => new Button { Style = (Style)panel.FindResource(key), Content = "Action" })
                    .ToArray();
                foreach (var button in buttons) panel.Children.Add(button);

                foreach (var theme in Enum.GetValues<AppTheme>())
                {
                    dictionaries[0] = Load($"Themes/{theme}");
                    panel.Measure(new System.Windows.Size(300, 200));
                    panel.Arrange(new Rect(0, 0, 300, 200));
                    foreach (var button in buttons)
                    {
                        var label = FindLabel(button);
                        Assert.NotNull(label);
                        Assert.Same(panel.FindResource("OnAccentBrush"), label.Foreground);
                    }
                }
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static ResourceDictionary Load(string name) =>
        (ResourceDictionary)System.Windows.Application.LoadComponent(
            new Uri($"/PowerDesk;component/Resources/{name}.xaml", UriKind.Relative));

    private static TextBlock? FindLabel(DependencyObject parent)
    {
        if (parent is TextBlock label) return label;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindLabel(VisualTreeHelper.GetChild(parent, i)) is { } child)
                return child;
        return null;
    }

    // Relative luminance of opaque sRGB theme colors.
    private static double Luminance(Color color)
    {
        Assert.Equal(255, color.A);
        static double Linear(byte channel)
        {
            var c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}
