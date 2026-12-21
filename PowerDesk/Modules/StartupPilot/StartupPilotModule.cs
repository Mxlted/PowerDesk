using System.Threading.Tasks;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.StartupPilot.ViewModels;
using PowerDesk.Modules.StartupPilot.Views;
using UserControl = System.Windows.Controls.UserControl;

namespace PowerDesk.Modules.StartupPilot;

public sealed class StartupPilotModule(
    ILogger log,
    JsonStorageService storage,
    StatusService status,
    RecentActionsService recent,
    IconService icons,
    PermissionService permissions,
    IConfirmationService confirm,
    Func<Task<bool>> refreshRegistration) : IPowerDeskModule
{
    public string Id => "StartupPilot";
    public string DisplayName => "StartupPilot";
    public string Description => "Review startup programs, scheduled tasks and services.";
    public string SearchKeywords => "boot login startup programs disable enable autorun scheduled tasks services registry startup folder sign-in Windows runs control";
    // Filled 24x24 geometry (nonzero rule; holes wind the opposite way). Both the sidebar and the dashboard
    // render this with Fill only, so open stroke paths would be invisible or collapse into solid blobs.
    public string IconGeometry => "F1 M 12,2 L 5,12 H 10 V 22 L 19,10 H 13 Z";
    public bool RequiresAdminForFullControl => true;

    public StartupPilotViewModel ViewModel { get; } = new(log, storage, status, recent, icons, permissions, confirm, refreshRegistration);

    public UserControl CreateView() => new StartupPilotView(ViewModel);

    public Task InitializeAsync() => ViewModel.InitializeAsync();
    public string? StartupWarning => ViewModel.ScanWarning ?? ViewModel.SettingsWarning ?? ViewModel.RegistrationWarning;
    public System.ComponentModel.INotifyPropertyChanged StartupWarningSource => ViewModel;
    public bool IsApplyingChanges => ViewModel.IsApplying;
    public Task ShutdownAsync(bool persist) => ViewModel.ShutdownAsync(persist);
}
