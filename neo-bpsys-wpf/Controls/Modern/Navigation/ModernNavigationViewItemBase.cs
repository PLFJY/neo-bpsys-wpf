#nullable enable

using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>现代导航视图导航项、标题和分隔符的基类。</summary>
public abstract class ModernNavigationViewItemBase : Button
{
    /// <summary><see cref="IsSelected"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.Register(
        nameof(IsSelected), typeof(bool), typeof(ModernNavigationViewItemBase), new PropertyMetadata(false, OnIsSelectedChanged));

    /// <summary>初始化导航视图项基类。</summary>
    protected ModernNavigationViewItemBase() => Focusable = false;

    /// <summary>获取或设置该项是否处于选中状态。</summary>
    public bool IsSelected
    {
        get => (bool)GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    private static void OnIsSelectedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (UIElementAutomationPeer.FromElement((UIElement)d) is { } peer)
            peer.RaiseAutomationEvent((bool)e.NewValue ? AutomationEvents.SelectionItemPatternOnElementSelected : AutomationEvents.SelectionItemPatternOnElementRemovedFromSelection);
    }
}
