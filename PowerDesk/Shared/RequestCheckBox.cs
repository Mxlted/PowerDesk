namespace PowerDesk.Shared;

/// <summary>
/// The switch requests a change. Only its one-way binding can commit a value.
/// Mouse, keyboard and UI Automation all reach OnToggle, whereas automation can skip Click.
/// </summary>
public sealed class RequestCheckBox : System.Windows.Controls.CheckBox
{
    public event EventHandler? ToggleRequested;

    protected override void OnToggle() => ToggleRequested?.Invoke(this, EventArgs.Empty);
}
