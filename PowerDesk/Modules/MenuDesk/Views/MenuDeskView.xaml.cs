using System;
using System.Threading.Tasks;
using System.Windows;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.MenuDesk.ViewModels;
using UserControl = System.Windows.Controls.UserControl;
using ContextMenuEventArgs = System.Windows.Controls.ContextMenuEventArgs;
using DataGrid = System.Windows.Controls.DataGrid;
using DataGridRow = System.Windows.Controls.DataGridRow;
using DependencyObject = System.Windows.DependencyObject;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using VisualTreeHelper = System.Windows.Media.VisualTreeHelper;

namespace PowerDesk.Modules.MenuDesk.Views;

public partial class MenuDeskView : UserControl
{
    private readonly MenuDeskViewModel _vm;
    private MenuEntry? _menuEntry;

    public MenuDeskView(MenuDeskViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Loaded += (_, _) => Run(_vm.ShowAsync());
    }

    /// <summary>
    /// Awaits view-model work from an <c>async void</c> handler. The view model already reports failures through the
    /// status bar; this keeps anything unexpected from escaping as an unobserved exception that would crash the app.
    /// </summary>
    private static async void Run(Task work)
    {
        try { await work; }
        catch (Exception ex) { App.Instance?.Logger?.Error("MenuDesk view", ex); }
    }

    // Queued, because a screen reader that flips the switch waits for it to return, and a prompt would hold it up.
    private void EntryToggle_Requested(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MenuEntry entry }) Dispatcher.InvokeAsync(() => Run(_vm.ToggleAsync(entry)));
    }

    private void PlaceToggle_Requested(object? sender, EventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MenuPlacement placement }) Dispatcher.InvokeAsync(() => Run(_vm.TogglePlaceAsync(placement)));
    }

    // The menu acts on the row it opens on. With several rows selected, Details can show another one.
    private void DataGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e) =>
        _menuEntry = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject)?.Item as MenuEntry ?? _vm.SelectedEntry;

    private void ToggleMenu_Click(object sender, RoutedEventArgs e) => Run(_vm.ToggleAsync(_menuEntry));
    private void OpenLocationMenu_Click(object sender, RoutedEventArgs e) => _vm.OpenFileLocation(_menuEntry);
    private void CopyDetailsMenu_Click(object sender, RoutedEventArgs e) => _vm.CopyDetails(_menuEntry);

    private void OpenLocation_Click(object sender, RoutedEventArgs e) => _vm.OpenFileLocation(_vm.SelectedEntry);
    private void CopyDetails_Click(object sender, RoutedEventArgs e) => _vm.CopyDetails(_vm.SelectedEntry);

    private void BulkOn_Click(object sender, RoutedEventArgs e)  => Run(_vm.TurnOnAsync(EntriesGrid.SelectedItems));
    private void BulkOff_Click(object sender, RoutedEventArgs e) => Run(_vm.TurnOffAsync(EntriesGrid.SelectedItems));

    private void DataGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid) return;
        var row = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row is null) return;

        row.Focus();
        // Keep an existing multi-selection when right-clicking inside it; otherwise select just this row.
        if (!row.IsSelected)
            grid.SelectedItem = row.Item;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T parent) return parent;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }
}
