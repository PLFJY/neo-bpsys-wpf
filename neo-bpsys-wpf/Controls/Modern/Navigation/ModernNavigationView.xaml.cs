#nullable enable

using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media;
using System.Windows.Threading;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Controls.Modern.SplitView;
using neo_bpsys_wpf.ProductTour;
using WPFLocalizeExtension.Engine;
using Wpf.Ui.Animations;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>
/// 现代导航视图控件，负责导航项、选择和面板交互；内容与应用路由由宿主组合提供。
/// </summary>
[TemplatePart(Name = "PART_BackButton", Type = typeof(System.Windows.Controls.Button))]
[TemplatePart(Name = "PART_PaneBorder", Type = typeof(Border))]
[TemplatePart(Name = "PART_SplitView", Type = typeof(ModernSplitView))]
[TemplatePart(Name = "PART_PaneContentGrid", Type = typeof(Grid))]
[TemplatePart(Name = "PART_TopItemsSelector", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_TopNavigationRoot", Type = typeof(Grid))]
[TemplatePart(Name = "PART_TopFooterSelector", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_TopSettingsSelector", Type = typeof(ListBox))]
[TemplatePart(Name = "PART_TopOverflowButton", Type = typeof(System.Windows.Controls.Button))]
[TemplatePart(Name = "PART_TopOverflowPopup", Type = typeof(System.Windows.Controls.Primitives.Popup))]
[TemplatePart(Name = "PART_TopOverflowSelector", Type = typeof(ListBox))]
public partial class ModernNavigationView : ContentControl, ITutorialNavigationTargetHost, IBackendNavigationView
{
    IEnumerable<ModernNavigationEntry> IBackendNavigationView.MenuEntries => MenuEntries;
    IEnumerable<ModernNavigationEntry> IBackendNavigationView.FooterMenuEntries => FooterMenuEntries;
    /// <summary>获取供当前控件模板绑定的派生布局状态。</summary>
    public ModernNavigationViewTemplateSettings TemplateSettings { get; } = new();

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new ModernNavigationViewAutomationPeer(this);

    /// <summary>
    /// <see cref="Header"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty HeaderProperty =
        DependencyProperty.Register(nameof(Header), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null, OnHeaderVisibilityInputChanged));

    /// <summary><see cref="HeaderTemplate"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty HeaderTemplateProperty =
        DependencyProperty.Register(nameof(HeaderTemplate), typeof(DataTemplate), typeof(ModernNavigationView), new PropertyMetadata(null));

    /// <summary>
    /// <see cref="HeaderVisibility"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty HeaderVisibilityProperty =
        DependencyProperty.Register(nameof(HeaderVisibility), typeof(Visibility), typeof(ModernNavigationView), new PropertyMetadata(Visibility.Collapsed));

    /// <summary>
    /// <see cref="AlwaysShowHeader"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty AlwaysShowHeaderProperty =
        DependencyProperty.Register(nameof(AlwaysShowHeader), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(true, OnHeaderVisibilityInputChanged));

    /// <summary>
    /// <see cref="MenuItemsSource"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty MenuItemsSourceProperty =
        DependencyProperty.Register(nameof(MenuItemsSource), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null, OnMenuItemsSourceChanged));

    /// <summary>
    /// <see cref="FooterMenuItemsSource"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty FooterMenuItemsSourceProperty =
        DependencyProperty.Register(nameof(FooterMenuItemsSource), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null, OnFooterMenuItemsSourceChanged));

    /// <summary>
    /// <see cref="ContentOverlay"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty ContentOverlayProperty =
        DependencyProperty.Register(nameof(ContentOverlay), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null));

    /// <summary><see cref="IsBackEnabled"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty IsBackEnabledProperty = DependencyProperty.Register(
        nameof(IsBackEnabled), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(false, OnIsBackEnabledChanged));

    /// <summary>
    /// <see cref="IsBackButtonVisible"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsBackButtonVisibleProperty =
        DependencyProperty.Register(nameof(IsBackButtonVisible), typeof(NavigationViewBackButtonVisible), typeof(ModernNavigationView), new PropertyMetadata(NavigationViewBackButtonVisible.Auto, OnBackButtonVisibilityChanged));

    /// <summary>
    /// <see cref="IsPaneToggleVisible"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsPaneToggleVisibleProperty =
        DependencyProperty.Register(nameof(IsPaneToggleVisible), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(true, OnTemplateStatePropertyChanged));

    /// <summary><see cref="IsPaneToggleButtonVisible"/> 的兼容依赖属性别名。</summary>
    public static readonly DependencyProperty IsPaneToggleButtonVisibleProperty = IsPaneToggleVisibleProperty;

    /// <summary><see cref="OverflowLabelMode"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty OverflowLabelModeProperty = DependencyProperty.Register(
        nameof(OverflowLabelMode), typeof(ModernNavigationViewOverflowLabelMode), typeof(ModernNavigationView),
        new PropertyMetadata(ModernNavigationViewOverflowLabelMode.MoreLabel, OnOverflowLabelModeChanged));

    /// <summary><see cref="PaneToggleButtonStyle"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty PaneToggleButtonStyleProperty = DependencyProperty.Register(
        nameof(PaneToggleButtonStyle), typeof(Style), typeof(ModernNavigationView), new PropertyMetadata(null));

    /// <summary>
    /// <see cref="IsPaneOpen"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsPaneOpenProperty =
        DependencyProperty.Register(nameof(IsPaneOpen), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(true, OnIsPaneOpenChanged));

    /// <summary>
    /// <see cref="IsPaneVisible"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsPaneVisibleProperty =
        DependencyProperty.Register(nameof(IsPaneVisible), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(true, OnIsPaneVisibleChanged));

    /// <summary>
    /// <see cref="OpenPaneLength"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty OpenPaneLengthProperty =
        DependencyProperty.Register(nameof(OpenPaneLength), typeof(double), typeof(ModernNavigationView),
            new FrameworkPropertyMetadata(320D, OnPaneLengthChanged, CoerceNonNegativeLength), IsFiniteLength);

    /// <summary>
    /// <see cref="CompactPaneLength"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty CompactPaneLengthProperty =
        DependencyProperty.Register(nameof(CompactPaneLength), typeof(double), typeof(ModernNavigationView),
            new FrameworkPropertyMetadata(48D, OnPaneLengthChanged, CoerceNonNegativeLength), IsFiniteLength);

    /// <summary>
    /// <see cref="ActualPaneLength"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty ActualPaneLengthProperty =
        DependencyProperty.Register(nameof(ActualPaneLength), typeof(double), typeof(ModernNavigationView), new PropertyMetadata(320D));

    /// <summary>
    /// <see cref="PaneHeader"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty PaneHeaderProperty =
        DependencyProperty.Register(nameof(PaneHeader), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null, OnPaneSlotContentChanged));

    /// <summary>
    /// <see cref="PaneTitle"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty PaneTitleProperty =
        DependencyProperty.Register(nameof(PaneTitle), typeof(string), typeof(ModernNavigationView), new PropertyMetadata(null, OnTemplateStatePropertyChanged));

    /// <summary>
    /// <see cref="PaneFooter"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty PaneFooterProperty =
        DependencyProperty.Register(nameof(PaneFooter), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null, OnPaneSlotContentChanged));

    /// <summary><see cref="PaneCustomContent"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty PaneCustomContentProperty =
        DependencyProperty.Register(nameof(PaneCustomContent), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null, OnPaneSlotContentChanged));

    /// <summary><see cref="IsSettingsVisible"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty IsSettingsVisibleProperty = DependencyProperty.Register(
        nameof(IsSettingsVisible), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(true, OnSettingsItemChanged));

    /// <summary><see cref="SettingsItem"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty SettingsItemProperty = DependencyProperty.Register(
        nameof(SettingsItem), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null, OnSettingsItemChanged));

    /// <summary>
    /// <see cref="PaneDisplayMode"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty PaneDisplayModeProperty =
        DependencyProperty.Register(nameof(PaneDisplayMode), typeof(ModernNavigationViewPaneDisplayMode), typeof(ModernNavigationView), new PropertyMetadata(ModernNavigationViewPaneDisplayMode.Auto, OnPaneDisplayModeChanged));

    /// <summary>标识 <see cref="DisplayMode"/> 只读依赖属性。</summary>
    private static readonly DependencyPropertyKey DisplayModePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(DisplayMode), typeof(ModernNavigationViewDisplayMode), typeof(ModernNavigationView), new PropertyMetadata(ModernNavigationViewDisplayMode.Compact));
    /// <summary>标识 <see cref="DisplayMode"/> 依赖属性。</summary>
    public static readonly DependencyProperty DisplayModeProperty = DisplayModePropertyKey.DependencyProperty;

    /// <summary>标识 <see cref="CompactModeThresholdWidth"/> 依赖属性。</summary>
    public static readonly DependencyProperty CompactModeThresholdWidthProperty = DependencyProperty.Register(
        nameof(CompactModeThresholdWidth), typeof(double), typeof(ModernNavigationView),
        new FrameworkPropertyMetadata(641D, OnAdaptiveThresholdChanged, CoerceNonNegativeLength), IsFiniteLength);
    /// <summary>标识 <see cref="ExpandedModeThresholdWidth"/> 依赖属性。</summary>
    public static readonly DependencyProperty ExpandedModeThresholdWidthProperty = DependencyProperty.Register(
        nameof(ExpandedModeThresholdWidth), typeof(double), typeof(ModernNavigationView),
        new FrameworkPropertyMetadata(1008D, OnAdaptiveThresholdChanged, CoerceNonNegativeLength), IsFiniteLength);

    /// <summary>标识 <see cref="IsLightDismissEnabled"/> 依赖属性。</summary>
    public static readonly DependencyProperty IsLightDismissEnabledProperty = DependencyProperty.Register(
        nameof(IsLightDismissEnabled), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(true, OnAdaptiveThresholdChanged));

    private static readonly DependencyPropertyKey IsMinimalModePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsMinimalMode), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(false));
    /// <summary>标识 <see cref="IsMinimalMode"/> 依赖属性。</summary>
    public static readonly DependencyProperty IsMinimalModeProperty = IsMinimalModePropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey IsSystemHighContrastPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsSystemHighContrast), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(SystemParameters.HighContrast));
    /// <summary>标识系统是否启用高对比度的只读依赖属性。</summary>
    public static readonly DependencyProperty IsSystemHighContrastProperty = IsSystemHighContrastPropertyKey.DependencyProperty;

    /// <summary>
    /// <see cref="SelectedEntry"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty SelectedEntryProperty =
        DependencyProperty.Register(nameof(SelectedEntry), typeof(ModernNavigationEntry), typeof(ModernNavigationView), new PropertyMetadata(null, OnSelectedEntryChanged));

    /// <summary><see cref="SelectedItem"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty SelectedItemProperty = DependencyProperty.Register(
        nameof(SelectedItem), typeof(object), typeof(ModernNavigationView), new PropertyMetadata(null, OnSelectedItemChanged));

    /// <summary>
    /// <see cref="AutoSuggestBox"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty AutoSuggestBoxProperty =
        DependencyProperty.Register(nameof(AutoSuggestBox), typeof(AutoSuggestBox), typeof(ModernNavigationView), new PropertyMetadata(null, OnAutoSuggestBoxChanged));

    /// <summary>
    /// <see cref="ItemTemplate"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty ItemTemplateProperty =
        DependencyProperty.Register(nameof(ItemTemplate), typeof(DataTemplate), typeof(ModernNavigationView), new PropertyMetadata(null, OnNavigationItemTemplateChanged));

    /// <summary><see cref="ItemTemplateSelector"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty ItemTemplateSelectorProperty =
        DependencyProperty.Register(nameof(ItemTemplateSelector), typeof(DataTemplateSelector), typeof(ModernNavigationView), new PropertyMetadata(null, OnNavigationItemTemplateChanged));

    /// <summary><see cref="ItemContainerStyle"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty ItemContainerStyleProperty = DependencyProperty.Register(
        nameof(ItemContainerStyle), typeof(Style), typeof(ModernNavigationView), new PropertyMetadata(null, OnNavigationItemTemplateChanged));

    /// <summary><see cref="ItemContainerStyleSelector"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty ItemContainerStyleSelectorProperty = DependencyProperty.Register(
        nameof(ItemContainerStyleSelector), typeof(StyleSelector), typeof(ModernNavigationView), new PropertyMetadata(null, OnNavigationItemTemplateChanged));

    /// <summary>与 WinUI NavigationView 同名的 <see cref="MenuItemTemplate"/> 依赖属性别名。</summary>
    public static readonly DependencyProperty MenuItemTemplateProperty = ItemTemplateProperty;
    /// <summary>与 WinUI NavigationView 同名的 <see cref="MenuItemTemplateSelector"/> 依赖属性别名。</summary>
    public static readonly DependencyProperty MenuItemTemplateSelectorProperty = ItemTemplateSelectorProperty;
    /// <summary>与 WinUI NavigationView 同名的 <see cref="MenuItemContainerStyle"/> 依赖属性别名。</summary>
    public static readonly DependencyProperty MenuItemContainerStyleProperty = ItemContainerStyleProperty;
    /// <summary>与 WinUI NavigationView 同名的 <see cref="MenuItemContainerStyleSelector"/> 依赖属性别名。</summary>
    public static readonly DependencyProperty MenuItemContainerStyleSelectorProperty = ItemContainerStyleSelectorProperty;

    /// <summary><see cref="SelectionFollowsFocus"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty SelectionFollowsFocusProperty = DependencyProperty.Register(
        nameof(SelectionFollowsFocus), typeof(ModernNavigationViewSelectionFollowsFocus), typeof(ModernNavigationView),
        new PropertyMetadata(ModernNavigationViewSelectionFollowsFocus.Disabled));

    /// <summary>
    /// <see cref="IsAnimationEnabled"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsAnimationEnabledProperty =
        DependencyProperty.Register(nameof(IsAnimationEnabled), typeof(bool), typeof(ModernNavigationView), new PropertyMetadata(true, OnIsAnimationEnabledChanged));

    /// <summary>
    /// <see cref="FrameMargin"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty FrameMarginProperty =
        DependencyProperty.Register(nameof(FrameMargin), typeof(Thickness), typeof(ModernNavigationView), new PropertyMetadata(default(Thickness)));

    private readonly ObservableCollection<object> _menuItems = [];
    private readonly ObservableCollection<object> _footerMenuItems = [];
    private readonly object _defaultSettingsItem = new ModernNavigationViewItem
    {
        Content = "Settings",
        Icon = SymbolRegular.Settings24
    };
    private readonly HashSet<ModernNavigationEntry> _observedEntries = [];
    private readonly ModernNavigationSelectionModel _selectionModel = new();
    private ModernNavigationEntry? _selectedEntry => _selectionModel.SelectedEntry;
    private bool _isUpdatingSelectedEntryProperty;
    private bool _isUpdatingSelectedItemProperty;
    private FrameworkElement? _animatedPreviousSelectionIndicator;
    private FrameworkElement? _animatedNextSelectionIndicator;
    private ModernNavigationEntry? _pendingTopOverflowPreviousSelectionEntry;
    private ModernNavigationEntry? _pendingTopOverflowSelectedEntry;
    private bool _pendingTopOverflowSelectionAnimation;
    private bool _selectionInvocationFromTopOverflow;
    private bool _isUpdatingSelectionEntries;
    private Grid? _topNavigationRoot;
    private ListBox? PART_TopItemsSelector;
    private ListBox? _topFooterSelector;
    private ListBox? _topSettingsSelector;
    private System.Windows.Controls.Button? _topOverflowButton;
    private System.Windows.Controls.Primitives.Popup? _topOverflowPopup;
    private ListBox? _topOverflowSelector;
    private DispatcherOperation? _topNavigationLayoutOperation;
    private ModernSplitView? _splitView;
    private Grid? _paneContentGrid;
    private System.Windows.Controls.Button? _minimalPaneToggleButton;
    private System.Windows.Controls.Button? _backButton;
    private System.Windows.Controls.Button? _paneSearchButton;
    private bool _isPaneOpenChangingFromLayout;
    private bool _wasPaneManuallyClosed;
    private bool _hasResolvedDisplayMode;
    private bool _isSynchronizingSplitView;

    /// <summary>
    /// 初始化 <see cref="ModernNavigationView"/> 的新实例。
    /// </summary>
    public ModernNavigationView()
    {
        Focusable = false;
        IsTabStop = false;

        NavigateEntryCommand = new ModernNavigationCommand(parameter =>
        {
            if (parameter is ModernNavigationEntry entry)
            {
                InvokeTopContainer(entry, this);
            }
        });

        TogglePaneCommand = new ModernNavigationCommand(_ => IsPaneOpen = !IsPaneOpen);
        ToggleEntryExpandedCommand = new ModernNavigationCommand(parameter =>
        {
            if (parameter is ModernNavigationEntry entry && entry.HasChildren)
                entry.IsExpanded = !entry.IsExpanded;
        });

        SetCurrentValue(ActualPaneLengthProperty, GetTargetPaneLength());
        SetCurrentValue(SettingsItemProperty, _defaultSettingsItem);
        TemplateSettings?.Update(this);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnNavigationPreviewKeyDown), handledEventsToo: true);
        _menuItems.CollectionChanged += (_, _) => RebuildMenuEntries();
        _footerMenuItems.CollectionChanged += (_, _) => RebuildFooterMenuEntries();
        UpdateSettingsEntry();
    }

    /// <summary>
    /// Finds the replaceable template parts and reconnects navigation events.
    /// </summary>
    public override void OnApplyTemplate()
    {
        StopSelectionIndicatorMotion();
        _activeSelectionIndicator = null;
        LayoutUpdated -= OnTopOverflowSelectionLayoutUpdated;
        ClearPendingTopOverflowSelectionAnimation();
        if (_minimalPaneToggleButton is not null)
            _minimalPaneToggleButton.Click -= OnMinimalPaneToggleClick;
        if (_backButton is not null)
            _backButton.Click -= OnBackButtonClick;
        DetachSplitViewEvents();
        _paneContentGrid = null;
        _minimalPaneToggleButton = null;
        _backButton = null;
        if (_topFooterSelector is not null)
        {
            _topFooterSelector.SizeChanged -= TopNavigationAuxiliarySelector_OnSizeChanged;
        }
        if (_topSettingsSelector is not null)
        {
            _topSettingsSelector.SizeChanged -= TopNavigationAuxiliarySelector_OnSizeChanged;
        }
        if (_topOverflowButton is not null)
            _topOverflowButton.Click -= TopOverflowButton_OnClick;
        if (_topOverflowSelector is not null)
        {
            _topOverflowSelector.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(TopOverflowSelector_OnKeyDown));
            _topOverflowSelector.RemoveHandler(Keyboard.KeyDownEvent, new KeyEventHandler(TopOverflowSelector_OnKeyDown));
        }
        if (_topOverflowPopup is not null)
            _topOverflowPopup.IsOpen = false;

        base.OnApplyTemplate();
        _topWidthsInvalid = true;

        if (TryFindResource("ModernNavigationEntryTemplateSelector") is ModernNavigationEntryTemplateSelector entryTemplateSelector)
            entryTemplateSelector.FallbackTemplate = TryFindResource("ModernNavigationMenuEntryTemplate") as DataTemplate;

        _splitView = GetTemplateChild("PART_SplitView") as ModernSplitView;
        AttachSplitViewEvents();
        _splitView?.ApplyTemplate();
        UpdateSplitViewTemplateParts();
        if (_backButton is not null)
            SetCurrentAutomationName(_backButton, "Back");
        if (FindNamedDescendant(_splitView?.Pane as DependencyObject, "PART_CloseButton") is System.Windows.Controls.Button closeButton)
        {
            var closeLabel = I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "Close");
            AutomationProperties.SetName(closeButton, closeLabel);
            closeButton.ToolTip = closeLabel;
        }

        _topNavigationRoot = GetTemplateChild("PART_TopNavigationRoot") as Grid;
        PART_TopItemsSelector = GetTemplateChild("PART_TopItemsSelector") as ListBox;
        _topFooterSelector = GetTemplateChild("PART_TopFooterSelector") as ListBox;
        _topSettingsSelector = GetTemplateChild("PART_TopSettingsSelector") as ListBox;
        _topOverflowButton = GetTemplateChild("PART_TopOverflowButton") as System.Windows.Controls.Button;
        _topOverflowPopup = GetTemplateChild("PART_TopOverflowPopup") as System.Windows.Controls.Primitives.Popup;
        _topOverflowSelector = GetTemplateChild("PART_TopOverflowSelector") as ListBox;
        RefreshEntryCommands();
        if (_topFooterSelector is not null)
        {
            _topFooterSelector.ItemsSource = FooterMenuEntries;
            _topFooterSelector.SizeChanged += TopNavigationAuxiliarySelector_OnSizeChanged;
        }
        if (_topSettingsSelector is not null)
        {
            _topSettingsSelector.ItemsSource = SettingsMenuEntries;
            _topSettingsSelector.SizeChanged += TopNavigationAuxiliarySelector_OnSizeChanged;
        }
        if (_topOverflowButton is not null)
        {
            _topOverflowButton.Click += TopOverflowButton_OnClick;
            SetCurrentAutomationName(_topOverflowButton, "More");
        }
        if (_topOverflowSelector is not null)
        {
            _topOverflowSelector.ItemsSource = OverflowMenuEntries;
            _topOverflowSelector.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(TopOverflowSelector_OnKeyDown), handledEventsToo: true);
            _topOverflowSelector.AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler(TopOverflowSelector_OnKeyDown), handledEventsToo: true);
        }
        InitializePaneSlotHosts();
        UpdateHeaderVisibility();
        UpdateAdaptiveDisplayMode(ActualWidth);
        UpdateAdaptiveTemplateLayout();
        UpdateBackButtonVisibility();
        ScheduleTopNavigationLayout();
    }

    /// <inheritdoc />
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _topWidthsInvalid = true;
        ScheduleTopNavigationLayout();
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        TemplateSettings?.Update(this);
        if (e.Property == FontFamilyProperty
            || e.Property == FontSizeProperty
            || e.Property == FontStretchProperty
            || e.Property == FontWeightProperty)
        {
            _topWidthsInvalid = true;
            ScheduleTopNavigationLayout();
        }
    }

    /// <summary>Normalized menu entries used by the default template.</summary>
    public ObservableCollection<ModernNavigationEntry> MenuEntries { get; } = [];

    /// <summary>获取按展开状态扁平化后的侧栏主菜单项。</summary>
    public ObservableCollection<ModernNavigationEntry> VisibleMenuEntries { get; } = [];

    /// <summary>获取按实际测量宽度显示在 Top 导航栏中的菜单项。</summary>
    public ObservableCollection<ModernNavigationEntry> PrimaryMenuEntries { get; } = [];

    /// <summary>获取因可用宽度不足而显示在 Top Overflow 中的菜单项。</summary>
    public ObservableCollection<ModernNavigationEntry> OverflowMenuEntries { get; } = [];

    /// <summary>
    /// 获取底部菜单条目集合。
    /// </summary>
    public ObservableCollection<ModernNavigationEntry> FooterMenuEntries { get; } = [];

    /// <summary>获取按展开状态扁平化后的侧栏 Footer 项。</summary>
    public ObservableCollection<ModernNavigationEntry> VisibleFooterMenuEntries { get; } = [];

    /// <summary>获取设置项条目集合；默认模板将其放在导航面板底部。</summary>
    public ObservableCollection<ModernNavigationEntry> SettingsMenuEntries { get; } = [];

    /// <summary>获取按展开状态扁平化后的侧栏设置菜单项。</summary>
    public ObservableCollection<ModernNavigationEntry> VisibleSettingsMenuEntries { get; } = [];

    /// <summary>获取左侧共用底部滚动视口中的 Footer 和 Settings 条目。</summary>
    public ObservableCollection<ModernNavigationEntry> VisibleFooterGroupEntries { get; } = [];

    /// <summary>
    /// 获取导航条目命令。
    /// </summary>
    public ICommand NavigateEntryCommand { get; }

    /// <summary>
    /// 获取切换面板命令。
    /// </summary>
    public ICommand TogglePaneCommand { get; }

    /// <summary>获取展开或折叠导航项子菜单的命令。</summary>
    public ICommand ToggleEntryExpandedCommand { get; }

    /// <summary>
    /// 获取或设置页眉内容。
    /// </summary>
    public object? Header
    {
        get => GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>获取或设置页眉内容的数据模板。</summary>
    public DataTemplate? HeaderTemplate
    {
        get => (DataTemplate?)GetValue(HeaderTemplateProperty);
        set => SetValue(HeaderTemplateProperty, value);
    }

    /// <summary>
    /// 获取或设置页眉的可见性。
    /// </summary>
    public Visibility HeaderVisibility
    {
        get => (Visibility)GetValue(HeaderVisibilityProperty);
        set => SetValue(HeaderVisibilityProperty, value);
    }

    /// <summary>
    /// 获取或设置一个值，指示是否始终显示页眉。
    /// </summary>
    public bool AlwaysShowHeader
    {
        get => (bool)GetValue(AlwaysShowHeaderProperty);
        set => SetValue(AlwaysShowHeaderProperty, value);
    }

    /// <summary>
    /// 获取菜单项列表。
    /// </summary>
    public IList MenuItems => _menuItems;

    /// <summary>
    /// 获取或设置菜单项数据源。
    /// </summary>
    public object? MenuItemsSource
    {
        get => GetValue(MenuItemsSourceProperty);
        set => SetValue(MenuItemsSourceProperty, value);
    }

    /// <summary>
    /// 获取底部菜单项列表。
    /// </summary>
    public IList FooterMenuItems => _footerMenuItems;

    /// <summary>
    /// 获取或设置底部菜单项数据源。
    /// </summary>
    public object? FooterMenuItemsSource
    {
        get => GetValue(FooterMenuItemsSourceProperty);
        set => SetValue(FooterMenuItemsSourceProperty, value);
    }

    /// <summary>
    /// 获取当前选中的导航项。
    /// </summary>
    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    /// <summary>获取当前选中项对应的旧版 WPF-UI 导航容器（仅旧数据适配会返回值）。</summary>
    public INavigationViewItem? SelectedNavigationViewItem => _selectedEntry?.SourceNavigationViewItem;

    /// <summary>
    /// 获取或设置内容覆盖层。
    /// </summary>
    public object? ContentOverlay
    {
        get => GetValue(ContentOverlayProperty);
        set => SetValue(ContentOverlayProperty, value);
    }

    /// <summary>
    /// 获取一个值，指示是否启用后退按钮。
    /// </summary>
    public bool IsBackEnabled
    {
        get => (bool)GetValue(IsBackEnabledProperty);
        set => SetValue(IsBackEnabledProperty, value);
    }

    /// <summary>
    /// 获取或设置后退按钮的可见性。
    /// </summary>
    public NavigationViewBackButtonVisible IsBackButtonVisible
    {
        get => (NavigationViewBackButtonVisible)GetValue(IsBackButtonVisibleProperty);
        set => SetValue(IsBackButtonVisibleProperty, value);
    }

    /// <summary>
    /// 获取或设置一个值，指示是否显示面板切换按钮。
    /// </summary>
    public bool IsPaneToggleVisible
    {
        get => (bool)GetValue(IsPaneToggleVisibleProperty);
        set => SetValue(IsPaneToggleVisibleProperty, value);
    }

    /// <summary>获取或设置一个值，指示是否显示面板切换按钮。</summary>
    public bool IsPaneToggleButtonVisible
    {
        get => IsPaneToggleVisible;
        set => SetCurrentValue(IsPaneToggleVisibleProperty, value);
    }

    /// <summary>获取或设置 Top 模式溢出按钮是否显示本地化标签。</summary>
    public ModernNavigationViewOverflowLabelMode OverflowLabelMode
    {
        get => (ModernNavigationViewOverflowLabelMode)GetValue(OverflowLabelModeProperty);
        set => SetValue(OverflowLabelModeProperty, value);
    }

    /// <summary>获取或设置 pane toggle 按钮样式。</summary>
    public Style? PaneToggleButtonStyle
    {
        get => (Style?)GetValue(PaneToggleButtonStyleProperty);
        set => SetValue(PaneToggleButtonStyleProperty, value);
    }

    /// <summary>
    /// 获取或设置一个值，指示面板是否打开。
    /// </summary>
    public bool IsPaneOpen
    {
        get => (bool)GetValue(IsPaneOpenProperty);
        set => SetValue(IsPaneOpenProperty, value);
    }

    /// <summary>
    /// 获取或设置一个值，指示面板是否可见。
    /// </summary>
    public bool IsPaneVisible
    {
        get => (bool)GetValue(IsPaneVisibleProperty);
        set => SetValue(IsPaneVisibleProperty, value);
    }

    /// <summary>
    /// 获取或设置面板打开时的宽度。
    /// </summary>
    public double OpenPaneLength
    {
        get => (double)GetValue(OpenPaneLengthProperty);
        set => SetValue(OpenPaneLengthProperty, value);
    }

    /// <summary>
    /// 获取或设置面板收起时的宽度。
    /// </summary>
    public double CompactPaneLength
    {
        get => (double)GetValue(CompactPaneLengthProperty);
        set => SetValue(CompactPaneLengthProperty, value);
    }

    /// <summary>
    /// 获取面板的实际宽度。
    /// </summary>
    public double ActualPaneLength
    {
        get => (double)GetValue(ActualPaneLengthProperty);
        private set => SetValue(ActualPaneLengthProperty, value);
    }

    /// <summary>
    /// 获取或设置面板页眉内容。
    /// </summary>
    public object? PaneHeader
    {
        get => GetValue(PaneHeaderProperty);
        set => SetValue(PaneHeaderProperty, value);
    }

    /// <summary>
    /// 获取或设置面板标题。
    /// </summary>
    public string? PaneTitle
    {
        get => (string?)GetValue(PaneTitleProperty);
        set => SetValue(PaneTitleProperty, value);
    }

    /// <summary>
    /// 获取或设置面板底部内容。
    /// </summary>
    public object? PaneFooter
    {
        get => GetValue(PaneFooterProperty);
        set => SetValue(PaneFooterProperty, value);
    }

    /// <summary>获取或设置导航面板中菜单列表前的自定义内容。</summary>
    public object? PaneCustomContent
    {
        get => GetValue(PaneCustomContentProperty);
        set => SetValue(PaneCustomContentProperty, value);
    }

    /// <summary>获取或设置是否显示设置导航项。</summary>
    public bool IsSettingsVisible
    {
        get => (bool)GetValue(IsSettingsVisibleProperty);
        set => SetValue(IsSettingsVisibleProperty, value);
    }

    /// <summary>获取或设置设置导航项的数据源；未指定时使用本地化的默认设置项。</summary>
    public object? SettingsItem
    {
        get => GetValue(SettingsItemProperty);
        set => SetValue(SettingsItemProperty, value);
    }

    /// <summary>
    /// 获取或设置面板显示模式。
    /// </summary>
    public ModernNavigationViewPaneDisplayMode PaneDisplayMode
    {
        get => (ModernNavigationViewPaneDisplayMode)GetValue(PaneDisplayModeProperty);
        set => SetValue(PaneDisplayModeProperty, value);
    }

    /// <summary>获取当前有效的 Expanded、Compact 或 Minimal 显示状态。</summary>
    public ModernNavigationViewDisplayMode DisplayMode => (ModernNavigationViewDisplayMode)GetValue(DisplayModeProperty);

    /// <summary>获取或设置 Auto 模式切换到 Minimal 的宽度阈值，默认 641 DIP。</summary>
    public double CompactModeThresholdWidth { get => (double)GetValue(CompactModeThresholdWidthProperty); set => SetValue(CompactModeThresholdWidthProperty, value); }

    /// <summary>获取或设置 Auto 模式切换到 Expanded 的宽度阈值，默认 1008 DIP。</summary>
    public double ExpandedModeThresholdWidth { get => (double)GetValue(ExpandedModeThresholdWidthProperty); set => SetValue(ExpandedModeThresholdWidthProperty, value); }

    /// <summary>获取或设置 Minimal 模式打开 pane 后是否启用遮罩点击和 Escape 关闭。</summary>
    public bool IsLightDismissEnabled { get => (bool)GetValue(IsLightDismissEnabledProperty); set => SetValue(IsLightDismissEnabledProperty, value); }

    /// <summary>获取当前是否处于左侧 Minimal 模式。</summary>
    public bool IsMinimalMode => (bool)GetValue(IsMinimalModeProperty);

    /// <summary>获取 Windows 当前是否启用高对比度主题，供默认模板映射系统颜色。</summary>
    public bool IsSystemHighContrast => (bool)GetValue(IsSystemHighContrastProperty);

    /// <summary>
    /// 获取或设置当前选中的导航条目。
    /// </summary>
    public ModernNavigationEntry? SelectedEntry
    {
        get => (ModernNavigationEntry?)GetValue(SelectedEntryProperty);
        set => SetValue(SelectedEntryProperty, value);
    }

    /// <summary>返回给定可见容器对应的原始导航项。</summary>
    /// <param name="container">由当前导航模板生成的项容器或其后代元素。</param>
    /// <returns>容器对应的菜单源项；容器不属于此导航视图时返回 <see langword="null"/>。</returns>
    public object? MenuItemFromContainer(DependencyObject? container)
    {
        if (container is null)
            return null;

        if (FindNavigationEntry(container) is { } entry)
            return entry.SourceItem;

        return container is ModernNavigationViewItemBase sourceItem && AllEntries().Any(entry => ReferenceEquals(entry.SourceItem, sourceItem)) ? sourceItem : null;
    }

    /// <summary>返回当前模板中给定源项对应的已实现可视容器。</summary>
    /// <param name="item">原始菜单项或适配后的导航 entry。</param>
    /// <returns>已生成的按钮或列表容器；项尚未实现或不属于此导航视图时返回 <see langword="null"/>。</returns>
    public DependencyObject? ContainerFromMenuItem(object? item)
    {
        if (item is null)
            return null;

        var entry = AllEntries().FirstOrDefault(candidate =>
            ReferenceEquals(candidate, item) || ReferenceEquals(candidate.SourceItem, item)
            || AreSameSourceItem(candidate.SourceItem, item));
        if (entry is null)
            return null;

        ApplyTemplate();
        if (FindNavigationButton(this, entry) is { } button)
            return button;
        if (FindNavigationContainer(this, entry) is { } container)
            return container;
        return _topOverflowPopup is { IsOpen: true, Child: DependencyObject popupChild }
            ? FindNavigationContainer(popupChild, entry)
            : null;
    }

    /// <summary>
    /// 获取或设置自动建议框控件。
    /// </summary>
    public AutoSuggestBox? AutoSuggestBox
    {
        get => (AutoSuggestBox?)GetValue(AutoSuggestBoxProperty);
        set => SetValue(AutoSuggestBoxProperty, value);
    }

    /// <summary>
    /// 获取或设置菜单项的控件模板。
    /// </summary>
    public DataTemplate? ItemTemplate
    {
        get => (DataTemplate?)GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    /// <summary>获取或设置用于根据导航条目选择呈现模板的选择器。</summary>
    public DataTemplateSelector? ItemTemplateSelector
    {
        get => (DataTemplateSelector?)GetValue(ItemTemplateSelectorProperty);
        set => SetValue(ItemTemplateSelectorProperty, value);
    }

    /// <summary>获取或设置侧栏导航按钮容器的样式。</summary>
    public Style? ItemContainerStyle
    {
        get => (Style?)GetValue(ItemContainerStyleProperty);
        set => SetValue(ItemContainerStyleProperty, value);
    }

    /// <summary>获取或设置侧栏导航按钮容器的样式选择器。</summary>
    public StyleSelector? ItemContainerStyleSelector
    {
        get => (StyleSelector?)GetValue(ItemContainerStyleSelectorProperty);
        set => SetValue(ItemContainerStyleSelectorProperty, value);
    }

    /// <summary>获取或设置侧栏导航项内容模板；别名对应 WinUI 的 <c>MenuItemTemplate</c>。</summary>
    public DataTemplate? MenuItemTemplate
    {
        get => ItemTemplate;
        set => ItemTemplate = value;
    }

    /// <summary>获取或设置侧栏导航项模板选择器；别名对应 WinUI 的 <c>MenuItemTemplateSelector</c>。</summary>
    public DataTemplateSelector? MenuItemTemplateSelector
    {
        get => ItemTemplateSelector;
        set => ItemTemplateSelector = value;
    }

    /// <summary>获取或设置侧栏导航项容器样式；别名对应 WinUI 的 <c>MenuItemContainerStyle</c>。</summary>
    public Style? MenuItemContainerStyle
    {
        get => ItemContainerStyle;
        set => ItemContainerStyle = value;
    }

    /// <summary>获取或设置侧栏导航项容器样式选择器；别名对应 WinUI 的 <c>MenuItemContainerStyleSelector</c>。</summary>
    public StyleSelector? MenuItemContainerStyleSelector
    {
        get => ItemContainerStyleSelector;
        set => ItemContainerStyleSelector = value;
    }

    /// <summary>获取或设置箭头键移动焦点时是否同步选择并调用导航项。</summary>
    public ModernNavigationViewSelectionFollowsFocus SelectionFollowsFocus
    {
        get => (ModernNavigationViewSelectionFollowsFocus)GetValue(SelectionFollowsFocusProperty);
        set => SetValue(SelectionFollowsFocusProperty, value);
    }

    /// <summary>
    /// 获取或设置一个值，指示是否启用页面切换过渡动画。关闭后页面切换将立即完成。
    /// </summary>
    public bool IsAnimationEnabled
    {
        get => (bool)GetValue(IsAnimationEnabledProperty);
        set => SetValue(IsAnimationEnabledProperty, value);
    }

    /// <summary>
    /// 获取或设置框架内边距。
    /// </summary>
    public Thickness FrameMargin
    {
        get => (Thickness)GetValue(FrameMarginProperty);
        set => SetValue(FrameMarginProperty, value);
    }

    /// <summary>
    /// 当面板打开时引发。
    /// </summary>
    public event EventHandler<EventArgs>? PaneOpened;

    /// <summary>当 pane 开始关闭时引发，处理程序可以取消关闭。</summary>
    public event EventHandler<ModernNavigationViewPaneClosingEventArgs>? PaneClosing;

    /// <summary>当 pane 开始打开时引发。</summary>
    public event EventHandler<EventArgs>? PaneOpening;

    /// <summary>
    /// 当面板关闭时引发。
    /// </summary>
    public event EventHandler<EventArgs>? PaneClosed;

    /// <summary>当有效的 Expanded、Compact 或 Minimal 状态变化时引发。</summary>
    public event EventHandler<ModernNavigationViewDisplayModeChangedEventArgs>? DisplayModeChanged;

    /// <summary>
    /// 当选中项更改时引发。
    /// </summary>
    public event EventHandler<ModernNavigationViewSelectionChangedEventArgs>? SelectionChanged;

    /// <summary>
    /// 当菜单项被调用时引发。
    /// </summary>
    public event EventHandler<ModernNavigationViewItemInvokedEventArgs>? ItemInvoked;

    /// <summary>当导航条目被用户调用时引发，并提供条目、目标页和推荐转场。</summary>
    public event EventHandler<ModernNavigationViewItemInvokedEventArgs>? NavigationItemInvoked;

    /// <summary>当设置项被调用时引发，并提供可处理导航的设置项参数。</summary>
    public event EventHandler<ModernNavigationViewItemInvokedEventArgs>? SettingsInvoked;

    /// <summary>Occurs when a navigation item's child items are opening.</summary>
    public event EventHandler<ModernNavigationViewItemExpandingEventArgs>? Expanding;

    /// <summary>Occurs when a navigation item's child items have closed.</summary>
    public event EventHandler<ModernNavigationViewItemCollapsedEventArgs>? Collapsed;

    /// <summary>
    /// 当请求后退导航时引发。
    /// </summary>
    public event EventHandler<ModernNavigationViewBackRequestedEventArgs>? BackRequested;

    /// <summary>
    /// 刷新所有菜单项的本地化显示文本。
    /// </summary>
    public void RefreshLocalizedMenuText()
    {
        _topWidthsInvalid = true;
        TemplateSettings.Update(this);
        UpdatePaneButtonAutomation();
        foreach (var entry in AllEntries())
        {
            entry.RefreshDisplayText();
        }

        if (_topOverflowButton is not null)
            SetCurrentAutomationName(_topOverflowButton, TemplateSettings.OverflowButtonLabel);
        ScheduleTopNavigationLayout();
    }

    /// <summary>展开属于此视图的现代导航项及其可见子项。</summary>
    /// <param name="item">要展开的现代导航项。</param>
    /// <exception cref="ArgumentNullException"><paramref name="item"/> 为 null。</exception>
    public void Expand(ModernNavigationViewItem item) => SetNavigationItemExpanded(item, isExpanded: true);

    /// <summary>折叠属于此视图的现代导航项。</summary>
    /// <param name="item">要折叠的现代导航项。</param>
    /// <exception cref="ArgumentNullException"><paramref name="item"/> 为 null。</exception>
    public void Collapse(ModernNavigationViewItem item) => SetNavigationItemExpanded(item, isExpanded: false);

    /// <summary>展开属于此视图的 WPF-UI 兼容导航项。</summary>
    /// <param name="item">要展开的兼容导航项。</param>
    /// <exception cref="ArgumentNullException"><paramref name="item"/> 为 null。</exception>
    public void Expand(NavigationViewItem item) => SetNavigationItemExpanded(item, isExpanded: true);

    /// <summary>折叠属于此视图的 WPF-UI 兼容导航项。</summary>
    /// <param name="item">要折叠的兼容导航项。</param>
    /// <exception cref="ArgumentNullException"><paramref name="item"/> 为 null。</exception>
    public void Collapse(NavigationViewItem item) => SetNavigationItemExpanded(item, isExpanded: false);

    /// <summary>
    /// 如果当前没有选中项，则选中第一个可用的菜单项。
    /// </summary>
    /// <returns>如果执行了选择则为 <c>true</c>。</returns>
    public bool SelectFirstItemIfNoneSelected()
    {
        if (_selectedEntry is not null)
        {
            return false;
        }

        var entry = MenuEntries.FirstOrDefault(x => x.IsEnabled);
        return entry is not null && SelectEntryProgrammatically(entry);
    }

    private static void OnMenuItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ModernNavigationView)d).SetItemsSource(e.OldValue, e.NewValue, isFooter: false);
    }

    private static void OnFooterMenuItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ModernNavigationView)d).SetItemsSource(e.OldValue, e.NewValue, isFooter: true);
    }

    private static void OnIsPaneOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ModernNavigationView)d;
        if (!view._isPaneOpenChangingFromLayout) view._wasPaneManuallyClosed = !(bool)e.NewValue;
        if (!view._isSynchronizingSplitView) view.UpdatePaneOpenPresentation();
    }

    private static void OnPaneLengthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        navigationView.UpdateNavigationItemCompactPaneLengths();
        navigationView.UpdateAdaptiveTemplateLayout();
    }

    private static bool IsFiniteLength(object value) => value is double length && double.IsFinite(length);

    private static object CoerceNonNegativeLength(DependencyObject d, object value) => Math.Max(0D, (double)value);

    private static void OnAdaptiveThresholdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        navigationView.UpdateAdaptiveDisplayMode(navigationView.ActualWidth);
        navigationView.UpdateAdaptiveTemplateLayout();
    }

    private static void OnPaneDisplayModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        navigationView.StopSelectionIndicatorMotion();
        if (e.OldValue is ModernNavigationViewPaneDisplayMode.Top || e.NewValue is ModernNavigationViewPaneDisplayMode.Top)
            foreach (var entry in navigationView.AllEntries()) entry.IsExpanded = false;
        navigationView._wasPaneManuallyClosed = false;
        navigationView.UpdateAdaptiveDisplayMode(navigationView.ActualWidth);
        navigationView.UpdateAdaptiveTemplateLayout();
    }

    private static void OnIsPaneVisibleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        if (!(bool)e.NewValue && navigationView.IsPaneOpen)
            navigationView.SetPaneOpenFromLayout(false);
        else if ((bool)e.NewValue && navigationView.DisplayMode == ModernNavigationViewDisplayMode.Expanded && !navigationView._wasPaneManuallyClosed)
            navigationView.SetPaneOpenFromLayout(true);
        navigationView.UpdateAdaptiveTemplateLayout();
    }

    private static void OnOverflowLabelModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        navigationView.TemplateSettings.Update(navigationView);
        navigationView.ScheduleTopNavigationLayout();
    }

    private static void OnIsAnimationEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        navigationView.UpdateAdaptiveTemplateLayout();
    }

    private static void OnSelectedEntryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        if (navigationView._isUpdatingSelectedEntryProperty)
        {
            return;
        }

        var selectedEntry = (ModernNavigationEntry?)e.NewValue;
        if (selectedEntry is null)
        {
            navigationView.SetSelectedEntry(null, raiseSelectionChanged: true);
            return;
        }

        if (!navigationView.SelectEntryProgrammatically(selectedEntry))
        {
            navigationView.SyncSelectedEntryProperty(navigationView._selectedEntry);
        }
    }

    private static void OnSelectedItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        if (navigationView._isUpdatingSelectedItemProperty)
            return;

        if (e.NewValue is null)
        {
            navigationView.SetSelectedEntry(null, raiseSelectionChanged: true);
            return;
        }

        var entry = navigationView.AllEntries().FirstOrDefault(candidate =>
            ReferenceEquals(candidate, e.NewValue) || AreSameSourceItem(candidate.SourceItem, e.NewValue));
        if (entry is null || !navigationView.SelectEntryProgrammatically(entry))
            navigationView.SyncSelectedItemProperty(navigationView._selectedEntry?.SourceItem);
    }

    private static void OnNavigationItemTemplateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        if (e.Property == ItemTemplateProperty || e.Property == ItemTemplateSelectorProperty)
            navigationView.RebuildTemplatedEntries();
        navigationView._topWidthsInvalid = true;
        navigationView.RefreshNavigationItemPresentations();
        navigationView.ScheduleTopNavigationLayout();
    }

    private void RebuildTemplatedEntries()
    {
        var selectedSource = _selectedEntry?.SourceItem;
        Refresh(MenuEntries);
        Refresh(FooterMenuEntries);
        RefreshEntryCommands();
        SetSelectedEntry(AllEntries().FirstOrDefault(entry => AreSameSourceItem(entry.SourceItem, selectedSource)), true);

        void Refresh(ObservableCollection<ModernNavigationEntry> entries)
        {
            for (var index = 0; index < entries.Count; index++)
            {
                var previous = entries[index];
                if (previous.SourceItem is not ModernNavigationViewItemBase and not NavigationViewItem and not Type)
                {
                    var replacement = ModernNavigationEntry.FromSource(previous.SourceItem, previous.IsFooter, this);
                    replacement.Parent = previous.Parent;
                    replacement.AttachTo(this);
                    entries[index] = replacement;
                    previous.Dispose();
                }
                else Refresh(previous.Children);
            }
        }
    }

    private void RefreshNavigationItemPresentations()
    {
        var pending = new Stack<DependencyObject>();
        var visited = new HashSet<DependencyObject>();
        pending.Push(this);

        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
                continue;

            if (current is FrameworkElement element
                && System.Windows.Data.BindingOperations.GetBindingExpression(element, FrameworkElement.StyleProperty) is { } styleBinding
                && styleBinding.ParentBinding.Converter is ModernNavigationContainerStyleConverter)
            {
                styleBinding.UpdateTarget();
            }

            if (current is System.Windows.Controls.Primitives.Popup { Child: { } popupChild })
                pending.Push(popupChild);

            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                var visualChildren = VisualTreeHelper.GetChildrenCount(current);
                for (var index = 0; index < visualChildren; index++)
                    pending.Push(VisualTreeHelper.GetChild(current, index));
            }

            foreach (var logicalChild in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
                pending.Push(logicalChild);
        }
    }

    private static void OnBackButtonVisibilityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ModernNavigationView)d).UpdateBackButtonVisibility();

    private static void OnIsBackEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ModernNavigationView)d).UpdateBackButtonVisibility();

    private void UpdateBackButtonVisibility()
    {
        TemplateSettings.Update(this);
        UpdateTemplateVisualStates();
        if (_backButton is null)
            return;

        _backButton.IsEnabled = IsBackEnabled;
    }

    private static void OnSettingsItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ModernNavigationView)d).UpdateSettingsEntry();
    }

    private void UpdateSettingsEntry()
    {
        var previousEntries = SettingsMenuEntries.ToArray();
        var item = SettingsItem ?? _defaultSettingsItem;
        ReconcileEntries(
            IsSettingsVisible ? new object?[] { item } : Array.Empty<object?>(),
            SettingsMenuEntries,
            isFooter: true);
        foreach (var entry in SettingsMenuEntries)
            entry.AttachTo(this);
        foreach (var removedEntry in previousEntries.Where(entry => !SettingsMenuEntries.Contains(entry)))
            removedEntry.Dispose();

        if (_selectedEntry is not null)
        {
            var selected = AllEntries().FirstOrDefault(entry => IsSameEntry(entry, _selectedEntry));
            SetSelectedEntry(selected, raiseSelectionChanged: false);
        }
        RefreshEntryCommands();
        ScheduleTopNavigationLayout();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateAutoSuggestBoxSubscription();
        AttachGamepadInput();
        LayoutUpdated -= OnTitleBarLayoutUpdated;
        LayoutUpdated += OnTitleBarLayoutUpdated;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersStaticPropertyChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersStaticPropertyChanged;
        SetValue(IsSystemHighContrastPropertyKey, SystemParameters.HighContrast);
        UpdateSplitViewTemplateParts();
        UpdateAdaptiveDisplayMode(ActualWidth);

        LocalizeDictionary.Instance.PropertyChanged += OnLocalizeDictionaryPropertyChanged;
        RefreshLocalizedMenuText();
        ScheduleTopNavigationLayout();

    }

    private void UpdateSplitViewTemplateParts()
    {
        if (_paneSearchButton is not null)
            _paneSearchButton.Click -= OnPaneSearchButtonClick;
        _paneSearchButton = FindNamedDescendant(_splitView?.Pane as DependencyObject, "PART_PaneSearchButton") as System.Windows.Controls.Button;
        if (_paneSearchButton is not null)
            _paneSearchButton.Click += OnPaneSearchButtonClick;
        _paneContentGrid ??= (_splitView?.Pane as Border)?.Child as Grid
            ?? FindNamedDescendant(_splitView?.Pane as DependencyObject, "PART_PaneContentGrid") as Grid
            ?? GetTemplateChild("PART_PaneContentGrid") as Grid;
        _minimalPaneToggleButton ??= FindNamedDescendant(_splitView?.Content as DependencyObject, "PART_MinimalPaneToggleButton") as System.Windows.Controls.Button;
        _backButton ??= FindNamedDescendant(_splitView?.Content as DependencyObject, "PART_BackButton") as System.Windows.Controls.Button;
        _minimalPaneToggleButton ??= GetTemplateChild("PART_MinimalPaneToggleButton") as System.Windows.Controls.Button;
        _backButton ??= GetTemplateChild("PART_BackButton") as System.Windows.Controls.Button;
        if (_minimalPaneToggleButton is not null)
            _minimalPaneToggleButton.Click -= OnMinimalPaneToggleClick;
        if (_backButton is not null)
            _backButton.Click -= OnBackButtonClick;
        if (_minimalPaneToggleButton is not null)
            _minimalPaneToggleButton.Click += OnMinimalPaneToggleClick;
        if (_backButton is not null)
            _backButton.Click += OnBackButtonClick;
        if (_backButton is not null)
            SetCurrentAutomationName(_backButton, "Back");
    }

    private void OnPaneSearchButtonClick(object sender, RoutedEventArgs e)
    {
        SetCurrentValue(IsPaneOpenProperty, true);
        AutoSuggestBox?.Focus();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachAutoSuggestBox();
        DetachGamepadInput();
        LayoutUpdated -= OnTitleBarLayoutUpdated;
        StopSelectionIndicatorMotion();
        _activeSelectionIndicator = null;
        LayoutUpdated -= OnTopOverflowSelectionLayoutUpdated;
        ClearPendingTopOverflowSelectionAnimation();
        SystemParameters.StaticPropertyChanged -= OnSystemParametersStaticPropertyChanged;
        LocalizeDictionary.Instance.PropertyChanged -= OnLocalizeDictionaryPropertyChanged;
        if (_topNavigationLayoutOperation?.Status == DispatcherOperationStatus.Pending)
            _topNavigationLayoutOperation.Abort();
        _topNavigationLayoutOperation = null;
        if (_topOverflowPopup is not null)
            _topOverflowPopup.IsOpen = false;
        SetCurrentValue(ActualPaneLengthProperty, _splitView?.ActualPaneLength ?? GetTargetPaneLength());
    }

    private void OnSystemParametersStaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != nameof(SystemParameters.HighContrast))
            return;

        void UpdateHighContrastState() => SetValue(IsSystemHighContrastPropertyKey, SystemParameters.HighContrast);
        if (Dispatcher.CheckAccess())
            UpdateHighContrastState();
        else
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(UpdateHighContrastState));
    }

    private void OnNavigationPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape
            && PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top
            && e.OriginalSource is DependencyObject focusedElement
            && FindNavigationEntry(focusedElement) is { IsExpanded: true } expandedTopEntry)
        {
            expandedTopEntry.IsExpanded = false;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && IsPaneInOverlayMode() && IsPaneOpen && IsLightDismissEnabled)
        {
            SetCurrentValue(IsPaneOpenProperty, false);
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.Left || e.Key == Key.System && e.SystemKey == Key.Left) && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)
            && IsPaneOpen && IsLightDismissEnabled && IsPaneInOverlayMode())
        {
            SetCurrentValue(IsPaneOpenProperty, false);
            e.Handled = true;
            return;
        }

        if (PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top)
        {
            HandleTopNavigationDirectionalFocus(e);
            return;
        }

        if (e.OriginalSource is not DependencyObject source
            || FindNavigationEntry(source) is not { } entry)
            return;

        switch (e.Key)
        {
            case Key.Up:
                MoveFocusToAdjacentEntry(entry, -1, e);
                break;
            case Key.Down:
                MoveFocusToAdjacentEntry(entry, 1, e);
                break;
            case Key.Home:
                MoveFocusToBoundaryEntry(first: true, e);
                break;
            case Key.End:
                MoveFocusToBoundaryEntry(first: false, e);
                break;
            case Key.Right when entry.HasChildren && !entry.IsExpanded:
                entry.IsExpanded = true;
                FocusChildEntry(entry);
                e.Handled = true;
                break;
            case Key.Left when entry.IsExpanded:
                entry.IsExpanded = false;
                e.Handled = true;
                break;
            case Key.Left when entry.Parent is { } parent:
                FocusNavigationEntry(parent);
                e.Handled = true;
                break;
            case Key.Left:
                if (TryMoveFocusInDirection(entry, FocusNavigationDirection.Left))
                    e.Handled = true;
                break;
            case Key.Right:
                if (TryMoveFocusInDirection(entry, FocusNavigationDirection.Right))
                    e.Handled = true;
                break;
        }
    }

    private void HandleTopNavigationDirectionalFocus(KeyEventArgs args)
    {
        if (args.OriginalSource is not DependencyObject source) return;
        var entry = FindNavigationEntry(source);
        if (entry is not null && Keyboard.FocusedElement is not ToggleButton)
        {
            if (args.Key == Key.Down && entry.HasChildren)
            {
                entry.IsExpanded = true;
                FocusChildEntry(entry);
                args.Handled = true;
                return;
            }
            var entries = PrimaryMenuEntries.Concat(FooterMenuEntries).Concat(SettingsMenuEntries).Where(IsKeyboardFocusableEntry).ToList();
            var index = entries.IndexOf(entry);
            var offset = args.Key == Key.Left ? -1 : args.Key == Key.Right ? 1 : 0;
            if (FlowDirection == FlowDirection.RightToLeft) offset = -offset;
            var next = index + offset;
            if (args.Key is Key.Home or Key.End)
            {
                entries = (entry.IsFooter ? FooterMenuEntries.Concat(SettingsMenuEntries) : PrimaryMenuEntries).Where(IsKeyboardFocusableEntry).ToList();
                next = args.Key == Key.Home ? 0 : entries.Count - 1;
            }
            else if (offset == 0) return;
            if (index >= 0 && next >= 0 && next < entries.Count && FocusNavigationEntry(entries[next]))
            {
                FollowKeyboardFocus(entries[next]);
                args.Handled = true;
                return;
            }
        }
        if (args.Key is not (Key.Left or Key.Right)) return;
        var direction = args.Key == Key.Left ? FocusNavigationDirection.Left : FocusNavigationDirection.Right;
        if (Keyboard.FocusedElement is UIElement focused && TryFocusTopNavigationDirectionalTarget(focused, direction)) args.Handled = true;
    }

    private void MoveFocusToAdjacentEntry(ModernNavigationEntry currentEntry, int direction, KeyEventArgs args)
    {
        var focusDirection = direction < 0 ? FocusNavigationDirection.Up : FocusNavigationDirection.Down;
        if (TryMoveFocusInDirection(currentEntry, focusDirection))
        {
            args.Handled = true;
            return;
        }

        var entries = GetVisibleSideEntries().Where(IsKeyboardFocusableEntry).ToArray();
        var index = Array.IndexOf(entries, currentEntry);
        var nextIndex = index + direction;
        if (index < 0 || nextIndex < 0 || nextIndex >= entries.Length)
            return;

        if (!FocusNavigationEntry(entries[nextIndex]))
            return;

        FollowKeyboardFocus(entries[nextIndex]);
        args.Handled = true;
    }

    private bool TryMoveFocusInDirection(ModernNavigationEntry currentEntry, FocusNavigationDirection direction)
    {
        var navigationItem = FindNavigationButton(this, currentEntry) as UIElement
            ?? FindNavigationContainer(this, currentEntry) as UIElement;
        if (navigationItem is null || !navigationItem.IsVisible || !navigationItem.IsEnabled)
            return false;

        return TryFocusSpatialNavigationTarget(navigationItem, direction);
    }

    private bool TryFocusSpatialNavigationTarget(
        UIElement origin,
        FocusNavigationDirection direction) =>
        TryFocusSpatialTarget(origin, direction, candidate =>
            FindNavigationEntry(candidate) is null && IsNavigationFocusRedirectionTarget(candidate));

    private bool TryFocusTopNavigationDirectionalTarget(UIElement origin, FocusNavigationDirection direction) =>
        TryFocusSpatialTarget(origin, direction, candidate =>
            IsTopNavigationEntryTarget(candidate)
            || (FindNavigationEntry(candidate) is null && IsNavigationFocusRedirectionTarget(candidate)));

    private bool TryFocusSpatialTarget(
        UIElement origin,
        FocusNavigationDirection direction,
        Func<UIElement, bool> isFocusTarget)
    {
        Rect originBounds;
        try
        {
            originBounds = origin.TransformToAncestor(this).TransformBounds(new Rect(origin.RenderSize));
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        UIElement? nearestCandidate = null;
        var nearestPrimaryDistance = double.PositiveInfinity;
        var nearestSecondaryDistance = double.PositiveInfinity;
        var pending = new Stack<DependencyObject>();
        var visited = new HashSet<DependencyObject>();
        pending.Push(this);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current))
                continue;

            if (current is UIElement candidate
                && !ReferenceEquals(candidate, origin)
                && candidate.Focusable
                && KeyboardNavigation.GetIsTabStop(candidate)
                && candidate.IsEnabled
                && candidate.IsVisible
                && IsFocusableNavigationTarget(candidate)
                && isFocusTarget(candidate)
                && !IsWithinNavigationContent(candidate))
            {
                var candidateEntry = FindNavigationEntry(candidate);
                if (candidateEntry is not null && !IsKeyboardFocusableEntry(candidateEntry))
                    continue;

                Rect bounds;
                try
                {
                    bounds = candidate.TransformToAncestor(this).TransformBounds(new Rect(candidate.RenderSize));
                }
                catch (InvalidOperationException)
                {
                    bounds = Rect.Empty;
                }

                if (!bounds.IsEmpty && TryGetDirectionalDistance(originBounds, bounds, direction, out var primaryDistance, out var secondaryDistance)
                    && (primaryDistance < nearestPrimaryDistance
                        || (primaryDistance == nearestPrimaryDistance && secondaryDistance < nearestSecondaryDistance)))
                {
                    nearestCandidate = candidate;
                    nearestPrimaryDistance = primaryDistance;
                    nearestSecondaryDistance = secondaryDistance;
                }
            }

            for (var index = VisualTreeHelper.GetChildrenCount(current) - 1; index >= 0; index--)
                pending.Push(VisualTreeHelper.GetChild(current, index));
        }

        if (nearestCandidate is null || !nearestCandidate.Focus())
            return false;

        if (Keyboard.FocusedElement is DependencyObject focusedElement
            && FindNavigationEntry(focusedElement) is { } focusedEntry)
        {
            FollowKeyboardFocus(focusedEntry);
        }

        return true;
    }

    private static bool IsFocusableNavigationTarget(UIElement candidate) =>
        candidate is not (ItemsControl or ScrollViewer or Panel or Decorator or ContentPresenter);

    private static bool TryGetDirectionalDistance(
        Rect origin,
        Rect candidate,
        FocusNavigationDirection direction,
        out double primaryDistance,
        out double secondaryDistance)
    {
        var originCenterX = origin.Left + origin.Width / 2;
        var originCenterY = origin.Top + origin.Height / 2;
        var candidateCenterX = candidate.Left + candidate.Width / 2;
        var candidateCenterY = candidate.Top + candidate.Height / 2;

        switch (direction)
        {
            case FocusNavigationDirection.Up when candidateCenterY < originCenterY:
            case FocusNavigationDirection.Down when candidateCenterY > originCenterY:
                primaryDistance = Math.Abs(candidateCenterY - originCenterY);
                secondaryDistance = Math.Abs(candidateCenterX - originCenterX);
                return true;
            case FocusNavigationDirection.Left when candidateCenterX < originCenterX:
            case FocusNavigationDirection.Right when candidateCenterX > originCenterX:
                primaryDistance = Math.Abs(candidateCenterX - originCenterX);
                secondaryDistance = Math.Abs(candidateCenterY - originCenterY);
                return true;
            default:
                primaryDistance = 0;
                secondaryDistance = 0;
                return false;
        }
    }

    private bool IsWithinNavigationContent(DependencyObject target)
    {
        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = target;
        while (current is not null && visited.Add(current))
        {
            if (Content is not null
                && !ReferenceEquals(current, this)
                && (ReferenceEquals(current, Content)
                    || current is ContentPresenter presenter && ReferenceEquals(presenter.Content, Content)))
            {
                return true;
            }

            if (current is FrameworkElement { Name: "PART_ContentRoot" })
                return true;

            if (ReferenceEquals(current, this))
                return false;

            current = GetNavigationParent(current);
        }

        return false;
    }

    private bool IsNavigationFocusRedirectionTarget(DependencyObject target)
    {
        if (target is ScrollBar)
            return false;

        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = target;
        while (current is not null && visited.Add(current))
        {
            if (ReferenceEquals(current, this))
                return !IsWithinNavigationContent(target);

            current = GetNavigationParent(current);
        }

        return false;
    }

    private bool IsTopNavigationFocusOrigin(DependencyObject target)
    {
        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = target;
        while (current is not null && visited.Add(current))
        {
            if (current is FrameworkElement { Name: "PART_TopPaneHeaderHost" or "PART_TopPaneCustomContentHost" or "PART_TopAutoSuggestBoxHost" or "PART_TopPaneFooterHost" or "PART_TopOverflowButton" })
                return true;

            if (ReferenceEquals(current, this))
                return false;

            current = GetNavigationParent(current);
        }

        return false;
    }

    private bool IsTopNavigationEntryTarget(DependencyObject target)
    {
        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = target;
        while (current is not null && visited.Add(current))
        {
            if (current is FrameworkElement { Name: "PART_TopItemsSelector" or "PART_TopFooterSelector" or "PART_TopSettingsSelector" })
                return FindNavigationEntry(target) is not null;

            if (ReferenceEquals(current, this))
                return false;

            current = GetNavigationParent(current);
        }

        return false;
    }

    private void MoveFocusToBoundaryEntry(bool first, KeyEventArgs args)
    {
        var entries = GetVisibleSideEntries().Where(IsKeyboardFocusableEntry).ToArray();
        if (entries.Length == 0)
            return;

        var entry = first ? entries[0] : entries[^1];
        if (!FocusNavigationEntry(entry))
            return;

        FollowKeyboardFocus(entry);
        args.Handled = true;
    }

    private void FocusChildEntry(ModernNavigationEntry parent)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var child = parent.Children.FirstOrDefault(IsKeyboardFocusableEntry);
            if (child is not null)
                FocusNavigationEntry(child);
        }));
    }

    internal bool FocusNavigationEntry(ModernNavigationEntry entry)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(this);
        while (pending.TryPop(out var node))
        {
            if (node is ListBox list && list.Items.Contains(entry)) { list.ScrollIntoView(entry); list.UpdateLayout(); }
            if (node is Popup { IsOpen: true, Child: { } child }) pending.Push(child);
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++) pending.Push(VisualTreeHelper.GetChild(node, index));
        }
        var target = FindNavigationButton(this, entry) as UIElement ?? FindNavigationContainer(this, entry) as UIElement;
        return target is { IsEnabled: true, IsVisible: true } && target.Focus();
    }

    private static bool IsKeyboardFocusableEntry(ModernNavigationEntry entry) =>
        entry.IsEnabled && !entry.IsHeader && !entry.IsSeparator;

    internal void FollowKeyboardFocus(ModernNavigationEntry entry)
    {
        if (SelectionFollowsFocus != ModernNavigationViewSelectionFollowsFocus.Enabled
            || !entry.SelectsOnInvoked
            || ReferenceEquals(_selectedEntry, entry))
        {
            return;
        }

        var wasExpanded = entry.IsExpanded;
        InvokeEntry(entry);
        if (entry.HasChildren)
            entry.IsExpanded = wasExpanded;
    }

    private IEnumerable<ModernNavigationEntry> GetVisibleSideEntries()
    {
        foreach (var root in MenuEntries.Concat(FooterMenuEntries).Concat(SettingsMenuEntries))
        {
            yield return root;
            if (root.IsExpanded)
            {
                foreach (var child in EnumerateExpandedChildren(root))
                    yield return child;
            }
        }
    }

    private static IEnumerable<ModernNavigationEntry> EnumerateExpandedChildren(ModernNavigationEntry parent)
    {
        foreach (var child in parent.Children)
        {
            yield return child;
            if (child.IsExpanded)
            {
                foreach (var descendant in EnumerateExpandedChildren(child))
                    yield return descendant;
            }
        }
    }

    private static ModernNavigationEntry? FindNavigationEntry(DependencyObject source)
    {
        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = source;
        while (current is not null && visited.Add(current))
        {
            if (current is FrameworkElement { DataContext: ModernNavigationEntry entry })
                return entry;

            current = GetNavigationParent(current);
        }

        return null;
    }

    private static DependencyObject? GetNavigationParent(DependencyObject element) =>
        element is ContentElement content
            ? ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent
            : (element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : null)
                ?? LogicalTreeHelper.GetParent(element) ?? (element as FrameworkElement)?.TemplatedParent;

    private static System.Windows.Controls.Button? FindNavigationButton(DependencyObject parent, ModernNavigationEntry entry)
    {
        var visited = new HashSet<DependencyObject>();
        var pending = new Stack<DependencyObject>();
        pending.Push(parent);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current))
                continue;
            if (current is System.Windows.Controls.Button button && ReferenceEquals(button.DataContext, entry))
                return button;
            if (current is Popup { IsOpen: true, Child: { } popupChild }) pending.Push(popupChild);
            for (var index = VisualTreeHelper.GetChildrenCount(current) - 1; index >= 0; index--)
                pending.Push(VisualTreeHelper.GetChild(current, index));
        }

        return null;
    }

    private static DependencyObject? FindNavigationContainer(DependencyObject parent, ModernNavigationEntry entry)
    {
        var visited = new HashSet<DependencyObject>();
        var pending = new Stack<DependencyObject>();
        pending.Push(parent);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current))
                continue;
            if (current is ListBoxItem listBoxItem && ReferenceEquals(listBoxItem.DataContext, entry))
                return listBoxItem;
            if (current is ContentPresenter presenter
                && (ReferenceEquals(presenter.Content, entry) || ReferenceEquals(presenter.DataContext, entry)))
            {
                return presenter;
            }
            if (current is Popup { IsOpen: true, Child: { } popupChild }) pending.Push(popupChild);
            for (var index = VisualTreeHelper.GetChildrenCount(current) - 1; index >= 0; index--)
                pending.Push(VisualTreeHelper.GetChild(current, index));
        }

        return null;
    }

    private void OnLocalizeDictionaryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(LocalizeDictionary.Culture)
            || e.PropertyName == nameof(LocalizeDictionary.CurrentCulture))
        {
            RefreshLocalizedMenuText();
        }
    }

    private void SetNavigationItemExpanded(object item, bool isExpanded)
    {
        ArgumentNullException.ThrowIfNull(item);
        var entry = item is DependencyObject container ? FindNavigationEntry(container) : null;
        entry ??= AllEntries().FirstOrDefault(candidate => ReferenceEquals(candidate.SourceItem, item));
        if (entry?.HasChildren == true)
            entry.IsExpanded = isExpanded;
    }

    private void SyncSelectedEntryProperty(ModernNavigationEntry? entry)
    {
        if (ReferenceEquals(SelectedEntry, entry))
        {
            return;
        }

        _isUpdatingSelectedEntryProperty = true;
        try
        {
            SetCurrentValue(SelectedEntryProperty, entry);
        }
        finally
        {
            _isUpdatingSelectedEntryProperty = false;
        }
    }

    private void SyncSelectedItemProperty(object? item)
    {
        if (ReferenceEquals(SelectedItem, item))
            return;

        _isUpdatingSelectedItemProperty = true;
        try
        {
            SetCurrentValue(SelectedItemProperty, item);
        }
        finally
        {
            _isUpdatingSelectedItemProperty = false;
        }
    }

    private IEnumerable<ModernNavigationEntry> AllEntries() =>
        EnumerateEntryTree(MenuEntries)
            .Concat(EnumerateEntryTree(FooterMenuEntries))
            .Concat(EnumerateEntryTree(SettingsMenuEntries));

    private void UpdateNavigationItemCompactPaneLengths()
    {
        foreach (var entry in AllEntries())
            entry.SourceModernNavigationViewItem?.SetCompactPaneLength(CompactPaneLength);
    }

    private void UpdateSideNavigationTabStop()
    {
        var visibleEntries = EnumerateVisibleEntries(MenuEntries)
            .Concat(EnumerateVisibleEntries(FooterMenuEntries))
            .Concat(EnumerateVisibleEntries(SettingsMenuEntries))
            .Where(entry => entry.IsEnabled && !entry.IsHeader && !entry.IsSeparator)
            .ToArray();
        var tabStop = _selectedEntry;
        while (tabStop is not null && !visibleEntries.Contains(tabStop)) tabStop = tabStop.Parent;
        tabStop ??= visibleEntries.FirstOrDefault();
        foreach (var entry in AllEntries())
            entry.IsTabStop = ReferenceEquals(entry, tabStop);
    }

    private static IEnumerable<ModernNavigationEntry> EnumerateVisibleEntries(IEnumerable<ModernNavigationEntry> entries)
    {
        foreach (var entry in entries)
        {
            yield return entry;
            if (!entry.IsExpanded || entry.IsChildrenInFlyout)
                continue;
            foreach (var descendant in EnumerateVisibleEntries(entry.Children))
                yield return descendant;
        }
    }

    private void RefreshEntryCommands()
    {
        var orderedEntries = AllEntries().ToArray();
        var entries = orderedEntries.ToHashSet();
        foreach (var removedEntry in _observedEntries.Except(entries).ToArray())
        {
            removedEntry.PropertyChanged -= NavigationEntry_OnPropertyChanged;
            removedEntry.Children.CollectionChanged -= NavigationEntryChildren_OnCollectionChanged;
            _observedEntries.Remove(removedEntry);
        }

        foreach (var entry in entries)
        {
            entry.NavigationCommand = NavigateEntryCommand;
            entry.ToggleChildrenCommand = ToggleEntryExpandedCommand;
            entry.SourceModernNavigationViewItem?.SetCompactPaneLength(CompactPaneLength);
            if (_observedEntries.Add(entry))
            {
                entry.PropertyChanged += NavigationEntry_OnPropertyChanged;
                entry.Children.CollectionChanged += NavigationEntryChildren_OnCollectionChanged;
            }
        }

        if (_selectedEntry is not null && !entries.Contains(_selectedEntry))
            SetSelectedEntry(null, raiseSelectionChanged: false);
        else if (_selectedEntry is null)
        {
            var preselectedEntry = orderedEntries.FirstOrDefault(entry =>
                entry.IsSelected && entry.IsEnabled && !entry.IsHeader && !entry.IsSeparator);
            if (preselectedEntry is not null)
                SetSelectedEntry(preselectedEntry, raiseSelectionChanged: false);
        }

        UpdateSideNavigationTabStop();
        RefreshVisibleSideEntries();
    }

    private void RefreshVisibleSideEntries()
    {
        if (PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top)
        {
            VisibleMenuEntries.Clear();
            VisibleFooterMenuEntries.Clear();
            VisibleSettingsMenuEntries.Clear();
            VisibleFooterGroupEntries.Clear();
            return;
        }
        ReconcileEntries(EnumerateVisibleEntries(MenuEntries).Cast<object?>(), VisibleMenuEntries, isFooter: false);
        ReconcileEntries(EnumerateVisibleEntries(FooterMenuEntries).Cast<object?>(), VisibleFooterMenuEntries, isFooter: true);
        ReconcileEntries(EnumerateVisibleEntries(SettingsMenuEntries).Cast<object?>(), VisibleSettingsMenuEntries, isFooter: true);
        ReconcileEntries(VisibleFooterMenuEntries.Concat(VisibleSettingsMenuEntries).Cast<object?>(), VisibleFooterGroupEntries, isFooter: true);
    }

    private void NavigationEntryChildren_OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshEntryCommands();
        ScheduleTopNavigationLayout();
    }

    private void NavigationEntry_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isUpdatingSelectionEntries && e.PropertyName == nameof(ModernNavigationEntry.IsSelected)
            && sender is ModernNavigationEntry selectionEntry)
        {
            if (selectionEntry.IsSelected && selectionEntry.IsEnabled && !selectionEntry.IsHeader && !selectionEntry.IsSeparator)
            {
                if (!ReferenceEquals(_selectedEntry, selectionEntry))
                    SetSelectedEntry(selectionEntry, raiseSelectionChanged: true);
            }
            else if (!selectionEntry.IsSelected && ReferenceEquals(_selectedEntry, selectionEntry))
            {
                SetSelectedEntry(null, raiseSelectionChanged: true);
            }
        }

        if (e.PropertyName == nameof(ModernNavigationEntry.IsExpanded) && sender is ModernNavigationEntry expandedEntry)
        {
            if (expandedEntry.IsExpanded)
                Expanding?.Invoke(this, new ModernNavigationViewItemExpandingEventArgs(expandedEntry));
            else
                Collapsed?.Invoke(this, new ModernNavigationViewItemCollapsedEventArgs(expandedEntry));
        }
        if (e.PropertyName == nameof(ModernNavigationEntry.HasChildren))
            RefreshEntryCommands();
        if (e.PropertyName == nameof(ModernNavigationEntry.IsExpanded))
        {
            StopSelectionIndicatorMotion();
            RefreshVisibleSideEntries();
            UpdateSideNavigationTabStop();
        }
        if (e.PropertyName is nameof(ModernNavigationEntry.HasChildren)
            or nameof(ModernNavigationEntry.DisplayText)
            or nameof(ModernNavigationEntry.Icon)
            or nameof(ModernNavigationEntry.InfoBadge)
            or nameof(ModernNavigationEntry.DisplayContent))
        {
            if (sender is ModernNavigationEntry changedEntry && MenuEntries.Contains(changedEntry))
                _topDirtyWidths.Add(changedEntry);
            ScheduleTopNavigationLayout();
        }
    }

    private static IEnumerable<ModernNavigationEntry> EnumerateEntryTree(IEnumerable<ModernNavigationEntry> entries)
    {
        foreach (var entry in entries)
        {
            yield return entry;
            foreach (var child in EnumerateEntryTree(entry.Children))
                yield return child;
        }
    }

    private static bool IsTagMatch(ModernNavigationEntry entry, string pageIdOrTargetTag)
    {
        if (string.Equals(entry.TargetPageTag, pageIdOrTargetTag, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (entry.SourceNavigationViewItem is not null
            && string.Equals(entry.SourceNavigationViewItem.Id, pageIdOrTargetTag, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return entry.SourceItem is FrameworkElement element
            && string.Equals(element.Tag?.ToString(), pageIdOrTargetTag, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameEntry(ModernNavigationEntry left, ModernNavigationEntry right)
        => AreSameSourceItem(left.SourceItem, right.SourceItem);

    private static IEnumerable<object> EnumerateItems(object? source)
    {
        if (source is null)
        {
            yield break;
        }

        if (source is IEnumerable enumerable and not string)
        {
            foreach (var item in enumerable)
            {
                yield return item;
            }

            yield break;
        }

        yield return source;
    }

    private double GetTargetPaneLength()
    {
        var compact = CompactPaneLength;
        var open = ActualWidth > 0 ? Math.Min(OpenPaneLength, ActualWidth) : OpenPaneLength;
        if (!IsPaneVisible || PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top)
            return 0;
        if (IsMinimalMode)
            return IsPaneOpen ? open : 0;
        return IsPaneOpen ? open : compact;
    }

    private bool IsPaneInOverlayMode() =>
        PaneDisplayMode != ModernNavigationViewPaneDisplayMode.Top
        && IsPaneVisible
        && DisplayMode is ModernNavigationViewDisplayMode.Minimal or ModernNavigationViewDisplayMode.Compact;
}
