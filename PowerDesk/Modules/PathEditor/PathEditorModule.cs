using System.Threading.Tasks;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Permissions;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.PathEditor.ViewModels;
using PowerDesk.Modules.PathEditor.Views;
using UserControl = System.Windows.Controls.UserControl;

namespace PowerDesk.Modules.PathEditor;

public sealed class PathEditorModule(
    ILogger log,
    JsonStorageService storage,
    StatusService status,
    RecentActionsService recent,
    PermissionService permissions,
    IConfirmationService confirm) : IPowerDeskModule
{
    public string Id => "PathEditor";
    public string DisplayName => "PathEditor";
    public string Description => "Check, edit and restore User or Machine PATH entries.";
    public string SearchKeywords => "environment variables user system machine paths folders duplicates restore validation backup history";
    // Filled 24x24 geometry (nonzero rule; holes wind the opposite way). Both the sidebar and the dashboard
    // render this with Fill only, so open stroke paths would be invisible or collapse into solid blobs.
    public string IconGeometry => "F1 M 2,4 H 9 L 11,6 H 22 V 20 H 2 Z M 4,8 V 18 H 20 V 8 Z M 10,9 L 14,13 L 10,17 L 8.5,15.5 L 11,13 L 8.5,10.5 Z";
    public bool RequiresAdminForFullControl => true;

    public PathEditorViewModel ViewModel { get; } = new(log, storage, status, recent, permissions, confirm);

    public UserControl CreateView() => new PathEditorView(ViewModel);

    public Task InitializeAsync() => ViewModel.InitializeAsync();
    public string? StartupWarning => ViewModel.LastLoaded is null ? "Could not read PATH. Choose Reload to try again." : null;
    public System.ComponentModel.INotifyPropertyChanged StartupWarningSource => ViewModel;
    public bool IsApplyingChanges => ViewModel.IsSaving;
}
