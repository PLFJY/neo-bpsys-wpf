#nullable enable
using System.Windows;
using System.Windows.Shell;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

public partial class ModernNavigationView
{
    /// <summary>标识 IsTitleBarAutoPaddingEnabled 依赖属性。</summary>
    public static readonly DependencyProperty IsTitleBarAutoPaddingEnabledProperty = DependencyProperty.Register(
        nameof(IsTitleBarAutoPaddingEnabled), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(true, OnTitleBarPaddingChanged));

    /// <summary>是否为位于 WindowChrome 客户区顶部的根导航保留标题栏高度；普通系统标题栏不占用客户区。</summary>
    public bool IsTitleBarAutoPaddingEnabled
    {
        get => (bool)GetValue(IsTitleBarAutoPaddingEnabledProperty);
        set => SetValue(IsTitleBarAutoPaddingEnabledProperty, value);
    }

    internal double GetTitleBarPadding()
    {
        if (!IsTitleBarAutoPaddingEnabled || !IsLoaded || Window.GetWindow(this) is not { } window
            || WindowChrome.GetWindowChrome(window) is not { } chrome) return 0;
        return Math.Abs(TranslatePoint(new Point(), window).Y) < .01 ? Math.Max(0, chrome.CaptionHeight) : 0;
    }

    private void OnTitleBarLayoutUpdated(object? sender, EventArgs e)
    {
        if (Math.Abs(TemplateSettings.TopPadding - GetTitleBarPadding()) > .01) TemplateSettings.Update(this);
    }

    private static void OnTitleBarPaddingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ModernNavigationView)d).TemplateSettings.Update((ModernNavigationView)d);
}
