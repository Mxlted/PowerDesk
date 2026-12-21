using System.Threading.Tasks;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.HostProfiles.ViewModels;
using PowerDesk.Modules.HostProfiles.Views;
using UserControl = System.Windows.Controls.UserControl;

namespace PowerDesk.Modules.HostProfiles;

public sealed class HostProfilesModule(
    ILogger log,
    JsonStorageService storage,
    StatusService status,
    RecentActionsService recent,
    PermissionService permissions,
    IConfirmationService confirm) : IPowerDeskModule
{
    public string Id => "HostProfiles";
    public string DisplayName => "HostProfiles";
    public string Description => "Edit hosts profiles and preview changes before applying.";
    public string SearchKeywords => "hosts file mappings domain profiles import export backup admin manage backups";
    // Filled 24x24 geometry (nonzero rule; holes wind the opposite way). Both the sidebar and the dashboard
    // render this with Fill only, so open stroke paths would be invisible or collapse into solid blobs.
    public string IconGeometry => "F1 M 5,2 H 14 L 19,7 V 22 H 5 Z M 7,4 V 20 H 17 V 9 H 12 V 4 Z M 9,12 H 15 V 14 H 9 Z M 9,16 H 15 V 18 H 9 Z";
    public bool RequiresAdminForFullControl => true;

    public HostProfilesViewModel ViewModel { get; } = new(log, storage, status, recent, permissions, confirm);

    public UserControl CreateView() => new HostProfilesView(ViewModel);

    public Task InitializeAsync() => ViewModel.InitializeAsync();
    public string? StartupWarning => ViewModel.ReloadNotice;
    public System.ComponentModel.INotifyPropertyChanged StartupWarningSource => ViewModel;
    public bool IsApplyingChanges => ViewModel.IsApplying;
    public Task ShutdownAsync(bool persist) => persist ? ViewModel.ShutdownAsync() : Task.CompletedTask;
}
