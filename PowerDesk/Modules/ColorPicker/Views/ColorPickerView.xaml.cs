using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using PowerDesk.Core.Services;
using PowerDesk.Modules.ColorPicker.ViewModels;
using Cursors = System.Windows.Input.Cursors;
using Grid = System.Windows.Controls.Grid;
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MediaColor = System.Windows.Media.Color;
using PhysicalPixelScope = PowerDesk.Modules.WindowSizer.Services.NativeMethods.PhysicalPixelScope;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using ScreenPickSession = PowerDesk.Modules.ColorPicker.ViewModels.ColorPickerViewModel.ScreenPickSession;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;
using Window = System.Windows.Window;
using WindowState = System.Windows.WindowState;

namespace PowerDesk.Modules.ColorPicker.Views;

public partial class ColorPickerView : UserControl
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int WmDpiChanged = 0x02E0;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private readonly ColorPickerViewModel _vm;
    private ScreenPickSession? _pick;

    public ColorPickerView(ColorPickerViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Unloaded += (_, _) => _pick?.Cancel();
    }

    private void ColorInput_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_vm.HasPendingEdit && _vm.CanCopy)
            _vm.CommitHexCommand.Execute(null);
    }

    private void ColorInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        // Push the pending text through the binding before committing.
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        _vm.CommitHexCommand.Execute(null);
        e.Handled = true;
    }

    private void PickScreen_Click(object sender, RoutedEventArgs e)
    {
        if (_pick is not null)
        {
            _pick.Cancel();
            return;
        }

        try
        {
            StartPick();
        }
        catch (Exception ex)
        {
            _pick?.Cancel();
            App.Instance.Logger.Error("ColorPicker pick mode", ex);
            App.Instance.Status.Set("Could not start pick mode.", StatusKind.Warning);
        }
    }

    private void StartPick()
    {
        if (Window.GetWindow(this) is not { } owner) return;
        var minimizeOwner = ConfirmPickMode(owner);
        if (minimizeOwner is null || !IsLoaded || !owner.IsVisible) return;

        var previousState = owner.WindowState;
        var showInTaskbar = owner.ShowInTaskbar;
        var restoreOwner = minimizeOwner.Value && previousState != WindowState.Minimized;
        var restoreFocus = true;
        var overlay = CreateOverlay();
        var closed = false;

        void OwnerClosed(object? sender, EventArgs e)
        {
            restoreOwner = false;
            _pick?.Cancel();
        }

        void Finish()
        {
            _pick = null;
            owner.Closed -= OwnerClosed;
            try
            {
                if (!closed) overlay.Close();
            }
            catch (Exception ex)
            {
                App.Instance.Logger.Error("ColorPicker overlay close", ex);
            }

            if (!restoreOwner || owner.Dispatcher.HasShutdownStarted || owner.WindowState != WindowState.Minimized) return;
            try
            {
                // The shell removes its taskbar button on minimize-to-tray. A background
                // restore can skip StateChanged, so put the button back before showing it.
                owner.ShowInTaskbar = showInTaskbar;
                RestoreOwner(owner, previousState, restoreFocus);
            }
            catch (Exception ex)
            {
                App.Instance.Logger.Error("ColorPicker restore owner", ex);
            }
        }

        Task ClearOverlay()
        {
            overlay.Hide();
            // Let the compositor remove the overlay before reading the pixel underneath.
            return Task.Delay(75);
        }

        var session = new ScreenPickSession(_vm, ClearOverlay, Finish);
        overlay.PreviewMouseLeftButtonDown += async (_, args) => { args.Handled = true; await session.PickAsync(); };
        overlay.PreviewMouseRightButtonDown += (_, args) => { args.Handled = true; session.Cancel(); };
        overlay.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            session.Cancel();
        };
        overlay.Deactivated += (_, _) =>
        {
            if (session.IsSampling || closed || _pick != session) return;
            restoreFocus = false;
            // Closing inside WM_ACTIVATE can interrupt activation of the next window.
            Dispatcher.InvokeAsync(session.Cancel);
        };
        overlay.Closed += (_, _) =>
        {
            closed = true;
            session.Cancel();
        };

        _pick = session;
        owner.Closed += OwnerClosed;
        App.Instance.Status.Set("Left-click to sample a pixel. Right-click or press Esc to cancel.");
        if (restoreOwner) owner.WindowState = WindowState.Minimized;

        // Create and size the overlay in the same physical coordinate space as the click and pixel read.
        using var dpi = PhysicalPixelScope.Enter();
        var handle = new WindowInteropHelper(overlay).EnsureHandle();
        HwndSource.FromHwnd(handle)?.AddHook(SuppressDpiChange);
        if (!CoverVirtualScreen(handle))
            throw new InvalidOperationException("Could not cover the virtual desktop.");
        overlay.Show();
        if (_pick != session) return;
        if (!overlay.IsActive && !overlay.Activate())
            throw new InvalidOperationException("Could not activate the screen picker.");
        overlay.Focus();
    }

    private static void RestoreOwner(Window owner, WindowState previousState, bool restoreFocus)
    {
        if (restoreFocus)
        {
            owner.WindowState = previousState;
            if (!owner.IsVisible) owner.Show();
            owner.Activate();
            return;
        }

        // Maximizing activates a WPF window. On a switch to another app, show the shell
        // in the background and finish maximizing only when the user returns to it.
        var activate = owner.ShowActivated;
        try
        {
            owner.ShowActivated = false;
            if (previousState == WindowState.Maximized && owner.IsVisible) owner.Hide();
            owner.WindowState = WindowState.Normal;
            if (!owner.IsVisible) owner.Show();
            if (previousState == WindowState.Maximized) owner.Activated += RestoreMaximized;
        }
        finally { owner.ShowActivated = activate; }
    }

    private static void RestoreMaximized(object? sender, EventArgs args)
    {
        if (sender is not Window owner) return;
        owner.Activated -= RestoreMaximized;
        if (owner.WindowState == WindowState.Normal) owner.WindowState = WindowState.Maximized;
    }

    private static Window CreateOverlay()
    {
        var transparent = new SolidColorBrush(MediaColor.FromArgb(1, 0, 0, 0));
        transparent.Freeze();
        return new Window
        {
            Title = "Pick a screen pixel",
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
            WindowStyle = System.Windows.WindowStyle.None,
            ResizeMode = System.Windows.ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = transparent,
            ShowInTaskbar = false,
            Topmost = true,
            Cursor = Cursors.Cross,
            Focusable = true,
            Content = new Grid { Background = transparent },
        };
    }

    private static bool CoverVirtualScreen(IntPtr handle)
    {
        using var dpi = PhysicalPixelScope.Enter();
        var x = GetSystemMetrics(SmXVirtualScreen);
        var y = GetSystemMetrics(SmYVirtualScreen);
        var w = GetSystemMetrics(SmCxVirtualScreen);
        var h = GetSystemMetrics(SmCyVirtualScreen);
        return w > 0 && h > 0 && SetWindowPos(handle, IntPtr.Zero, x, y, w, h, SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>
    /// A window spanning monitors with different DPI receives WM_DPICHANGED with a suggested rect
    /// that would shrink or grow it to one monitor. The overlay has no scalable content, so swallow it.
    /// </summary>
    private static IntPtr SuppressDpiChange(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDpiChanged)
        {
            handled = true;
            CoverVirtualScreen(hwnd);
        }
        return IntPtr.Zero;
    }

    private static bool? ConfirmPickMode(Window owner)
    {
        var dialog = new ColorPickModeDialog { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.MinimizePowerDesk : null;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
