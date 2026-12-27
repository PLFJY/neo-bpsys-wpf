using System.ComponentModel;
using System.Reflection;
using System.Windows;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Services;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>
/// 自动管理局部导航宿主的注册生命周期。
/// </summary>
public static class NavigationHost
{
    
    /// <summary>
    /// 导航宿主
    /// </summary>
    public static readonly DependencyProperty ViewProperty =
        DependencyProperty.RegisterAttached(
            "View",
            typeof(ModernNavigationView),
            typeof(NavigationHost),
            new PropertyMetadata(null, OnViewChanged));

    /// <summary>
    /// 导航宿主的注册生命周期
    /// </summary>
    private static readonly DependencyProperty LeaseProperty =
        DependencyProperty.RegisterAttached(
            "Lease",
            typeof(IDisposable),
            typeof(NavigationHost),
            new PropertyMetadata(null));

    /// <summary>
    /// 设置导航宿主
    /// </summary>
    /// <param name="element">元素</param>
    /// <param name="value">导航宿主</param>
    public static void SetView(
        DependencyObject element,
        ModernNavigationView? value)
    {
        element.SetValue(ViewProperty, value);
    }

    /// <summary>
    /// 获取导航宿主
    /// </summary>
    /// <param name="element">元素</param>
    /// <returns>导航宿主</returns>
    public static ModernNavigationView? GetView(
        DependencyObject element)
    {
        return (ModernNavigationView?)
            element.GetValue(ViewProperty);
    }
    
    private static void OnViewChanged(
        DependencyObject d,
        DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        // 解除旧注册和事件订阅
        element.Loaded -= OnLoaded;
        element.Unloaded -= OnUnloaded;

        Unregister(element);

        if (e.NewValue is null)
            return;

        element.Loaded += OnLoaded;
        element.Unloaded += OnUnloaded;

        if (element.IsLoaded)
            Register(element);
    }

    private static void OnLoaded(
        object sender, RoutedEventArgs e)
    {
        Register((FrameworkElement)sender);
    }

    private static void OnUnloaded(
        object sender, RoutedEventArgs e)
    {
        Unregister((FrameworkElement)sender);
    }

    private static void Register(FrameworkElement element)
    {
        if (DesignerProperties.GetIsInDesignMode(element))
            return;

        if (element.GetValue(LeaseProperty) is IDisposable)
            return;

        var navigation = GetView(element);

        if (navigation is null)
            return;

        var info = element.GetType()
            .GetCustomAttribute<BackendNavigationInfo>(
                inherit: false)
            ?? throw new InvalidOperationException(
                "导航宿主缺少 BackendNavigationInfo。");

        if (navigation.Content is not ModernFrame frame)
        {
            throw new InvalidOperationException(
                "导航宿主的 Content 必须为 ModernFrame。");
        }

        var service =
            IAppHost.GetService<IBackendNavigationService>();

        var lease = service.RegisterNavigationHost(
            info.Id,
            navigation,
            frame);

        element.SetValue(LeaseProperty, lease);
    }

    private static void Unregister(FrameworkElement element)
    {
        if (element.GetValue(LeaseProperty) is IDisposable lease)
        {
            lease.Dispose();
            element.ClearValue(LeaseProperty);
        }
    }
}