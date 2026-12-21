using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using CommunityToolkit.Mvvm.Input;
using PowerDesk.Core.Models;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Services;
using PowerDesk.Views;
using UserControl = System.Windows.Controls.UserControl;
using RadioButton = System.Windows.Controls.RadioButton;
using Shape = System.Windows.Shapes.Shape;
using MediaColor = System.Windows.Media.Color;

namespace PowerDesk;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, UserControl> _pages = new();
    private readonly ToolNavigation _navigation = App.Instance.Navigation;
    private string? _currentPage;

    private bool _forceClose;
    private bool _trayHintShown;
    public void ForceClose() { _forceClose = true; Close(); }

    // Keyboard shortcuts (bound from MainWindow.xaml; DataContext is the window itself).
    public ICommand FocusSearchCommand { get; }
    public ICommand GoDashboardCommand { get; }
    public ICommand GoSettingsCommand { get; }

    public MainWindow()
    {
        InitializeComponent();

        FocusSearchCommand = new RelayCommand(() => { SearchBox.Focus(); SearchBox.SelectAll(); });
        GoDashboardCommand = new RelayCommand(() => SelectNav("Dashboard"));
        GoSettingsCommand = new RelayCommand(() => SelectNav("Settings"));
        DataContext = this;

        RestorePlacement();
        SourceInitialized += (_, _) => ApplyNativeTitleBarTheme();
        App.Instance.ThemeService.ThemeChanged += (_, _) => ApplyNativeTitleBarTheme();

        StateChanged += (_, _) =>
        {
            var app = App.Instance;
            if (WindowState == WindowState.Minimized && app.CanHideInTray)
            {
                Hide();
                ShowInTaskbar = false;
            }
            else if (WindowState != WindowState.Minimized && !ShowInTaskbar)
            {
                ShowInTaskbar = true;
            }
            NotifyShellVisibility();
        };
        IsVisibleChanged += (_, _) => NotifyShellVisibility();
        Closing += (_, e) =>
        {
            var app = App.Instance;
            SavePlacement();
            if (_forceClose) return;
            if (app.CanHideInTray)
            {
                e.Cancel = true;
                Hide();
                ShowInTaskbar = false;
                // Only nag once per session; after that the user knows where the app went.
                if (!_trayHintShown)
                {
                    _trayHintShown = true;
                    app.Tray?.ShowBalloon("PowerDesk is still running", "Right-click the tray icon to exit.");
                }
            }
        };

        var app = App.Instance;

        // Status bar binding
        app.Status.PropertyChanged += OnStatusChanged;
        RefreshStatus();

        // Admin badge
        AdminBadge.Text = app.Permissions.IsAdministrator ? "Administrator" : string.Empty;

        ModuleNavList.ItemsSource = _navigation.Results;
        SelectNav(app.Settings.LastPage);
    }

    /// <summary>Tells WindowSizer whether anyone can see the shell, so it can pause or resume auto-refresh.</summary>
    private void NotifyShellVisibility()
        => App.Instance.WindowSizerModule?.ViewModel?.OnShellVisibilityChanged(WindowState != WindowState.Minimized && IsVisible);

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e) => RefreshStatus();

    internal void CompleteToolStartup(string id)
    {
        if (_currentPage == id) SelectNav(id, reveal: false);
    }

    internal void ShowSettingsWarning(string files)
    {
        SettingsWarning.Text = $"PowerDesk couldn't load {files} safely. Saving to these files is paused. " +
            "Choose Settings → Open settings folder. Exit PowerDesk, repair or move the affected files, then restart.";
        SettingsWarning.Visibility = Visibility.Visible;
    }

    private void RefreshStatus()
    {
        var app = App.Instance;
        if (StatusText.Text != app.Status.Message)
        {
            StatusText.Text = app.Status.Message;
            Announce(StatusText);
        }
        var key = app.Status.Kind switch
        {
            StatusKind.Success => "SuccessBrush",
            StatusKind.Warning => "WarningBrush",
            StatusKind.Error   => "DangerBrush",
            _                  => "InfoBrush",
        };
        StatusDot.SetResourceReference(Shape.FillProperty, key);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string id } && id != _currentPage)
            SelectNav(id);
    }

    private void SelectNav(string id, bool reveal = true)
    {
        var app = App.Instance;
        var tool = _navigation.Find(id);
        var module = tool?.Module;
        if (module is null && id is not ("Settings" or "About")) id = "Dashboard";

        // Dashboard cards and tray commands can open a tool hidden by the current search.
        if (reveal && tool is not null && !_navigation.Results.Contains(tool))
            SearchBox.Clear();

        // An early click or a restored page must not accept edits before its settings have loaded.
        UserControl? page = null;
        if (tool is { CanOpen: false })
        {
            ToolMessage.Text = tool.State == ToolState.Loading
                ? $"Loading {tool.Module.DisplayName}…"
                : tool.StartupNote;
        }
        else if (!_pages.TryGetValue(id, out page))
        {
            try
            {
                page = id switch
                {
                    "Dashboard" => new DashboardPage(),
                    "Settings"  => new SettingsPage(),
                    "About"     => new AboutPage(),
                    _           => module!.CreateView(),
                };
                _pages.Add(id, page);
            }
            catch (Exception ex) when (module is not null)
            {
                app.Logger.Error($"Open tool: {id}", ex);
                app.Status.Set($"Could not open {module.DisplayName}. See the log in Settings.", StatusKind.Error);
                SelectNav("Dashboard");
                return;
            }
        }

        _currentPage = id;
        app.WindowSizerModule?.ViewModel.OnPageVisibilityChanged(page is not null && id == "WindowSizer");
        ToolMessage.Visibility = page is null ? Visibility.Visible : Visibility.Collapsed;
        ContentHost.Content = page;
        app.Settings.LastPage = id;
        NavDashboard.IsChecked = id == "Dashboard";
        NavSettings.IsChecked = id == "Settings";
        NavAbout.IsChecked = id == "About";
        _navigation.Select(id);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _navigation.Search(SearchBox.Text);
        ModuleNavList.ItemsSource = _navigation.Results;
        NoToolsFound.Visibility = _navigation.Results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DescribeSearchResults();
    }

    private void DescribeSearchResults()
    {
        var count = _navigation.Results.Count;
        var description = _navigation.Highlighted is { } match
            ? $"{match.Module.DisplayName}, {_navigation.HighlightedIndex + 1} of {count}"
            : count == 0 ? NoToolsFound.Text : $"{count} tools";
        AutomationProperties.SetItemStatus(SearchBox, description);
        Announce(SearchBox);
    }

    private static void Announce(FrameworkElement element)
    {
        if (element.IsLoaded && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(element)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnKeyDown(e);
        // After opening a search result the keyboard still belongs to the sidebar.
        // Leave keys inside the tool to its normal bindings, including the hotkey recorder.
        if (e.Handled || e.Key != Key.F5 || ContentHost.IsKeyboardFocusWithin ||
            ContentHost.Content is not UserControl page) return;

        var refresh = page.InputBindings.OfType<KeyBinding>().FirstOrDefault(b => b.Gesture.Matches(page, e));
        if (refresh?.Command?.CanExecute(refresh.CommandParameter) == true)
        {
            e.Handled = true;
            refresh.Command.Execute(refresh.CommandParameter);
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void SearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                SearchBox.Clear();
                break;
            case Key.Up:
            case Key.Down:
                _navigation.MoveHighlight(e.Key == Key.Down ? 1 : -1);
                DescribeSearchResults();
                if (_navigation.Highlighted is { } item &&
                    ModuleNavList.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container)
                    container.BringIntoView();
                break;
            case Key.Enter:
                var result = _navigation.Highlighted ?? _navigation.Results.FirstOrDefault();
                if (result is not null)
                {
                    SelectNav(result.Module.Id);
                    SearchBox.SelectAll();
                }
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    // ---- Window placement persistence ----

    private void RestorePlacement()
    {
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width));
        Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height));
        var p = App.Instance.Settings.Window;
        if (p is null) return;
        if (!p.IsUsable(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                        SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight,
                        MinWidth, MinHeight))
            return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = p.Left; Top = p.Top; Width = p.Width; Height = p.Height;
        if (p.Maximized) WindowState = WindowState.Maximized;
    }

    /// <summary>Captures the current window rectangle into settings. Also called by the shell on session end.</summary>
    internal void SavePlacement()
    {
        try
        {
            // RestoreBounds holds the normal-state rectangle even while maximized/minimized.
            var r = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth, ActualHeight)
                : RestoreBounds;
            if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) return;
            App.Instance.Settings.Window = new WindowPlacement
            {
                Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height,
                Maximized = WindowState == WindowState.Maximized,
            };
        }
        catch { /* placement persistence is best-effort */ }
    }

    public void NavigateTo(string id) => SelectNav(id);

    private void ApplyNativeTitleBarTheme()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var dark = App.Instance.ThemeService.Current != AppTheme.Light;
            var useDark = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));

            if (TryFindResource("SurfaceColor") is MediaColor captionColor)
            {
                var caption = ToColorRef(captionColor);
                _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
            }

            if (TryFindResource("TextPrimaryColor") is MediaColor textColor)
            {
                var text = ToColorRef(textColor);
                _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));
            }

            if (TryFindResource("DividerColor") is MediaColor borderColor)
            {
                var border = ToColorRef(borderColor);
                _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
            }
        }
        catch
        {
            // Native caption theming is best-effort and should never block the shell.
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
