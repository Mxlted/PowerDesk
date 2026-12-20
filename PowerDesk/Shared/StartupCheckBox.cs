namespace PowerDesk.Shared;

/// <summary>
/// A startup switch is a request. Only its one-way binding can commit a verified value.
/// Mouse, keyboard and UI Automation all reach OnToggle, whereas automation can skip Click.
/// </summary>
public sealed class StartupCheckBox : System.Windows.Controls.CheckBox
{
    public event EventHandler? ToggleRequested;

    protected override void OnToggle() => ToggleRequested?.Invoke(this, EventArgs.Empty);
}
