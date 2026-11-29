using System.Windows.Controls;
namespace Imts.Desktop;

// Leave WPF mouse, keyboard and UI Automation activation intact. The group
// reflects child state; it does not independently cycle through three values.
public sealed class GroupCheckBox : CheckBox {
    public Action? ToggleMembers { get; set; }
    protected override void OnToggle() => ToggleMembers?.Invoke();
}
