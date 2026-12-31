#nullable enable
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>指定 Top 导航是否接受游戏手柄肩键。</summary>
public enum ModernNavigationViewShoulderNavigationEnabled
{
    /// <summary>仅在启用 SelectionFollowsFocus 时接受肩键。</summary>
    WhenSelectionFollowsFocus,
    /// <summary>始终接受肩键。</summary>
    Always,
    /// <summary>不接受肩键。</summary>
    Never
}

public partial class ModernNavigationView
{
    private HwndSource? _gamepadSource;

    /// <summary>标识 ShoulderNavigationEnabled 依赖属性。</summary>
    public static readonly DependencyProperty ShoulderNavigationEnabledProperty = DependencyProperty.Register(
        nameof(ShoulderNavigationEnabled), typeof(ModernNavigationViewShoulderNavigationEnabled), typeof(ModernNavigationView),
        new PropertyMetadata(ModernNavigationViewShoulderNavigationEnabled.Never));

    /// <summary>获取或设置 Top 导航的肩键行为；只遍历主区、Footer 和 Settings，跳过溢出及不可选择项。</summary>
    public ModernNavigationViewShoulderNavigationEnabled ShoulderNavigationEnabled
    {
        get => (ModernNavigationViewShoulderNavigationEnabled)GetValue(ShoulderNavigationEnabledProperty);
        set => SetValue(ShoulderNavigationEnabledProperty, value);
    }

    private void AttachGamepadInput()
    {
        DetachGamepadInput();
        _gamepadSource = PresentationSource.FromVisual(this) as HwndSource;
        _gamepadSource?.AddHook(OnGamepadMessage);
    }

    private void DetachGamepadInput()
    {
        _gamepadSource?.RemoveHook(OnGamepadMessage);
        _gamepadSource = null;
    }

    private IntPtr OnGamepadMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (handled || message != 0x0100 || !IsKeyboardFocusWithin) return IntPtr.Zero;
        var key = (Windows.System.VirtualKey)wParam.ToInt32();
        if (key is not (Windows.System.VirtualKey.GamepadLeftShoulder or Windows.System.VirtualKey.GamepadRightShoulder)) return IntPtr.Zero;
        for (var node = Keyboard.FocusedElement as DependencyObject; node is not null; node = GetNavigationParent(node))
        {
            if (node is not ModernNavigationView view) continue;
            if (!ReferenceEquals(view, this)) return IntPtr.Zero;
            break;
        }
        if (key == Windows.System.VirtualKey.GamepadLeftShoulder) handled = MoveShoulderSelection(-1);
        else if (key == Windows.System.VirtualKey.GamepadRightShoulder) handled = MoveShoulderSelection(1);
        return IntPtr.Zero;
    }

    internal bool MoveShoulderSelection(int direction)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (PaneDisplayMode != ModernNavigationViewPaneDisplayMode.Top || ShoulderNavigationEnabled == ModernNavigationViewShoulderNavigationEnabled.Never
            || ShoulderNavigationEnabled == ModernNavigationViewShoulderNavigationEnabled.WhenSelectionFollowsFocus
                && SelectionFollowsFocus == ModernNavigationViewSelectionFollowsFocus.Disabled) return false;
        var entries = PrimaryMenuEntries.Concat(FooterMenuEntries).Concat(SettingsMenuEntries).ToList();
        var current = _selectedEntry;
        while (current?.Parent is { } parent) current = parent;
        var index = current is null ? -1 : entries.IndexOf(current);
        if (index < 0) return false;
        for (index += direction; index >= 0 && index < entries.Count; index += direction)
        {
            var entry = entries[index];
            if (!entry.IsEnabled || !entry.SelectsOnInvoked || entry.IsHeader || entry.IsSeparator) continue;
            if (!InvokeEntry(entry)) return false;
            if (ContainerFromMenuItem(entry.SourceItem) is UIElement container) container.Focus();
            return true;
        }
        return false;
    }
}
