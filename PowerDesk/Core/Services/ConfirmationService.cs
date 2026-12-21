using System.Windows;
using PowerDesk.Views;
using Application = System.Windows.Application;

namespace PowerDesk.Core.Services;

public interface IConfirmationService
{
    /// <summary>Returns true only when the user chooses the named action.</summary>
    bool Confirm(string message, string title, string action, bool destructive = false);
}

public sealed class ConfirmationService : IConfirmationService
{
    public bool Confirm(string message, string title, string action, bool destructive = false)
    {
        bool accepted = false;
        UiDispatcher.Invoke(() =>
        {
            var owner = Application.Current?.MainWindow;
            accepted = new PromptDialog(message, title, action, destructive).ShowFor(owner);
        });
        return accepted;
    }

    internal static void Notify(string message, string title, bool warning = true)
    {
        // Startup can fail before the shell or its theme resources are available.
        try
        {
            var owner = Application.Current?.MainWindow;
            new PromptDialog(message, title, action: null, warning).ShowFor(owner);
        }
        catch (Exception ex)
        {
            if (Application.Current is App app) app.Logger.Error("Display notification", ex);
            System.Windows.MessageBox.Show(message, title, MessageBoxButton.OK,
                warning ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
    }
}
