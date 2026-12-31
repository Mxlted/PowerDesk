using System.Windows;
using System.Windows.Input;
using PowerDesk.Core.Services;
using PowerDesk.Shared;

namespace PowerDesk.Views;

internal partial class PromptDialog : DialogWindow
{
    /// <summary>Cancel, unless the user takes one of the actions that the dialog offers.</summary>
    internal PromptChoice Choice { get; private set; }

    internal PromptDialog(string message, string title, string? action, bool warning, string? alternative = null)
    {
        IsWarning = warning;
        InitializeComponent();
        Title = title;
        PromptMessage.Text = message;
        AcceptAction.Content = action ?? "OK";
        var confirm = action is not null;
        CancelAction.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        AcceptAction.IsCancel = !confirm;
        AlternativeAction.Content = alternative;
        AlternativeAction.Visibility = alternative is null ? Visibility.Collapsed : Visibility.Visible;

        // An Enter key still held when the dialog opens must never authorize a destructive change.
        var cancelFirst = confirm && warning;
        if (cancelFirst)
        {
            AcceptAction.SetResourceReference(StyleProperty, "DangerButton");
            AlternativeAction.SetResourceReference(StyleProperty, "PrimaryButton");
        }
        CancelAction.IsDefault = cancelFirst;
        AcceptAction.IsDefault = !cancelFirst;
        FocusManager.SetFocusedElement(this, cancelFirst ? CancelAction : AcceptAction);
    }

    private void Accept_Click(object sender, RoutedEventArgs e) => Finish(PromptChoice.Action);
    private void Alternative_Click(object sender, RoutedEventArgs e) => Finish(PromptChoice.Alternative);

    private void Finish(PromptChoice choice)
    {
        Choice = choice;
        DialogResult = true;
    }
}
