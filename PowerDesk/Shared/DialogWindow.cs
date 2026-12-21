using System.Windows;
using System.Windows.Input;

namespace PowerDesk.Shared;

/// <summary>Common caption, dismissal and positioning for PowerDesk dialogs.</summary>
public class DialogWindow : Window
{
    public static readonly DependencyProperty IsWarningProperty =
        DependencyProperty.Register(nameof(IsWarning), typeof(bool), typeof(DialogWindow));

    public bool IsWarning
    {
        get => (bool)GetValue(IsWarningProperty);
        protected set => SetValue(IsWarningProperty, value);
    }

    public DialogWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, "DialogWindowStyle");
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Close, (_, _) => Close()));
    }

    internal bool ShowFor(Window? owner)
    {
        if (owner is { IsVisible: true } && owner != this)
            Owner = owner;
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
        }
        return ShowDialog() == true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.OriginalSource == GetTemplateChild("Caption") && e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }
}
