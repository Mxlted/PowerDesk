using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using PowerDesk.Modules.StartupPilot.ViewModels;
using PowerDesk.Modules.WindowSizer.ViewModels;
using UserControl = System.Windows.Controls.UserControl;
using Button = System.Windows.Controls.Button;
using Border = System.Windows.Controls.Border;

namespace PowerDesk.Views;

public partial class DashboardPage : UserControl
{
    public DashboardPage()
    {
        InitializeComponent();

        var app = App.Instance;
        var cards = app.Modules.Modules.Select(m => new ToolCardData
        {
            Id = m.Id,
            DisplayName = m.DisplayName,
            Description = m.Description,
            IconGeometry = m.IconGeometry,
            NeedsAdminBadge = m.RequiresAdminForFullControl && !app.Permissions.IsAdministrator,
        }).ToList();
        ToolCards.ItemsSource = cards;
        RecentList.ItemsSource = app.RecentActions.Items;
        AdminPill.Visibility = app.Permissions.IsAdministrator ? Visibility.Visible : Visibility.Collapsed;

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
        ClearRecentButton.IsEnabled = any;
    }

    private void OnStatsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WindowSizerViewModel.LastWindowCount) or nameof(WindowSizerViewModel.ActiveHotkeyCount)
            or nameof(StartupPilotViewModel.StartupEntryCount) or nameof(StartupPilotViewModel.OrphanCount)
            or nameof(StartupPilotViewModel.ScanWarning))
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
    }

    private void OpenTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id)
            App.Instance.Shell?.NavigateTo(id);
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // The Open button handles its own click; only treat clicks on the card body as navigation.
        if (e.OriginalSource is DependencyObject src && FindAncestor<Button>(src) is not null) return;
        if (sender is Border card && card.Tag is string id)
            App.Instance.Shell?.NavigateTo(id);
    }

    private void ClearRecent_Click(object sender, RoutedEventArgs e)
        => App.Instance.RecentActions.Clear();

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var cur = start;
        while (cur is not null)
        {
            if (cur is T t) return t;
            cur = System.Windows.Media.VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }
}

public sealed class ToolCardData
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string IconGeometry { get; set; } = string.Empty;
    public bool NeedsAdminBadge { get; set; }
}
