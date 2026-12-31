#nullable enable

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>表示可选择、可展开且可承载路由信息的现代导航项。</summary>
public sealed class ModernNavigationViewItem : ModernNavigationViewItemBase
{
    private static readonly DependencyPropertyKey CompactPaneLengthPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(CompactPaneLength), typeof(double), typeof(ModernNavigationViewItem), new PropertyMetadata(0d));
    /// <summary><see cref="CompactPaneLength"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty CompactPaneLengthProperty = CompactPaneLengthPropertyKey.DependencyProperty;
    /// <summary><see cref="Icon"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(object), typeof(ModernNavigationViewItem), new PropertyMetadata(null));
    /// <summary><see cref="MenuItemsSource"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty MenuItemsSourceProperty = DependencyProperty.Register(
        nameof(MenuItemsSource), typeof(object), typeof(ModernNavigationViewItem), new PropertyMetadata(null));
    /// <summary><see cref="IsExpanded"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(ModernNavigationViewItem), new PropertyMetadata(false, OnIsExpandedChanged));
    /// <summary><see cref="HasUnrealizedChildren"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty HasUnrealizedChildrenProperty = DependencyProperty.Register(
        nameof(HasUnrealizedChildren), typeof(bool), typeof(ModernNavigationViewItem), new PropertyMetadata(false));
    /// <summary><see cref="IsChildSelected"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty IsChildSelectedProperty = DependencyProperty.Register(
        nameof(IsChildSelected), typeof(bool), typeof(ModernNavigationViewItem), new PropertyMetadata(false));
    /// <summary><see cref="SelectsOnInvoked"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty SelectsOnInvokedProperty = DependencyProperty.Register(
        nameof(SelectsOnInvoked), typeof(bool), typeof(ModernNavigationViewItem), new PropertyMetadata(true));
    /// <summary><see cref="TargetPageType"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty TargetPageTypeProperty = DependencyProperty.Register(
        nameof(TargetPageType), typeof(Type), typeof(ModernNavigationViewItem), new PropertyMetadata(null));
    /// <summary><see cref="TargetPageTag"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty TargetPageTagProperty = DependencyProperty.Register(
        nameof(TargetPageTag), typeof(string), typeof(ModernNavigationViewItem), new PropertyMetadata(null));
    /// <summary><see cref="InfoBadge"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty InfoBadgeProperty = DependencyProperty.Register(
        nameof(InfoBadge), typeof(object), typeof(ModernNavigationViewItem), new PropertyMetadata(null));

    /// <summary>初始化现代导航项。</summary>
    public ModernNavigationViewItem() => Focusable = true;

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new ModernNavigationViewItemPresenterAutomationPeer(this);

    /// <summary>获取所属导航视图的紧凑 pane 宽度。</summary>
    public double CompactPaneLength => (double)GetValue(CompactPaneLengthProperty);

    private static void OnIsExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (UIElementAutomationPeer.FromElement((UIElement)d) is { } peer)
            peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                (bool)e.OldValue ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed,
                (bool)e.NewValue ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
    }

    internal void SetCompactPaneLength(double value) => SetValue(CompactPaneLengthPropertyKey, value);

    /// <summary>获取或设置图标内容。</summary>
    public object? Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    /// <summary>获取可直接添加的子导航项集合。</summary>
    public ObservableCollection<object> MenuItems { get; } = [];
    /// <summary>获取或设置子导航项数据源。</summary>
    public object? MenuItemsSource { get => GetValue(MenuItemsSourceProperty); set => SetValue(MenuItemsSourceProperty, value); }
    /// <summary>获取或设置子导航项是否展开。</summary>
    public bool IsExpanded { get => (bool)GetValue(IsExpandedProperty); set => SetValue(IsExpandedProperty, value); }
    /// <summary>获取或设置该项是否还有尚未加入集合的懒加载子项。</summary>
    public bool HasUnrealizedChildren { get => (bool)GetValue(HasUnrealizedChildrenProperty); set => SetValue(HasUnrealizedChildrenProperty, value); }
    /// <summary>获取或设置该项是否包含当前选中的后代项。</summary>
    public bool IsChildSelected { get => (bool)GetValue(IsChildSelectedProperty); set => SetValue(IsChildSelectedProperty, value); }
    /// <summary>获取或设置调用该项时是否选择它。</summary>
    public bool SelectsOnInvoked { get => (bool)GetValue(SelectsOnInvokedProperty); set => SetValue(SelectsOnInvokedProperty, value); }
    /// <summary>获取或设置目标页面类型；为空时该项只更新选择状态。</summary>
    public Type? TargetPageType { get => (Type?)GetValue(TargetPageTypeProperty); set => SetValue(TargetPageTypeProperty, value); }
    /// <summary>获取或设置供字符串路由匹配的标签。</summary>
    public string? TargetPageTag { get => (string?)GetValue(TargetPageTagProperty); set => SetValue(TargetPageTagProperty, value); }
    /// <summary>获取或设置导航项右侧的信息徽章内容。</summary>
    public object? InfoBadge { get => GetValue(InfoBadgeProperty); set => SetValue(InfoBadgeProperty, value); }
}
