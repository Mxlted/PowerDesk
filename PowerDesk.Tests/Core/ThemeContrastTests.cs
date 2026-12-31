using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PowerDesk.Core.Models;
using PowerDesk.Core.Services;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using TextBox = System.Windows.Controls.TextBox;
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
                                           "SurfaceHover", "SurfaceActive", "AccentSoft", "Sidebar", "Field" })
        {
            foreach (var label in new[] { "TextPrimary", "TextSecondary", "Accent", "Warning", "Danger", "Success", "Info" })
                Check(label, background);
        }
        foreach (var fill in new[] { "Accent", "AccentHover", "AccentPressed", "Danger", "DangerHover", "DangerPressed" })
            Check("OnAccent", fill);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public Task GeneratedButtonLabels_InheritTheActionForegroundAcrossThemeChanges() => WpfTest.RunAsync(() =>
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
        return Task.CompletedTask;
    }, timeoutSeconds: 10);

    [Fact]
    public Task ClosedDropdown_UsesTheThemeForTheSelectedValue() => WpfTest.RunAsync(() =>
    {
        var combo = new ComboBox();
        combo.Resources.MergedDictionaries.Add(Load("Themes/Dark"));
        combo.Resources.MergedDictionaries.Add(Load("Styles"));
        combo.Style = (Style)combo.FindResource(typeof(ComboBox));
        combo.Items.Add(new ComboBoxItem { Content = "All states" });
        combo.SelectedIndex = 0;

        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            combo.Resources.MergedDictionaries[0] = Load($"Themes/{theme}");
            combo.Measure(new System.Windows.Size(180, 40));
            combo.Arrange(new Rect(0, 0, 180, 40));
            var label = FindLabel(combo);
            Assert.NotNull(label);
            Assert.Equal("All states", label.Text);
            Assert.Same(combo.FindResource("TextPrimaryBrush"), label.Foreground);
        }
        return Task.CompletedTask;
    }, timeoutSeconds: 10);

    [Fact]
    public Task EmptyFieldHint_HidesForInputWithoutChangingTheRowHeight() => WpfTest.RunAsync(() =>
    {
        var field = new TextBox { Tag = "Folder path" };
        field.Resources.MergedDictionaries.Add(Load("Themes/Light"));
        field.Resources.MergedDictionaries.Add(Load("Styles"));
        field.Style = (Style)field.FindResource(typeof(TextBox));
        var available = new System.Windows.Size(260, 100);
        field.Measure(available);
        var height = field.DesiredSize.Height;
        Assert.InRange(height, 28, 36);
        var hint = Assert.IsType<TextBlock>(field.Template.FindName("Hint", field));
        Assert.Equal("Folder path", hint.Text);
        Assert.Equal(Visibility.Visible, hint.Visibility);
        Assert.False(hint.IsHitTestVisible);

        field.Text = @"C:\Tools";
        field.Measure(available);
        Assert.Equal(Visibility.Collapsed, hint.Visibility);
        Assert.Equal(height, field.DesiredSize.Height);
        field.Clear();
        Assert.Equal(Visibility.Visible, hint.Visibility);
        return Task.CompletedTask;
    }, timeoutSeconds: 10);

    [Theory]
    [InlineData("Delete backup", true, "Cancel", "DangerBrush")]
    [InlineData("Apply", false, "Apply", "AccentBrush")]
    [InlineData(null, true, "OK", "AccentBrush")]
    public Task Prompts_ChooseSafeDefaultsAndThemeActions(string? action, bool warning, string expectedDefault, string brush) =>
        WpfTest.RunAsync(() =>
        {
            var dialog = new PowerDesk.Views.PromptDialog("Review the selected target.", "Review", action, warning);
            try
            {
                dialog.Resources.MergedDictionaries.Add(Load("Themes/Dark"));
                dialog.Resources.MergedDictionaries.Add(Load("Styles"));
                var accept = dialog.AcceptAction;
                var cancel = dialog.CancelAction;
                var focused = System.Windows.Input.FocusManager.GetFocusedElement(dialog);
                Assert.Same(accept.IsDefault ? accept : cancel, focused);
                Assert.Equal(expectedDefault, ((Button)focused).Content);
                Assert.NotEqual(accept.IsDefault, cancel.IsDefault);
                Assert.Equal(action is null ? Visibility.Collapsed : Visibility.Visible, cancel.Visibility);
                Assert.True(action is null ? accept.IsCancel : cancel.IsCancel);
                Assert.Equal(action ?? "OK", accept.Content);
                Assert.Equal(Visibility.Collapsed, dialog.AlternativeAction.Visibility);
                foreach (var theme in Enum.GetValues<AppTheme>())
                {
                    dialog.Resources.MergedDictionaries[0] = Load($"Themes/{theme}");
                    Assert.Same(dialog.FindResource(brush), accept.Background);
                }
            }
            finally { dialog.Close(); }
            return Task.CompletedTask;
        }, timeoutSeconds: 10);

    [Fact]
    public Task MenuDividers_FollowTheTheme() => WpfTest.RunAsync(() =>
    {
        var panel = new System.Windows.Controls.StackPanel();
        var dictionaries = panel.Resources.MergedDictionaries;
        dictionaries.Add(Load("Themes/Dark"));
        dictionaries.Add(Load("Styles"));
        var divider = new System.Windows.Controls.Separator();
        panel.Children.Add(new System.Windows.Controls.Menu { Items = { divider } });

        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            dictionaries[0] = Load($"Themes/{theme}");
            panel.Measure(new System.Windows.Size(300, 200));
            panel.Arrange(new Rect(0, 0, 300, 200));
            // A menu replaces the style that every other Separator gets.
            var line = Assert.IsType<System.Windows.Controls.Border>(VisualTreeHelper.GetChild(divider, 0));
            Assert.Same(panel.FindResource("DividerBrush"), line.Background);
        }
        return Task.CompletedTask;
    }, timeoutSeconds: 10);

    [Theory]
    [InlineData(true, "Cancel", "AccentBrush", "DangerBrush")]
    [InlineData(false, "Go on", null, "AccentBrush")]
    public Task Prompts_OfferAMilderChoiceThatEnterNeverPicks(bool warning, string expectedDefault, string? alternativeBrush, string brush) =>
        WpfTest.RunAsync(() =>
        {
            var dialog = new PowerDesk.Views.PromptDialog("Review the selected target.", "Review", "Go on", warning, "Turn off instead");
            try
            {
                dialog.Resources.MergedDictionaries.Add(Load("Themes/Dark"));
                dialog.Resources.MergedDictionaries.Add(Load("Styles"));
                var (alternative, buttons) = (dialog.AlternativeAction, new[] { dialog.CancelAction, dialog.AlternativeAction, dialog.AcceptAction });
                Assert.Equal((Visibility.Visible, "Turn off instead"), (alternative.Visibility, alternative.Content));
                Assert.Equal(expectedDefault, Assert.Single(buttons, b => b.IsDefault).Content);
                Assert.Equal(expectedDefault, ((Button)System.Windows.Input.FocusManager.GetFocusedElement(dialog)).Content);
                Assert.Same(dialog.CancelAction, Assert.Single(buttons, b => b.IsCancel));
                Assert.Equal(PromptChoice.Cancel, dialog.Choice);
                foreach (var theme in Enum.GetValues<AppTheme>())
                {
                    dialog.Resources.MergedDictionaries[0] = Load($"Themes/{theme}");
                    Assert.Same(dialog.FindResource(brush), dialog.AcceptAction.Background);
                    if (alternativeBrush is not null) Assert.Same(dialog.FindResource(alternativeBrush), alternative.Background);
                }
            }
            finally { dialog.Close(); }
            return Task.CompletedTask;
        }, timeoutSeconds: 10);

    [Fact]
    public Task Prompts_ReportTheButtonThatWasChosen() => WpfTest.RunAsync(() =>
    {
        foreach (var expected in Enum.GetValues<PromptChoice>())
        {
            var dialog = new PowerDesk.Views.PromptDialog("Review the selected target.", "Review", "Delete", warning: true, "Turn off instead");
            var button = expected switch
            {
                PromptChoice.Action => dialog.AcceptAction,
                PromptChoice.Alternative => dialog.AlternativeAction,
                _ => dialog.CancelAction,
            };
            // Only a dialog that is on screen can close with a result, and tests never show one.
            try { button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); }
            catch (InvalidOperationException) { }
            Assert.Equal(expected, dialog.Choice);
            dialog.Close();
        }
        return Task.CompletedTask;
    }, timeoutSeconds: 10);

    [Fact]
    public Task Prompts_ScrollALongTextWithTheKeyboard() => WpfTest.RunAsync(async () =>
    {
        var text = string.Join("\n", Enumerable.Range(1, 60).Select(i => $"Entry {i}"));
        var dialog = new PowerDesk.Views.PromptDialog(text, "Review", "Delete", warning: true);
        try
        {
            dialog.Resources.MergedDictionaries.Add(Load("Themes/Dark"));
            dialog.Resources.MergedDictionaries.Add(Load("Styles"));
            var content = (UIElement)dialog.Content;
            content.Measure(new System.Windows.Size(480, double.PositiveInfinity));
            content.Arrange(new Rect(content.DesiredSize));
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);

            var (scroller, last) = (dialog.PromptScroller, 0d);
            int Press(Key key) // The direction in which it moved.
            {
                var binding = dialog.InputBindings.OfType<KeyBinding>().Single(b => b.Key == key);
                ((RoutedCommand)binding.Command).Execute(null, binding.CommandTarget);
                content.UpdateLayout();
                var moved = Math.Sign(scroller.VerticalOffset - last);
                last = scroller.VerticalOffset;
                return moved;
            }
            Assert.Equal((1, 1, -1, -1), (Press(Key.Down), Press(Key.PageDown),
                Press(Key.Up), Press(Key.PageUp)));
            Assert.Equal((1, scroller.ScrollableHeight), (Press(Key.End), scroller.VerticalOffset));
            Assert.Equal((-1, 0), (Press(Key.Home), scroller.VerticalOffset));
            Assert.False(scroller.Focusable); // So a click on the text leaves the focus on the buttons.
        }
        finally { dialog.Close(); }
    }, timeoutSeconds: 10);

    [Fact]
    public Task TrayMenuAndToolSubmenu_FollowThemeChanges() => WpfTest.RunAsync(() =>
    {
        using var menu = new System.Windows.Forms.ContextMenuStrip();
        var tools = new System.Windows.Forms.ToolStripMenuItem("Open tool");
        tools.DropDownItems.Add("ColorPicker");
        menu.Items.Add(tools);
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            var palette = Load($"Themes/{theme}");
            PowerDesk.Core.Theming.TrayMenuRenderer.Apply(menu, palette);
            var surface = (Color)palette["SurfaceRaisedColor"];
            var label = (Color)palette["TextPrimaryColor"];
            Assert.Equal(System.Drawing.Color.FromArgb(surface.R, surface.G, surface.B), menu.BackColor);
            Assert.Equal(System.Drawing.Color.FromArgb(label.R, label.G, label.B), menu.ForeColor);
            Assert.Equal(menu.BackColor, tools.DropDown.BackColor);
            Assert.Equal(menu.ForeColor, tools.DropDown.ForeColor);
            Assert.Same(menu.Renderer, tools.DropDown.Renderer);
        }
        return Task.CompletedTask;
    }, timeoutSeconds: 10);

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
