using System.Windows;
using System.Windows.Controls;
namespace Imts.Desktop;

// Leave WPF mouse, keyboard and UI Automation activation intact. The group
// reflects child state; it does not independently cycle through three values.
public sealed class GroupCheckBox : CheckBox {
    public Action? ToggleMembers { get; set; }
    public event RoutedEventHandler? MembersToggled;
    protected override void OnToggle() {
        ToggleMembers?.Invoke();
        MembersToggled?.Invoke(this, new RoutedEventArgs());
    }
}

public static class MonitorPanelStyle {
    public static readonly DependencyProperty IsTargetProperty =
        DependencyProperty.RegisterAttached("IsTarget", typeof(bool), typeof(MonitorPanelStyle), new PropertyMetadata(false));
    public static bool GetIsTarget(DependencyObject obj) => (bool)obj.GetValue(IsTargetProperty);
    public static void SetIsTarget(DependencyObject obj, bool value) => obj.SetValue(IsTargetProperty, value);
}
