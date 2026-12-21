using System.ComponentModel;
using System.Threading.Tasks;
using UserControl = System.Windows.Controls.UserControl;

namespace PowerDesk.Core.Navigation;

/// <summary>
/// Contract every PowerDesk feature module implements so the shell can register and host it generically.
/// </summary>
public interface IPowerDeskModule
{
    string Id { get; }
    string DisplayName { get; }
    string Description { get; }
    /// <summary>Additional terms people use when searching for this tool.</summary>
    string SearchKeywords => string.Empty;
    /// <summary>Path-Data geometry for the module's nav/card icon. Returned directly to avoid
    /// shell-side switch tables that need editing whenever a new module ships.</summary>
    string IconGeometry { get; }
    bool RequiresAdminForFullControl { get; }

    /// <summary>The shell creates the view on first navigation and keeps it for the session.</summary>
    UserControl CreateView();

    Task InitializeAsync();

    /// <summary>A recoverable problem after initialization. The tool can still open for a retry.</summary>
    string? StartupWarning => null;
    INotifyPropertyChanged? StartupWarningSource => null;

    /// <summary>Reset must not interrupt an in-flight change to Windows.</summary>
    bool IsApplyingChanges => false;

    /// <summary>Stop work even if initialization was interrupted or data has been reset.</summary>
    Task ShutdownAsync(bool persist) => Task.CompletedTask;
}
