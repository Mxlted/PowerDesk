using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using PowerDesk.Core.Models;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using UserControl = System.Windows.Controls.UserControl;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace PowerDesk.Views;

public partial class SettingsPage : UserControl
{
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        var app = App.Instance;

        foreach (ComboBoxItem item in ThemeBox.Items)
            if ((string)item.Tag == app.Settings.Theme.ToString())
                ThemeBox.SelectedItem = item;
        if (ThemeBox.SelectedItem is null) ThemeBox.SelectedIndex = 0;

        StartMinimizedBox.IsChecked = app.Settings.StartMinimized;
        TrayOnCloseBox.IsChecked = app.Settings.MinimizeToTrayOnClose;
        if (!app.Tray.IsAvailable)
        {
            TrayWarning.Text = App.TrayWarning;
            TrayWarning.Visibility = Visibility.Visible;
        }
        RunAtStartupBox.DataContext = app.Settings;
        Loaded += (_, _) => RefreshStartupBox();
        GlobalHotkeysBox.IsChecked = app.Settings.GlobalHotkeysEnabled;
        LogPathRun.Text = app.Logger.LogFilePath;
        _loading = false;
    }

    private async void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (ThemeBox.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<AppTheme>(tag, out var theme))
        {
            var previous = App.Instance.Settings.Theme;
            App.Instance.ThemeService.Apply(theme);
            App.Instance.Settings.Theme = theme;
            if (!await App.Instance.SaveSettingsAsync())
            {
                App.Instance.Settings.Theme = previous;
                App.Instance.ThemeService.Apply(previous);
                _loading = true;
                foreach (ComboBoxItem themeItem in ThemeBox.Items)
                    if ((string)themeItem.Tag == previous.ToString())
                        ThemeBox.SelectedItem = themeItem;
                _loading = false;
                App.Instance.Status.Set("Could not save theme setting.", StatusKind.Error);
            }
        }
    }

    private async void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var app = App.Instance;
        var previousStartMinimized = app.Settings.StartMinimized;
        var previousTrayOnClose = app.Settings.MinimizeToTrayOnClose;
        app.Settings.StartMinimized = StartMinimizedBox.IsChecked == true;
        app.Settings.MinimizeToTrayOnClose = TrayOnCloseBox.IsChecked == true;
        if (!await app.SaveSettingsAsync())
        {
            app.Settings.StartMinimized = previousStartMinimized;
            app.Settings.MinimizeToTrayOnClose = previousTrayOnClose;
            _loading = true;
            StartMinimizedBox.IsChecked = previousStartMinimized;
            TrayOnCloseBox.IsChecked = previousTrayOnClose;
            _loading = false;
            app.Status.Set("Could not save behavior setting.", StatusKind.Error);
        }
    }

    private void RefreshStartupBox()
    {
        var app = App.Instance;
        try { app.Settings.RunAtWindowsStartup = StartupRegistration.IsEnabled(); }
        catch (Exception ex)
        {
            app.Logger.Warn($"Read startup registration: {ex.Message}");
            app.Status.Set("Could not check the Windows startup entry.", StatusKind.Warning);
        }
    }

    private async void RunAtStartup_Requested(object? sender, EventArgs e)
    {
        var app = App.Instance;
        var pilot = app.StartupPilotModule?.ViewModel;
        if (pilot?.IsApplying == true)
        {
            app.Status.Set("Wait for StartupPilot to finish before changing this setting.", StatusKind.Warning);
            return;
        }

        var previous = app.Settings.RunAtWindowsStartup;
        var enable = !previous;
        RunAtStartupBox.IsEnabled = false;
        try
        {
            var changedExternally = StartupRegistration.IsEnabled() != previous;
            if (!changedExternally)
            {
                StartupRegistration.SetEnabled(enable);
                if (StartupRegistration.IsEnabled() != enable)
                    throw new InvalidOperationException("Windows did not confirm the startup change.");
            }

            app.Settings.RunAtWindowsStartup = enable;
            var saved = await app.SaveSettingsAsync();
            if (!saved && !changedExternally && StartupRegistration.IsEnabled() == enable)
                StartupRegistration.SetEnabled(previous);
            if (pilot is { HasScan: true } or { IsScanning: true })
                await pilot.RescanAsync();

            if (!saved)
                app.Status.Set("Could not persist startup change.", StatusKind.Error);
            else if (changedExternally)
                app.Status.Set("The Windows startup entry changed elsewhere. The switch has been refreshed.", StatusKind.Warning);
            else
                app.Status.Set(enable ? "PowerDesk will start with Windows." : "Removed from Windows startup.", StatusKind.Success);
        }
        catch (Exception ex)
        {
            app.Logger.Error("Toggle startup", ex);
            app.Status.Set("Could not update Windows startup entry.", StatusKind.Error);
        }
        finally
        {
            RefreshStartupBox();
            RunAtStartupBox.IsEnabled = true;
        }
    }

    private async void GlobalHotkeys_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var app = App.Instance;
        var previous = app.Settings.GlobalHotkeysEnabled;
        app.Settings.GlobalHotkeysEnabled = GlobalHotkeysBox.IsChecked == true;
        if (!await app.SaveSettingsAsync())
        {
            app.Settings.GlobalHotkeysEnabled = previous;
            _loading = true; GlobalHotkeysBox.IsChecked = previous; _loading = false;
            app.WindowSizerModule?.ViewModel?.RefreshHotkeyRegistrations();
            app.Status.Set("Could not save hotkey setting.", StatusKind.Error);
            return;
        }
        app.Status.Set(app.Settings.GlobalHotkeysEnabled ? "Global hotkeys enabled." : "Global hotkeys disabled.", StatusKind.Info);
        app.WindowSizerModule?.ViewModel.RefreshHotkeyRegistrations();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo { FileName = PathService.Root, UseShellExecute = true }); }
        catch (Exception ex) { App.Instance.Logger.Error("Open folder", ex); }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo { FileName = App.Instance.Logger.LogFilePath, UseShellExecute = true }); }
        catch (Exception ex) { App.Instance.Logger.Error("Open log", ex); }
    }

    private void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"powerdesk-log-{DateTime.Now:yyyyMMdd-HHmmss}.log",
                Filter = "Log files (*.log)|*.log|All files|*.*",
            };
            if (dlg.ShowDialog() == true)
            {
                File.Copy(App.Instance.Logger.LogFilePath, dlg.FileName, overwrite: true);
                App.Instance.Status.Set("Log exported.", StatusKind.Success);
            }
        }
        catch (Exception ex)
        {
            App.Instance.Logger.Error("Export logs", ex);
            App.Instance.Status.Set("Could not export logs.", StatusKind.Error);
        }
    }

    private void ResetData_Click(object sender, RoutedEventArgs e)
    {
        var app = App.Instance;
        var owner = Window.GetWindow(this) ?? app.Shell!;
        if (MessageBox.Show(owner,
            "This permanently deletes every file in the PowerDesk data folder, including settings, " +
            "presets, backups, history and logs. It also removes PowerDesk from Windows startup.\n\n" +
            "PowerDesk will restart with default settings. Continue?",
            "Reset PowerDesk data", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
            MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

        var result = RunAtStartupBox.IsEnabled
            ? app.ResetData()
            : new ResetResult(ResetState.Blocked, "Wait for the Windows startup setting to finish saving.");
        if (!result.MustExit)
        {
            RefreshStartupBox();
            ResetWarning.Text = result.Message;
            ResetWarning.Visibility = Visibility.Visible;
            app.Status.Set(result.Message, StatusKind.Error);
            return;
        }

        if (result.State == ResetState.Incomplete)
            MessageBox.Show(owner, result.Message + "\n\nPowerDesk will close to avoid restoring deleted data. " +
                "Check the data folder before trying again.", "Reset incomplete", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (app.RelaunchSelf(elevated: false) != RelaunchResult.Started)
            MessageBox.Show(owner, "Local data was reset, but PowerDesk could not restart. " +
                "Open PowerDesk again to load defaults.", "Restart required", MessageBoxButton.OK, MessageBoxImage.Warning);
        app.Shell?.ForceClose();
    }

    private void RelaunchAdmin_Click(object sender, RoutedEventArgs e)
        => App.Instance.Permissions.RequestElevation(App.Instance.Status);
}
