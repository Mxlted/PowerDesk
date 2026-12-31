using System.ComponentModel;
using System.Threading.Tasks;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.MenuDesk.ViewModels;
using PowerDesk.Modules.MenuDesk.Views;
using UserControl = System.Windows.Controls.UserControl;

namespace PowerDesk.Modules.MenuDesk;

public sealed class MenuDeskModule(
    ILogger log,
    JsonStorageService storage,
    StatusService status,
    RecentActionsService recent,
    IconService icons,
    PermissionService permissions,
    IConfirmationService confirm) : IPowerDeskModule
{
    public string Id => "MenuDesk";
    public string DisplayName => "MenuDesk";
    public string Description => "Choose what appears when you right-click in Explorer.";
    public string SearchKeywords => "context menu manager right click shell extension show more options remove delete hide clean up declutter entries handler";
    public string IconGeometry => "F1 M 3,3 H 21 V 21 H 3 Z M 5,5 V 19 H 19 V 5 Z M 7,8 H 17 V 10 H 7 Z M 7,11 H 17 V 13 H 7 Z M 7,14 H 13 V 16 H 7 Z";
    // Only for deleting entries that are registered for every user.
    public bool RequiresAdminForFullControl => true;

    public MenuDeskViewModel ViewModel { get; } = new(log, storage, status, recent, icons, permissions, confirm);

    public UserControl CreateView() => new MenuDeskView(ViewModel);

    public Task InitializeAsync() => ViewModel.InitializeAsync();
    public string? StartupWarning => ViewModel.ScanWarning ?? ViewModel.SettingsWarning;
    public INotifyPropertyChanged StartupWarningSource => ViewModel;
    public bool IsApplyingChanges => ViewModel.IsApplying;
    public Task ShutdownAsync(bool persist) => ViewModel.ShutdownAsync(persist);
}
