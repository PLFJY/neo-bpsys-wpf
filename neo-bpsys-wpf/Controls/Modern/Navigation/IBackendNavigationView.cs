#nullable enable
using System.Collections;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>应用路由需要的选择控件契约；不继承 WPF-UI 接口，不包含 Frame 或页面创建能力。</summary>
public interface IBackendNavigationView
{
    /// <summary>当前源项。</summary>
    object? SelectedItem { get; set; }
    /// <summary>返回操作是否可用。</summary>
    bool IsBackEnabled { get; set; }
    /// <summary>主菜单源项集合。</summary>
    IList MenuItems { get; }
    /// <summary>可选的主菜单数据源。</summary>
    object? MenuItemsSource { get; }
    /// <summary>主菜单条目。</summary>
    IEnumerable<ModernNavigationEntry> MenuEntries { get; }
    /// <summary>底部菜单条目。</summary>
    IEnumerable<ModernNavigationEntry> FooterMenuEntries { get; }
    /// <summary>应用路由调用入口，与控件公开的 ItemInvoked 使用同一次调用数据。</summary>
    event EventHandler<ModernNavigationViewItemInvokedEventArgs>? NavigationItemInvoked;
    /// <summary>请求返回。</summary>
    event EventHandler<ModernNavigationViewBackRequestedEventArgs>? BackRequested;
}
