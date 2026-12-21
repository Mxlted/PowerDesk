using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PowerDesk.Modules.ColorPicker.Services;
using PowerDesk.Shared;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace PowerDesk.Modules.ColorPicker.Views;

public partial class ChooseColorDialog : DialogWindow
{
    private double _saturation;
    private double _lightness;
    private bool _updating = true;

    public Color SelectedColor { get; private set; }

    public ChooseColorDialog(Color original)
    {
        InitializeComponent();
        Original.Background = new SolidColorBrush(original);
        ReadColor(original.R, original.G, original.B);
    }

    private void ReadColor(int red, int green, int blue, object? editor = null)
    {
        _updating = true;
        var hsl = ColorLogic.HslValues(red, green, blue);
        // A gray color has no hue. Preserve the user's choice until saturation returns.
        if (hsl.Saturation > 0) Hue.Value = hsl.Hue;
        _saturation = hsl.Saturation;
        _lightness = hsl.Lightness;
        UpdateColor(red, green, blue, editor);
    }

    private void AdjustSpectrum(double saturation, double lightness)
    {
        _saturation = Math.Clamp(saturation, 0, 100);
        _lightness = Math.Clamp(lightness, 0, 100);
        var (r, g, b) = ColorLogic.FromHsl(Hue.Value, _saturation, _lightness);
        UpdateColor(r, g, b);
    }

    private void UpdateColor(int r, int g, int b, object? editor = null)
    {
        _updating = true;
        try
        {
            SelectedColor = Color.FromRgb((byte)r, (byte)g, (byte)b);
            Preview.Background = new SolidColorBrush(SelectedColor);
            var pure = ColorLogic.FromHsl(Hue.Value, 100, 50);
            HueStop.Color = Color.FromRgb((byte)pure.Red, (byte)pure.Green, (byte)pure.Blue);
            HueValue.Text = $"{Hue.Value:0}°";
            ColorValues.Text = $"Saturation {_saturation:0}%   ·   Lightness {_lightness:0}%";
            AutomationProperties.SetItemStatus(Spectrum, ColorValues.Text);
            PositionMarker();
            if (editor != HexInput) HexInput.Text = ColorLogic.FormatHex(r, g, b);
            if (editor != RedInput) RedInput.Text = r.ToString();
            if (editor != GreenInput) GreenInput.Text = g.ToString();
            if (editor != BlueInput) BlueInput.Text = b.ToString();
            UseColor.IsEnabled = true;
            ErrorText.Text = "";
        }
        finally { _updating = false; }
    }

    private void Input_Changed(object sender, TextChangedEventArgs e)
    {
        if (_updating) return;
        if (sender == HexInput)
        {
            if (ColorLogic.TryParseHex(HexInput.Text, out var r, out var g, out var b))
            {
                ReadColor(r, g, b, sender);
                return;
            }
            ErrorText.Text = "Enter a hex color like #ff8000.";
        }
        else
        {
            if (ColorLogic.TryChannel(RedInput.Text, out var r) &&
                ColorLogic.TryChannel(GreenInput.Text, out var g) &&
                ColorLogic.TryChannel(BlueInput.Text, out var b))
            {
                ReadColor(r, g, b, sender);
                return;
            }
            ErrorText.Text = "Use whole numbers from 0 to 255.";
        }
        UseColor.IsEnabled = false;
    }

    private void PositionMarker()
    {
        Canvas.SetLeft(Marker, Spectrum.ActualWidth * _saturation / 100 - Marker.Width / 2);
        Canvas.SetTop(Marker, Spectrum.ActualHeight * (1 - _lightness / 100) - Marker.Height / 2);
    }

    private void Hue_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_updating) AdjustSpectrum(_saturation, _lightness);
    }

    private void Spectrum_Resized(object sender, SizeChangedEventArgs e) => PositionMarker();

    private void Spectrum_Down(object sender, MouseButtonEventArgs e)
    {
        Spectrum.Focus();
        Spectrum.CaptureMouse();
        Spectrum_Move(sender, e);
        e.Handled = true;
    }

    private void Spectrum_Move(object sender, MouseEventArgs e)
    {
        if (!Spectrum.IsMouseCaptured) return;
        var point = e.GetPosition(Spectrum);
        AdjustSpectrum(100 * point.X / Spectrum.ActualWidth, 100 * (1 - point.Y / Spectrum.ActualHeight));
    }

    private void Spectrum_Up(object sender, MouseButtonEventArgs e) => Spectrum.ReleaseMouseCapture();

    private void Spectrum_KeyDown(object sender, KeyEventArgs e)
    {
        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1;
        switch (e.Key)
        {
            case Key.Left: AdjustSpectrum(_saturation - step, _lightness); break;
            case Key.Right: AdjustSpectrum(_saturation + step, _lightness); break;
            case Key.Up: AdjustSpectrum(_saturation, _lightness + step); break;
            case Key.Down: AdjustSpectrum(_saturation, _lightness - step); break;
            default: return;
        }
        e.Handled = true;
    }

    private void UseColor_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
