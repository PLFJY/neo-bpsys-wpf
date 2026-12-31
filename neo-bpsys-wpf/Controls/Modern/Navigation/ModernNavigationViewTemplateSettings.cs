#nullable enable

using System.ComponentModel;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using neo_bpsys_wpf.Helpers;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>向 ModernNavigationView 的模板公开派生布局状态。</summary>
public sealed class ModernNavigationViewTemplateSettings : INotifyPropertyChanged
{
    private double _topPadding;
    private Visibility _overflowButtonVisibility = Visibility.Collapsed;
    private Visibility _paneToggleButtonVisibility = Visibility.Visible;
    private Visibility _backButtonVisibility = Visibility.Collapsed;
    private Visibility _closeButtonVisibility = Visibility.Collapsed;
    private Visibility _topPaneVisibility = Visibility.Collapsed;
    private Visibility _leftPaneVisibility = Visibility.Visible;
    private bool _singleSelectionFollowsFocus;
    private double _paneToggleButtonWidth;
    private double _smallerPaneToggleButtonWidth;
    private double _openPaneLength;
    private Visibility _overflowButtonLabelVisibility = Visibility.Visible;
    private string _overflowButtonLabel = "More";

    /// <summary>初始化模板状态对象。</summary>
    public ModernNavigationViewTemplateSettings() { }

    /// <summary>获取顶部内容区的附加上边距。</summary>
    public double TopPadding => _topPadding;
    /// <summary>获取 Top 模式溢出按钮的可见性。</summary>
    public Visibility OverflowButtonVisibility => _overflowButtonVisibility;
    /// <summary>获取 pane toggle 按钮的可见性。</summary>
    public Visibility PaneToggleButtonVisibility => _paneToggleButtonVisibility;
    /// <summary>获取后退按钮的可见性。</summary>
    public Visibility BackButtonVisibility => _backButtonVisibility;
    /// <summary>获取 Minimal 模式打开侧栏时关闭按钮的可见性。</summary>
    public Visibility CloseButtonVisibility => _closeButtonVisibility;
    /// <summary>获取顶部导航区域的可见性。</summary>
    public Visibility TopPaneVisibility => _topPaneVisibility;
    /// <summary>获取左侧导航区域的可见性。</summary>
    public Visibility LeftPaneVisibility => _leftPaneVisibility;
    /// <summary>获取方向键焦点移动是否同步选择导航项。</summary>
    public bool SingleSelectionFollowsFocus => _singleSelectionFollowsFocus;
    /// <summary>获取 pane toggle 按钮的布局宽度。</summary>
    public double PaneToggleButtonWidth => _paneToggleButtonWidth;
    /// <summary>获取紧凑 pane toggle 按钮的布局宽度。</summary>
    public double SmallerPaneToggleButtonWidth => _smallerPaneToggleButtonWidth;
    /// <summary>获取展开 pane 的宽度。</summary>
    public double OpenPaneLength => _openPaneLength;
    /// <summary>获取 Top 溢出按钮标签的可见性。</summary>
    public Visibility OverflowButtonLabelVisibility => _overflowButtonLabelVisibility;
    /// <summary>获取已本地化的 Top 溢出按钮标签。</summary>
    public string OverflowButtonLabel => _overflowButtonLabel;

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(ModernNavigationView owner)
    {
        var isTop = owner.PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top;
        Set(ref _topPadding, owner.GetTitleBarPadding(), nameof(TopPadding));
        Set(ref _overflowButtonVisibility, isTop && owner.OverflowMenuEntries.Count > 0 ? Visibility.Visible : Visibility.Collapsed, nameof(OverflowButtonVisibility));
        var showBackOrClose = owner.IsBackButtonVisible != NavigationViewBackButtonVisible.Collapsed;
        var minimalOpen = !isTop && owner.DisplayMode == ModernNavigationViewDisplayMode.Minimal && owner.IsPaneOpen;
        Set(ref _paneToggleButtonVisibility, owner.IsPaneToggleVisible && owner.IsPaneVisible && !isTop && !(showBackOrClose && minimalOpen) ? Visibility.Visible : Visibility.Collapsed, nameof(PaneToggleButtonVisibility));
        Set(ref _backButtonVisibility, showBackOrClose && !minimalOpen ? Visibility.Visible : Visibility.Collapsed, nameof(BackButtonVisibility));
        Set(ref _closeButtonVisibility, showBackOrClose && minimalOpen ? Visibility.Visible : Visibility.Collapsed, nameof(CloseButtonVisibility));
        Set(ref _topPaneVisibility, isTop && owner.IsPaneVisible ? Visibility.Visible : Visibility.Collapsed, nameof(TopPaneVisibility));
        Set(ref _leftPaneVisibility, !isTop && owner.IsPaneVisible ? Visibility.Visible : Visibility.Collapsed, nameof(LeftPaneVisibility));
        Set(ref _singleSelectionFollowsFocus, owner.SelectionFollowsFocus == ModernNavigationViewSelectionFollowsFocus.Enabled, nameof(SingleSelectionFollowsFocus));
        Set(ref _paneToggleButtonWidth, owner.CompactPaneLength, nameof(PaneToggleButtonWidth));
        Set(ref _smallerPaneToggleButtonWidth, Math.Max(0, owner.CompactPaneLength - 8), nameof(SmallerPaneToggleButtonWidth));
        Set(ref _openPaneLength, owner.OpenPaneLength, nameof(OpenPaneLength));
        Set(ref _overflowButtonLabelVisibility, owner.OverflowLabelMode == ModernNavigationViewOverflowLabelMode.MoreLabel ? Visibility.Visible : Visibility.Collapsed, nameof(OverflowButtonLabelVisibility));
        Set(ref _overflowButtonLabel, I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "NavigationMoreLabel"), nameof(OverflowButtonLabel));
    }

    private void Set<T>(ref T field, T value, string propertyName)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
