using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Services;
using PowerDesk.Modules.ColorPicker.Services;
using ColorDialog = System.Windows.Forms.ColorDialog;
using DialogResult = System.Windows.Forms.DialogResult;
using DrawingColor = System.Drawing.Color;
using IWin32Window = System.Windows.Forms.IWin32Window;
using MediaColor = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace PowerDesk.Modules.ColorPicker.ViewModels;

/// <summary>A previously picked color shown in the history strip.</summary>
public sealed class ColorHistoryEntry
{
    public string Hex { get; init; } = string.Empty;
    public SolidColorBrush Brush { get; init; } = new(MediaColor.FromRgb(0, 0, 0));
}

public sealed partial class ColorPickerViewModel : ObservableObject
{
    private enum Input { None, Hex, Channels, Rgb, Hsl }

    private readonly ILogger _log;
    private readonly StatusService _status;
    private readonly IScreenPixelReader _screen;
    private bool _updating;
    private ScreenPickSession? _pendingSample;

    [ObservableProperty] private string _hex = string.Empty;
    [ObservableProperty] private int _red = 59;
    [ObservableProperty] private int _green = 130;
    [ObservableProperty] private int _blue = 246;
    [ObservableProperty] private string _redText = string.Empty;
    [ObservableProperty] private string _greenText = string.Empty;
    [ObservableProperty] private string _blueText = string.Empty;
    [ObservableProperty] private string _rgb = string.Empty;
    [ObservableProperty] private string _hsl = string.Empty;
    [ObservableProperty] private SolidColorBrush _swatchBrush = new(MediaColor.FromRgb(59, 130, 246));

    /// <summary>False while the HEX box contains text that is not a complete, valid color.</summary>
    [ObservableProperty] private bool _isHexValid = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCopy))]
    [NotifyCanExecuteChangedFor(nameof(CopyHexCommand), nameof(CopyRgbCommand), nameof(CopyHslCommand))]
    private string _inputError = string.Empty;

    public bool CanCopy => InputError.Length == 0;
    internal bool HasPendingEdit { get; private set; }

    /// <summary>Most recent first; populated by screen samples, dialog picks, and committed edits.</summary>
    public ObservableCollection<ColorHistoryEntry> History { get; } = new();

    public bool HasHistory => History.Count > 0;

    /// <summary>Canonical lowercase #rrggbb for the current channels (what Copy HEX places on the clipboard).</summary>
    public string CanonicalHex => ColorLogic.FormatHex(Red, Green, Blue);

    public ColorPickerViewModel(ILogger log, StatusService status)
        : this(log, status, new ScreenPixelReader()) { }

    internal ColorPickerViewModel(ILogger log, StatusService status, IScreenPixelReader screen)
    {
        _log = log;
        _status = status;
        _screen = screen;
        SetColor(Red, Green, Blue);
    }

    private bool BeginEdit()
    {
        if (_updating) return false;
        _pendingSample?.Cancel();
        HasPendingEdit = true;
        return true;
    }

    partial void OnHexChanged(string value)
    {
        if (!BeginEdit()) return;
        if (ColorLogic.TryParseHex(value, out var r, out var g, out var b))
        {
            SetColor(r, g, b, Input.Hex);
        }
        else
        {
            IsHexValid = false;
            InputError = "Enter 3, 4, 6 or 8 hex digits. Alpha is ignored.";
        }
    }

    partial void OnRgbChanged(string value)
    {
        if (!BeginEdit()) return;
        if (ColorLogic.TryParseRgb(value, out var r, out var g, out var b))
            SetColor(r, g, b, Input.Rgb);
        else
            InputError = "Use rgb(18, 52, 86) with whole numbers from 0 to 255.";
    }

    partial void OnHslChanged(string value)
    {
        if (!BeginEdit()) return;
        if (ColorLogic.TryParseHsl(value, out var r, out var g, out var b))
            SetColor(r, g, b, Input.Hsl);
        else
            InputError = "Use hsl(210, 65%, 20%) with hue from 0 to 360 and percentages from 0 to 100.";
    }

    partial void OnRedTextChanged(string value) => ReadChannels();
    partial void OnGreenTextChanged(string value) => ReadChannels();
    partial void OnBlueTextChanged(string value) => ReadChannels();

    private void ReadChannels()
    {
        if (!BeginEdit()) return;
        if (!ColorLogic.TryChannel(RedText, out var r))
            InputError = "Red must be a whole number from 0 to 255.";
        else if (!ColorLogic.TryChannel(GreenText, out var g))
            InputError = "Green must be a whole number from 0 to 255.";
        else if (!ColorLogic.TryChannel(BlueText, out var b))
            InputError = "Blue must be a whole number from 0 to 255.";
        else
            SetColor(r, g, b, Input.Channels);
    }

    partial void OnRedChanged(int value)
    {
        if (!_updating) SetColor(value, Green, Blue);
    }

    partial void OnGreenChanged(int value)
    {
        if (!_updating) SetColor(Red, value, Blue);
    }

    partial void OnBlueChanged(int value)
    {
        if (!_updating) SetColor(Red, Green, value);
    }

    /// <summary>Normalize the edited values on Enter or focus loss and remember the exact RGB color.</summary>
    [RelayCommand]
    private void CommitHex()
    {
        if (!CanCopy)
        {
            _status.Set(InputError, StatusKind.Warning);
            return;
        }

        SetColor(Red, Green, Blue);
        AddToHistory();
        _status.Set($"Color set to {CanonicalHex}.");
    }

    [RelayCommand]
    private void OpenColorDialog()
    {
        _pendingSample?.Cancel();
        try
        {
            using var dialog = new ColorDialog
            {
                FullOpen = true,
                AnyColor = true,
                Color = DrawingColor.FromArgb(Red, Green, Blue),
            };

            var owner = TryGetShellOwner();
            var result = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            if (result == DialogResult.OK)
            {
                SetColor(dialog.Color.R, dialog.Color.G, dialog.Color.B);
                AddToHistory();
                _status.Set($"Color set to {CanonicalHex}.", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Color dialog", ex);
            _status.Set("Color picker dialog failed.", StatusKind.Warning);
        }
    }

    [RelayCommand]
    private void SampleCursorPixel() => SampleAtCursor(announce: true);

    /// <summary>Samples the pixel under the mouse cursor using physical screen coordinates.</summary>
    public bool SampleAtCursor(bool announce = true)
    {
        _pendingSample?.Cancel();
        try
        {
            if (_screen.CursorPosition() is not { } point)
            {
                if (announce) _status.Set("Could not read cursor position.", StatusKind.Warning);
                return false;
            }

            return SampleScreenPixelAt(point.X, point.Y, announce);
        }
        catch (Exception ex)
        {
            _log.Error("Sample cursor pixel", ex);
            if (announce) _status.Set("Screen pixel sample failed.", StatusKind.Warning);
            return false;
        }
    }

    /// <summary>
    /// Samples a pixel from the whole virtual screen (negative coordinates for monitors left of or
    /// above the primary are valid). Coordinates are physical pixels.
    /// </summary>
    public bool SampleScreenPixelAt(int x, int y, bool announce = true)
    {
        try
        {
            var colorRef = _screen.ReadColorRef(x, y);
            if (!ColorLogic.TryDecodeColorRef(colorRef, out var r, out var g, out var b))
            {
                if (announce) _status.Set($"Could not read the pixel at {x},{y}.", StatusKind.Warning);
                return false;
            }

            SetColor(r, g, b);
            AddToHistory();
            if (announce) _status.Set($"Sampled {CanonicalHex} at {x},{y}.", StatusKind.Success);
            return true;
        }
        catch (Exception ex)
        {
            _log.Error("Sample screen pixel", ex);
            if (announce) _status.Set("Screen pixel sample failed.", StatusKind.Warning);
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopy))] private void CopyHex() => Copy(CanonicalHex, "HEX copied.");
    [RelayCommand(CanExecute = nameof(CanCopy))] private void CopyRgb() => Copy(Rgb, "RGB copied.");
    [RelayCommand(CanExecute = nameof(CanCopy))] private void CopyHsl() => Copy(Hsl, "HSL copied.");

    [RelayCommand]
    private void SelectHistory(ColorHistoryEntry? entry)
    {
        if (entry is null || !ColorLogic.TryParseHex(entry.Hex, out var r, out var g, out var b)) return;
        SetColor(r, g, b);
        AddToHistory();
        _status.Set($"Color set to {CanonicalHex}.", StatusKind.Info);
    }

    [RelayCommand]
    private void ClearHistory()
    {
        _pendingSample?.Cancel();
        History.Clear();
        OnPropertyChanged(nameof(HasHistory));
    }

    private void AddToHistory()
    {
        var hex = CanonicalHex;
        var hexes = History.Select(h => h.Hex).ToList();
        if (!ColorLogic.PushHistory(hexes, hex)) return;

        History.Clear();
        foreach (var h in hexes)
        {
            ColorLogic.TryParseHex(h, out var r, out var g, out var b);
            var brush = new SolidColorBrush(MediaColor.FromRgb((byte)r, (byte)g, (byte)b));
            brush.Freeze();
            History.Add(new ColorHistoryEntry { Hex = h, Brush = brush });
        }
        OnPropertyChanged(nameof(HasHistory));
    }

    private void SetColor(int red, int green, int blue, Input editing = Input.None)
    {
        _pendingSample?.Cancel();
        HasPendingEdit = editing != Input.None;
        _updating = true;
        try
        {
            Red = ColorLogic.Clamp(red);
            Green = ColorLogic.Clamp(green);
            Blue = ColorLogic.Clamp(blue);
            // Preserve the active text and caret, especially at 3 or 4 digits of a longer HEX value.
            if (editing != Input.Hex) Hex = CanonicalHex;
            IsHexValid = true;
            if (editing != Input.Channels)
            {
                RedText = Red.ToString(CultureInfo.InvariantCulture);
                GreenText = Green.ToString(CultureInfo.InvariantCulture);
                BlueText = Blue.ToString(CultureInfo.InvariantCulture);
            }
            if (editing != Input.Rgb) Rgb = ColorLogic.FormatRgb(Red, Green, Blue);
            if (editing != Input.Hsl) Hsl = ColorLogic.FormatHsl(Red, Green, Blue);
            InputError = string.Empty;
            var brush = new SolidColorBrush(MediaColor.FromRgb((byte)Red, (byte)Green, (byte)Blue));
            brush.Freeze();
            SwatchBrush = brush;
            OnPropertyChanged(nameof(CanonicalHex));
        }
        finally
        {
            _updating = false;
        }
    }

    private void Copy(string text, string message)
    {
        if (!CanCopy) return;
        if (ClipboardService.TrySetText(text))
            _status.Set(message, StatusKind.Success);
        else
            _status.Set("Could not copy color (clipboard is busy). Try again.", StatusKind.Warning);
    }

    private static IWin32Window? TryGetShellOwner()
    {
        try
        {
            var window = System.Windows.Application.Current?.MainWindow;
            if (window is null || !window.IsVisible) return null;
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            return handle == IntPtr.Zero ? null : new HandleOwner(handle);
        }
        catch
        {
            return null;
        }
    }

    private sealed class HandleOwner(IntPtr handle) : IWin32Window
    {
        public IntPtr Handle { get; } = handle;
    }

    internal sealed class ScreenPickSession(ColorPickerViewModel picker, Func<Task> clearOverlay, Action finish)
    {
        private bool _finished;
        public bool IsSampling { get; private set; }

        public async Task PickAsync()
        {
            if (_finished || IsSampling) return;
            // Hide deactivates the overlay synchronously. Only a loss of focus before the click cancels.
            IsSampling = true;
            try
            {
                var point = picker._screen.ClickPosition();
                picker._pendingSample = this;
                await clearOverlay();
                if (_finished) return;
                picker._pendingSample = null;
                picker.SampleScreenPixelAt(point.X, point.Y);
            }
            catch (Exception ex)
            {
                picker._log.Error("ColorPicker sample", ex);
                if (!_finished) picker._status.Set("Screen pixel sample failed.", StatusKind.Warning);
            }
            finally
            {
                Finish();
            }
        }

        public void Cancel()
        {
            if (_finished) return;
            picker._status.Set("Screen pick cancelled.");
            Finish();
        }

        private void Finish()
        {
            if (_finished) return;
            _finished = true;
            if (picker._pendingSample == this) picker._pendingSample = null;
            finish();
        }
    }
}
