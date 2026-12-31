using System.Windows;
using PowerDesk.Views;
using Application = System.Windows.Application;

namespace PowerDesk.Core.Services;

public enum PromptChoice { Cancel, Action, Alternative }

public interface IConfirmationService
{
    /// <summary>Returns true only when the user chooses the named action.</summary>
    bool Confirm(string message, string title, string action, bool destructive = false);

    /// <summary>Also offers another way to get there, such as turning something off instead of deleting it. Null leaves it out.</summary>
    PromptChoice Choose(string message, string title, string action, string? alternative, bool destructive = false) =>
        Confirm(message, title, action, destructive) ? PromptChoice.Action : PromptChoice.Cancel;
}

public sealed class ConfirmationService : IConfirmationService
{
    public bool Confirm(string message, string title, string action, bool destructive = false) =>
        Choose(message, title, action, alternative: null, destructive) == PromptChoice.Action;

    public PromptChoice Choose(string message, string title, string action, string? alternative, bool destructive = false)
    {
        var choice = PromptChoice.Cancel;
        UiDispatcher.Invoke(() =>
        {
            var dialog = new PromptDialog(message, title, action, destructive, alternative);
            dialog.ShowFor(Application.Current?.MainWindow);
            choice = dialog.Choice;
        });
        return choice;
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
