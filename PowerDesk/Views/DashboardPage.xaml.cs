using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using PowerDesk.Modules.StartupPilot.ViewModels;
using PowerDesk.Modules.WindowSizer.ViewModels;
using UserControl = System.Windows.Controls.UserControl;
using Button = System.Windows.Controls.Button;

namespace PowerDesk.Views;

public partial class DashboardPage : UserControl
{
    public bool ShowAdminHint => !App.Instance.Permissions.IsAdministrator;

    public DashboardPage()
    {
        InitializeComponent();

        var app = App.Instance;
        ToolList.ItemsSource = app.Navigation.Tools;
        RecentList.ItemsSource = app.RecentActions.Items;
        AdminHint.Visibility = ShowAdminHint ? Visibility.Visible : Visibility.Collapsed;

        var windows = app.WindowSizerModule!.ViewModel;
        var startup = app.StartupPilotModule!.ViewModel;
        Loaded += (_, _) =>
        {
            app.RecentActions.Items.CollectionChanged += OnRecentChanged;
            windows.PropertyChanged += OnStatsChanged;
            startup.PropertyChanged += OnStatsChanged;
            RefreshStats();
            UpdateRecentEmptyState();
        };
        Unloaded += (_, _) =>
        {
            app.RecentActions.Items.CollectionChanged -= OnRecentChanged;
            windows.PropertyChanged -= OnStatsChanged;
            startup.PropertyChanged -= OnStatsChanged;
        };
    }

    private void OnRecentChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateRecentEmptyState();

    private void UpdateRecentEmptyState()
    {
        var any = App.Instance.RecentActions.Items.Count > 0;
        RecentEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        ClearRecentButton.Visibility = any ? Visibility.Visible : Visibility.Hidden;
    }

    private void OnStatsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WindowSizerViewModel.LastWindowCount) or nameof(WindowSizerViewModel.ActiveHotkeyCount)
            or nameof(StartupPilotViewModel.StartupEntryCount) or nameof(StartupPilotViewModel.OrphanCount)
            or nameof(StartupPilotViewModel.ScanWarning) or nameof(StartupPilotViewModel.HasScan))
            RefreshStats();
    }

    private void RefreshStats()
    {
        var windows = App.Instance.WindowSizerModule!.ViewModel;
        StatWindows.Text = windows.LastWindowCount?.ToString() ?? "—";
        StatHotkeys.Text = windows.ActiveHotkeyCount.ToString();
        var pilot = App.Instance.StartupPilotModule!.ViewModel;
        var complete = pilot.HasScan && pilot.ScanWarning is null;
        StatStartup.Text = complete ? pilot.StartupEntryCount.ToString() : "—";
        StatOrphans.Text = complete ? pilot.OrphanCount.ToString() : "—";
        StatStartup.ToolTip = StatOrphans.ToolTip = pilot.ScanWarning;
        SnapshotHint.Text = pilot.ScanWarning ?? (!complete
            ? "Run a full scan in StartupPilot to see startup counts."
            : windows.LastWindowCount is null ? "Open WindowSizer to refresh the window count." : "");
        SnapshotHint.Visibility = SnapshotHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id)
            App.Instance.Shell?.NavigateTo(id);
    }

    private void ClearRecent_Click(object sender, RoutedEventArgs e)
        => App.Instance.RecentActions.Clear();
}
