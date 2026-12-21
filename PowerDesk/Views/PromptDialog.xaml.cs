using System.Windows;
using System.Windows.Input;
using PowerDesk.Shared;

namespace PowerDesk.Views;

internal partial class PromptDialog : DialogWindow
{
    internal PromptDialog(string message, string title, string? action, bool warning)
    {
        IsWarning = warning;
        InitializeComponent();
        Title = title;
        PromptMessage.Text = message;
        AcceptAction.Content = action ?? "OK";
        var confirm = action is not null;
        CancelAction.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        AcceptAction.IsCancel = !confirm;

        // An Enter key still held when the dialog opens must never authorize a destructive change.
        var cancelFirst = confirm && warning;
        if (cancelFirst) AcceptAction.SetResourceReference(StyleProperty, "DangerButton");
        CancelAction.IsDefault = cancelFirst;
        AcceptAction.IsDefault = !cancelFirst;
        FocusManager.SetFocusedElement(this, cancelFirst ? CancelAction : AcceptAction);
    }

    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
