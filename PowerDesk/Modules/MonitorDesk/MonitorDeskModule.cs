using System.Threading.Tasks;
using PowerDesk.Core.Logging;
using PowerDesk.Core.Navigation;
using PowerDesk.Core.Services;
using PowerDesk.Core.Storage;
using PowerDesk.Modules.MonitorDesk.ViewModels;
using PowerDesk.Modules.MonitorDesk.Views;
using UserControl = System.Windows.Controls.UserControl;

namespace PowerDesk.Modules.MonitorDesk;

public sealed class MonitorDeskModule(ILogger log, JsonStorageService storage, StatusService status, RecentActionsService recent) : IPowerDeskModule
{
    public string Id => "MonitorDesk";
    public string DisplayName => "MonitorDesk";
    public string Description => "Arrange displays and switch between saved layouts.";
    public string SearchKeywords => "monitor arrangement displays screens resolution primary position layout inspect bounds work areas virtual desktop";
    // Filled 24x24 geometry (nonzero rule; holes wind the opposite way). Both the sidebar and the dashboard
    // render this with Fill only, so open stroke paths would be invisible or collapse into solid blobs.
    public string IconGeometry => "F1 M 2,4 H 22 V 17 H 2 Z M 4,6 V 15 H 20 V 6 Z M 11,17 H 13 V 19 H 11 Z M 7,19 H 17 V 21 H 7 Z";
    public bool RequiresAdminForFullControl => false;

    public MonitorDeskViewModel ViewModel { get; } = new(log, storage, status, recent);

    public UserControl CreateView() => new MonitorDeskView(ViewModel);

    public Task InitializeAsync() => ViewModel.InitializeAsync();

    public string? StartupWarning => ViewModel.ReadWarning.Length > 0 ? ViewModel.ReadWarning : ViewModel.NotificationWarning;
    public System.ComponentModel.INotifyPropertyChanged StartupWarningSource => ViewModel;
    public bool IsApplyingChanges => ViewModel.IsBusy;
    public Task ShutdownAsync(bool persist) => ViewModel.ShutdownAsync(persist);
}
