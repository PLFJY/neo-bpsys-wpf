#nullable enable
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>按导航项模板呈现图标、WPF 内容和徽章；交互和自动化由外层 Item 负责。</summary>
public sealed class ModernNavigationViewItemPresenter : ContentControl
{
    /// <summary>标识图标内容依赖属性。</summary>
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(object), typeof(ModernNavigationViewItemPresenter), new PropertyMetadata(null));
    /// <summary>标识信息徽章依赖属性。</summary>
    public static readonly DependencyProperty InfoBadgeProperty = DependencyProperty.Register(
        nameof(InfoBadge), typeof(object), typeof(ModernNavigationViewItemPresenter), new PropertyMetadata(null));

    /// <summary>初始化不参与键盘焦点的内容 Presenter。</summary>
    public ModernNavigationViewItemPresenter() => Focusable = false;

    /// <inheritdoc />
    protected override AutomationPeer? OnCreateAutomationPeer() => null;

    /// <summary>获取或设置转换后的图标内容。</summary>
    public object? Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    /// <summary>获取或设置信息徽章。</summary>
    public object? InfoBadge { get => GetValue(InfoBadgeProperty); set => SetValue(InfoBadgeProperty, value); }
}
