using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PowerDesk.Modules.MenuDesk.Models;
using PowerDesk.Modules.MenuDesk.ViewModels;
using UserControl = System.Windows.Controls.UserControl;
using ContextMenuEventArgs = System.Windows.Controls.ContextMenuEventArgs;
using DataGrid = System.Windows.Controls.DataGrid;
using DataGridRow = System.Windows.Controls.DataGridRow;

namespace PowerDesk.Modules.MenuDesk.Views;

public partial class MenuDeskView : UserControl
{
    private readonly MenuDeskViewModel _vm;
    private MenuEntry? _menuEntry;
    /// <summary>What had the keyboard focus when the work area was disabled, what it was about, and which row was selected.</summary>
    private (FrameworkElement Element, object? About, int Row)? _focused;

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
    private void DeleteMenu_Click(object sender, RoutedEventArgs e) => Run(_vm.DeleteAsync(_menuEntry));

    private void OpenLocation_Click(object sender, RoutedEventArgs e) => _vm.OpenFileLocation(_vm.SelectedEntry);
    private void CopyDetails_Click(object sender, RoutedEventArgs e) => _vm.CopyDetails(_vm.SelectedEntry);
    private void Delete_Click(object sender, RoutedEventArgs e) => Run(_vm.DeleteAsync(_vm.SelectedEntry));

    private void BulkOn_Click(object sender, RoutedEventArgs e)  => Run(_vm.TurnOnAsync(EntriesGrid.SelectedItems));
    private void BulkOff_Click(object sender, RoutedEventArgs e) => Run(_vm.TurnOffAsync(EntriesGrid.SelectedItems));
    private void BulkDelete_Click(object sender, RoutedEventArgs e) => Run(_vm.DeleteAsync(EntriesGrid.SelectedItems));

    // Disabling this area while a change runs takes the keyboard focus from it. Give it back, so that the keyboard can go on from there.
    private void WorkArea_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (WorkArea.IsEnabled) Dispatcher.InvokeAsync(ReturnFocus, DispatcherPriority.Input);
        else if (WorkArea.IsKeyboardFocusWithin && Keyboard.FocusedElement is FrameworkElement element)
            _focused = (element, element.DataContext, EntriesGrid.SelectedIndex);
    }

    private void ReturnFocus()
    {
        if (_focused is not { } last || !WorkArea.IsEnabled) return; // Disabled again already, as when a scan follows the change.
        _focused = null;
        var elsewhere = Keyboard.FocusedElement is Visual focused && !focused.IsAncestorOf(WorkArea);
        if (elsewhere || Window.GetWindow(this)?.IsActive != true) return;

        // The list reuses its cells for other entries.
        var isSame = last.Element.DataContext == last.About || !EntriesGrid.IsAncestorOf(last.Element);
        if (isSame && last.Element.IsVisible && last.Element.Focus() || EntriesGrid.Items.Count == 0) return;

        // Go to the selected entry. After a deletion, that is the one that took its place.
        var item = EntriesGrid.SelectedItem ?? EntriesGrid.Items[Math.Clamp(last.Row, 0, EntriesGrid.Items.Count - 1)];
        EntriesGrid.ScrollIntoView(item);
        EntriesGrid.UpdateLayout();
        (EntriesGrid.ItemContainerGenerator.ContainerFromItem(item) as DataGridRow)?.MoveFocus(new(FocusNavigationDirection.First));
    }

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
