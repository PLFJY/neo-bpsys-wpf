#nullable enable

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>在导航菜单中显示不可选择的分隔线。</summary>
public sealed class ModernNavigationViewItemSeparator : ModernNavigationViewItemBase
{
    /// <summary>初始化导航菜单分隔符。</summary>
    public ModernNavigationViewItemSeparator() => Focusable = false;
}
