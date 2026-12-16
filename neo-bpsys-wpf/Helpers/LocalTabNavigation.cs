#nullable enable
using System.Windows;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Controls.Modern.Navigation;

namespace neo_bpsys_wpf.Helpers;

/// <summary>现有局部标签页的应用层内容切换；NavigationView 仅负责选择。</summary>
internal sealed class LocalTabNavigation
{
    private readonly ModernNavigationView _navigation;
    private readonly ModernFrame _frame;

    /// <summary>连接现有局部标签与显式 Frame。</summary>
    /// <param name="navigation">选择控件。</param>
    /// <param name="frame">局部内容宿主。</param>
    public LocalTabNavigation(ModernNavigationView navigation, ModernFrame frame)
    {
        _navigation = navigation;
        _frame = frame;
        _frame.IsNavigationStackEnabled = false;
        _navigation.SelectionChanged += (_, args) => Show(args.SelectedEntry, args.RecommendedNavigationTransitionInfo);
    }

    /// <summary>选择并显示指定局部视图。</summary>
    /// <param name="type">局部视图类型。</param>
    public void Navigate(Type type)
    {
        var entry = _navigation.MenuEntries.FirstOrDefault(entry => entry.TargetPageType == type);
        if (entry is not null) _navigation.SelectedItem = entry.SourceItem;
    }

    /// <summary>首次加载时显示第一个标签；重新挂载保留当前标签。</summary>
    public void SelectFirstItemIfNoneSelected() => _navigation.SelectFirstItemIfNoneSelected();

    private void Show(ModernNavigationEntry? entry, ModernNavigationTransitionInfo? transition)
    {
        if (entry?.TargetPageType is not { } type || _frame.CurrentContent?.GetType() == type) return;
        var content = Activator.CreateInstance(type) as FrameworkElement
            ?? throw new InvalidOperationException($"Local tab '{type.FullName}' must create a FrameworkElement.");
        if (content.DataContext is null) content.DataContext = _navigation.DataContext;
        _frame.Navigate(content, transition);
    }
}
