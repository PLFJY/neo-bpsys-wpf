#nullable enable

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>在导航菜单中显示不可选择的分组标题。</summary>
public sealed class ModernNavigationViewItemHeader : ModernNavigationViewItemBase
{
    /// <summary>初始化导航分组标题。</summary>
    public ModernNavigationViewItemHeader() => Focusable = false;
}
