#nullable enable

using System.ComponentModel;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using neo_bpsys_wpf.Helpers;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>
/// 表示 <see cref="ModernNavigationView"/> 中的一个导航条目。
/// </summary>
public sealed class ModernNavigationEntry : INotifyPropertyChanged
{
    private readonly List<(DependencyPropertyDescriptor Descriptor, object Source, EventHandler Handler)> _propertyObservers = [];
    private string _displayText = string.Empty;
    private object? _content;
    private object? _icon;
    private Type? _targetPageType;
    private string? _targetPageTag;
    private bool _isEnabled;
    private bool _isSelected;
    private bool _isTabStop;
    private bool _isExpanded;
    private bool _isChildSelected;
    private bool _selectsOnInvoked = true;
    private bool _hasChildren;
    private bool _updatingSourceExpansion;
    private bool _updatingSourceSelection;
    private IEnumerable? _childrenSource;
    private ModernNavigationEntry? _parent;
    private WeakReference<ModernNavigationView>? _navigationView;

    private static readonly DependencyProperty[] LegacyNavigationItemStateProperties =
    [
        NavigationViewItem.IconProperty,
        NavigationViewItem.TargetPageTypeProperty,
        NavigationViewItem.TargetPageTagProperty,
        NavigationViewItem.InfoBadgeProperty,
        NavigationViewItem.IsActiveProperty,
        FrameworkElement.TagProperty,
        UIElement.IsEnabledProperty
    ];

    private static readonly DependencyProperty[] ModernNavigationItemStateProperties =
    [
        ModernNavigationViewItemBase.IsSelectedProperty,
        ModernNavigationViewItem.HasUnrealizedChildrenProperty,
        ModernNavigationViewItem.IsChildSelectedProperty,
        ModernNavigationViewItem.SelectsOnInvokedProperty,
        ModernNavigationViewItem.IconProperty,
        ModernNavigationViewItem.TargetPageTypeProperty,
        ModernNavigationViewItem.TargetPageTagProperty,
        ModernNavigationViewItem.InfoBadgeProperty,
        FrameworkElement.TagProperty,
        UIElement.IsEnabledProperty
    ];

    /// <summary>
    /// 初始化 <see cref="ModernNavigationEntry"/> 的新实例。
    /// </summary>
    /// <param name="sourceItem">源项对象。</param>
    /// <param name="content">显示内容。</param>
    /// <param name="icon">图标。</param>
    /// <param name="targetPageType">目标页面类型。</param>
    /// <param name="targetPageTag">目标页面标签。</param>
    /// <param name="isFooter">是否为底部菜单项。</param>
    /// <param name="isEnabled">是否启用。</param>
    public ModernNavigationEntry(
        object sourceItem,
        object? content,
        object? icon,
        Type? targetPageType,
        string? targetPageTag,
        bool isFooter,
        bool isEnabled,
        bool isHeader = false,
        bool isSeparator = false)
    {
        var identity = sourceItem as EntrySource;
        SourceItem = identity?.Item ?? sourceItem;
        if (identity?.Owner is { } owner) _navigationView = new(owner);
        _content = content;
        _icon = icon;
        _targetPageType = targetPageType;
        _targetPageTag = targetPageTag;
        IsFooter = isFooter;
        _isEnabled = isEnabled;
        IsHeader = isHeader;
        IsSeparator = isSeparator;
        SourceNavigationViewItem = SourceItem as NavigationViewItem;
        SourceModernNavigationViewItem = identity?.Container ?? SourceItem as ModernNavigationViewItem;
        if (SourceModernNavigationViewItem is not null)
        {
            _icon = SourceModernNavigationViewItem.Icon;
            _targetPageType = SourceModernNavigationViewItem.TargetPageType;
            _targetPageTag = SourceModernNavigationViewItem.TargetPageTag ?? SourceModernNavigationViewItem.Tag?.ToString();
            _isEnabled = SourceModernNavigationViewItem.IsEnabled;
            _isSelected = SourceModernNavigationViewItem.IsSelected;
            _isChildSelected = SourceModernNavigationViewItem.IsChildSelected;
        }
        else if (SourceNavigationViewItem is not null)
        {
            _isSelected = SourceNavigationViewItem.IsActive;
        }
        SelectsOnInvoked = isHeader || isSeparator ? false : SourceModernNavigationViewItem?.SelectsOnInvoked ?? true;
        if (SourceNavigationViewItem is not null || SourceModernNavigationViewItem is not null)
        {
            _isExpanded = SourceNavigationViewItem?.IsExpanded ?? SourceModernNavigationViewItem?.IsExpanded ?? false;
            if (SourceNavigationViewItem is { } legacy)
            {
                Observe(legacy, ContentControl.ContentProperty, static entry => entry.OnSourceContentChanged(null, EventArgs.Empty));
                Observe(legacy, NavigationViewItem.MenuItemsSourceProperty, static entry => entry.OnMenuItemsSourceChanged(null, EventArgs.Empty));
                Observe(legacy, NavigationViewItem.IsExpandedProperty, static entry => entry.OnSourceIsExpandedChanged(null, EventArgs.Empty));
                foreach (var property in LegacyNavigationItemStateProperties)
                    Observe(legacy, property, static entry => entry.OnLegacyNavigationItemStateChanged(null, EventArgs.Empty));
            }
            if (SourceModernNavigationViewItem is { } modern)
            {
                Observe(modern, ContentControl.ContentProperty, static entry => entry.OnSourceContentChanged(null, EventArgs.Empty));
                Observe(modern, ModernNavigationViewItem.MenuItemsSourceProperty, static entry => entry.OnMenuItemsSourceChanged(null, EventArgs.Empty));
                Observe(modern, ModernNavigationViewItem.IsExpandedProperty, static entry => entry.OnSourceIsExpandedChanged(null, EventArgs.Empty));
                foreach (var property in ModernNavigationItemStateProperties)
                    Observe(modern, property, static entry => entry.OnSourceNavigationItemStateChanged(null, EventArgs.Empty));
            }
            AttachChildrenSource();
        }
        if (SourceItem is INotifyPropertyChanged observedSource)
            PropertyChangedEventManager.AddHandler(observedSource, OnSourceDataChanged, string.Empty);
        RefreshDisplayText();
    }

    /// <summary>
    /// 获取源项对象。
    /// </summary>
    public object SourceItem { get; }

    /// <summary>
    /// 获取显示内容。
    /// </summary>
    public object? Content => SourceModernNavigationViewItem is not null
        ? SourceModernNavigationViewItem.Content
        : SourceNavigationViewItem is not null
            ? SourceNavigationViewItem.Content
            : _content;

    /// <summary>用于 WPF 内容呈现的值；字符串使用现有本地化结果，其他内容保持原对象。</summary>
    public object? DisplayContent => Content is string ? DisplayText : Content;

    /// <summary>
    /// 获取本地化键。
    /// </summary>
    public string? LocalizationKey { get; private set; }

    /// <summary>
    /// 获取显示文本（本地化后的文本）。
    /// </summary>
    public string DisplayText
    {
        get => _displayText;
        private set
        {
            if (_displayText == value)
            {
                return;
            }

            _displayText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayContent));
        }
    }

    /// <summary>
    /// 获取图标。
    /// </summary>
    public object? Icon
    {
        get => _icon;
        private set => SetObservedValue(ref _icon, value);
    }

    /// <summary>
    /// 获取目标页面类型。
    /// </summary>
    public Type? TargetPageType
    {
        get => _targetPageType;
        private set => SetObservedValue(ref _targetPageType, value);
    }

    /// <summary>
    /// 获取目标页面标签。
    /// </summary>
    public string? TargetPageTag
    {
        get => _targetPageTag;
        private set => SetObservedValue(ref _targetPageTag, value);
    }

    /// <summary>
    /// 获取一个值，指示是否为底部菜单项。
    /// </summary>
    public bool IsFooter { get; }

    /// <summary>获取该项是否为所属导航视图的 Settings 项。</summary>
    public bool IsSettingsItem => NavigationView?.SettingsMenuEntries.Contains(this) == true;

    /// <summary>获取该项是否为不参与选择的分组标题。</summary>
    public bool IsHeader { get; }

    /// <summary>获取该项是否为不参与选择的分隔符。</summary>
    public bool IsSeparator { get; }

    /// <summary>获取条目右侧的信息徽章。</summary>
    public object? InfoBadge => SourceNavigationViewItem?.InfoBadge ?? SourceModernNavigationViewItem?.InfoBadge;

    /// <summary>获取子导航项。</summary>
    public ObservableCollection<ModernNavigationEntry> Children { get; } = [];

    /// <summary>获取该项是否包含子导航项。</summary>
    public bool HasChildren
    {
        get => _hasChildren;
        private set
        {
            if (_hasChildren == value)
                return;
            _hasChildren = value;
            OnPropertyChanged();
        }
    }

    /// <summary>获取父导航项；根导航项为 null。</summary>
    public ModernNavigationEntry? Parent
    {
        get => _parent;
        internal set
        {
            if (ReferenceEquals(_parent, value))
                return;

            _parent = value;
            AttachTo(value?.NavigationView);
            OnPropertyChanged();
            NotifyDepthChanged();
        }
    }

    /// <summary>所属导航视图；通过弱引用关联，不延长宿主生命周期。</summary>
    public ModernNavigationView? NavigationView =>
        _navigationView is not null && _navigationView.TryGetTarget(out var navigationView)
            ? navigationView
            : null;

    /// <summary>当前呈现方式是否将子项显示在 Flyout 中。</summary>
    public bool IsChildrenInFlyout => NavigationView is { } view && (view.PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top
        || !view.IsPaneOpen && view.DisplayMode == ModernNavigationViewDisplayMode.Compact);

    internal void NotifyPanePresentationChanged()
    {
        OnPropertyChanged(nameof(IsChildrenInFlyout));
        OnPropertyChanged(nameof(Indentation));
    }

    internal void AttachTo(ModernNavigationView? navigationView)
    {
        _navigationView = navigationView is null ? null : new WeakReference<ModernNavigationView>(navigationView);
        OnPropertyChanged(nameof(IsSettingsItem));
        foreach (var child in Children)
            child.AttachTo(navigationView);
    }

    /// <summary>获取该项相对根导航项的层级深度。</summary>
    public int Depth => Parent is null ? 0 : Parent.Depth + 1;

    /// <summary>获取该项在展开式侧栏列表中的缩进量。</summary>
    public Thickness Indentation => new(Parent?.IsChildrenInFlyout == true ? 0 : Math.Max(0, Depth) * 31, 0, 0, 0);

    /// <summary>获取或设置该项是否展开子导航项。</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetIsExpanded(value, updateSource: true);
    }

    /// <summary>获取或设置该项是否包含当前选中的子项。</summary>
    public bool IsChildSelected
    {
        get => _isChildSelected;
        set
        {
            if (_isChildSelected == value)
                return;
            _isChildSelected = value;
            SourceModernNavigationViewItem?.SetCurrentValue(ModernNavigationViewItem.IsChildSelectedProperty, value);
            OnPropertyChanged();
        }
    }

    /// <summary>获取或设置调用该项时是否选择它。</summary>
    public bool SelectsOnInvoked
    {
        get => _selectsOnInvoked;
        set
        {
            if (_selectsOnInvoked == value)
                return;
            _selectsOnInvoked = value;
            SourceModernNavigationViewItem?.SetCurrentValue(ModernNavigationViewItem.SelectsOnInvokedProperty, value);
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 获取一个值，指示是否启用。
    /// </summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        private set => SetObservedValue(ref _isEnabled, value);
    }

    /// <summary>获取或设置用于调用此导航项的命令，由所属导航视图维护。</summary>
    public ICommand? NavigationCommand { get; internal set; }

    /// <summary>获取或设置用于展开或折叠子项的命令，由所属导航视图维护。</summary>
    public ICommand? ToggleChildrenCommand { get; internal set; }

    /// <summary>
    /// 获取源导航视图项。
    /// </summary>
    public NavigationViewItem? SourceNavigationViewItem { get; }

    /// <summary>获取现代导航项源对象。</summary>
    public ModernNavigationViewItem? SourceModernNavigationViewItem { get; }

    /// <summary>
    /// 获取或设置一个值，指示是否已选中。
    /// </summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            if (!_updatingSourceSelection && SourceModernNavigationViewItem is not null
                && SourceModernNavigationViewItem.IsSelected != value)
            {
                _updatingSourceSelection = true;
                try
                {
                    SourceModernNavigationViewItem.SetCurrentValue(ModernNavigationViewItemBase.IsSelectedProperty, value);
                }
                finally
                {
                    _updatingSourceSelection = false;
                }
            }
            OnPropertyChanged();
        }
    }

    /// <summary>获取该项是否是侧栏导航组的 Tab 焦点入口。</summary>
    public bool IsTabStop
    {
        get => _isTabStop;
        internal set
        {
            if (_isTabStop == value)
                return;
            _isTabStop = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 当属性值更改时发生。
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 刷新显示文本，根据本地化键更新。
    /// </summary>
    public void RefreshDisplayText()
    {
        if (Content is string key)
        {
            LocalizationKey = key;
            var localized = I18nHelper.GetLocalizedString(GetNavigationDictionary(key), key);
            DisplayText = string.IsNullOrWhiteSpace(localized) ? key : localized;
            return;
        }

        LocalizationKey = null;
        DisplayText = Content?.ToString() ?? string.Empty;
    }

    /// <summary>
    /// 从源项创建 <see cref="ModernNavigationEntry"/>。
    /// </summary>
    /// <param name="sourceItem">源项对象。</param>
    /// <param name="isFooter">是否为底部菜单项。</param>
    /// <returns>创建的导航条目。</returns>
    public static ModernNavigationEntry FromSource(object sourceItem, bool isFooter) => FromSource(sourceItem, isFooter, null);

    internal static ModernNavigationEntry FromSource(object sourceItem, bool isFooter, ModernNavigationView? owner)
    {
        object Identity(ModernNavigationViewItem? container = null) => owner is null ? sourceItem : new EntrySource(sourceItem, owner, container);
        if (sourceItem is not ModernNavigationEntry and not ModernNavigationViewItemBase and not NavigationViewItem and not Type
            && owner?.GetNavigationItemTemplate(sourceItem, owner) is { } template)
        {
            var content = template.LoadContent();
            if (content is FrameworkElement templateRoot) templateRoot.DataContext = sourceItem;
            var generated = content as ModernNavigationViewItem ?? new ModernNavigationViewItem { Content = content, DataContext = sourceItem };
            return new ModernNavigationEntry(Identity(generated), generated.Content, generated.Icon, generated.TargetPageType,
                generated.TargetPageTag, isFooter, generated.IsEnabled);
        }

        if (sourceItem is ModernNavigationEntry entry)
        {
            entry.RefreshDisplayText();
            return entry;
        }

        if (sourceItem is NavigationViewItem navigationViewItem)
        {
            return new ModernNavigationEntry(
                Identity(),
                navigationViewItem.Content,
                navigationViewItem.Icon,
                navigationViewItem.TargetPageType,
                GetTargetTag(navigationViewItem),
                isFooter,
                navigationViewItem.IsEnabled);
        }

        if (sourceItem is ModernNavigationViewItem modernItem)
        {
            return new ModernNavigationEntry(
                Identity(modernItem),
                modernItem.Content,
                modernItem.Icon,
                modernItem.TargetPageType,
                modernItem.TargetPageTag ?? modernItem.Tag?.ToString(),
                isFooter,
                modernItem.IsEnabled);
        }

        if (sourceItem is ModernNavigationViewItemHeader header)
        {
            return new ModernNavigationEntry(Identity(), header.Content, null, null, null, isFooter, false, isHeader: true);
        }

        if (sourceItem is ModernNavigationViewItemSeparator separator)
        {
            return new ModernNavigationEntry(Identity(), null, null, null, null, isFooter, false, isSeparator: true);
        }

        if (sourceItem is Type pageType)
        {
            return new ModernNavigationEntry(
                Identity(),
                pageType.Name,
                null,
                pageType,
                pageType.FullName,
                isFooter,
                true);
        }

        return new ModernNavigationEntry(
            Identity(),
            sourceItem,
            null,
            null,
            (sourceItem as FrameworkElement)?.Tag?.ToString(),
            isFooter,
            sourceItem is not UIElement element || element.IsEnabled);
    }

    private static string? GetTargetTag(NavigationViewItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.TargetPageTag))
        {
            return item.TargetPageTag;
        }

        if (item.Tag is not null)
        {
            return item.Tag.ToString();
        }

        if (!string.IsNullOrWhiteSpace(item.Id))
        {
            return item.Id;
        }

        return item.Content?.ToString();
    }

    private void OnMenuItemsSourceChanged(object? sender, EventArgs e) => AttachChildrenSource();

    private void OnSourceContentChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(Content));
        OnPropertyChanged(nameof(DisplayContent));
        RefreshDisplayText();
    }

    private void OnSourceIsExpandedChanged(object? sender, EventArgs e)
    {
        if (!_updatingSourceExpansion)
            SetIsExpanded(SourceNavigationViewItem?.IsExpanded ?? SourceModernNavigationViewItem?.IsExpanded ?? false, updateSource: false);
    }

    private void OnSourceNavigationItemStateChanged(object? sender, EventArgs e)
    {
        if (SourceModernNavigationViewItem is not { } source)
            return;

        Icon = source.Icon;
        TargetPageType = source.TargetPageType;
        TargetPageTag = source.TargetPageTag ?? source.Tag?.ToString();
        IsEnabled = source.IsEnabled;
        IsChildSelected = source.IsChildSelected;
        SelectsOnInvoked = source.SelectsOnInvoked;
        HasChildren = Children.Count > 0 || source.HasUnrealizedChildren;
        if (!_updatingSourceSelection)
            IsSelected = source.IsSelected;
        OnPropertyChanged(nameof(InfoBadge));
    }

    private void OnLegacyNavigationItemStateChanged(object? sender, EventArgs e)
    {
        if (SourceNavigationViewItem is not { } source)
            return;

        Icon = source.Icon;
        TargetPageType = source.TargetPageType;
        TargetPageTag = GetTargetTag(source);
        IsEnabled = source.IsEnabled;
        IsSelected = source.IsActive;
        OnPropertyChanged(nameof(InfoBadge));
    }

    private void SetObservedValue<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        OnPropertyChanged(propertyName);
    }

    private void AttachChildrenSource()
    {
        if (_childrenSource is INotifyCollectionChanged oldCollection)
            CollectionChangedEventManager.RemoveHandler(oldCollection, OnChildrenCollectionChanged);

        var source = SourceNavigationViewItem?.MenuItemsSource ?? SourceModernNavigationViewItem?.MenuItemsSource;
        _childrenSource = source is IEnumerable enumerable && source is not string
            ? enumerable
            : SourceNavigationViewItem?.MenuItems ?? SourceModernNavigationViewItem?.MenuItems;
        if (_childrenSource is INotifyCollectionChanged newCollection)
            CollectionChangedEventManager.AddHandler(newCollection, OnChildrenCollectionChanged);

        SynchronizeChildren();
    }

    private void OnChildrenCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => SynchronizeChildren();

    private void SynchronizeChildren()
    {
        var desired = _childrenSource is IEnumerable enumerable
            ? enumerable.Cast<object?>().ToList()
            : [];

        for (var targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            var item = desired[targetIndex];
            if (targetIndex < Children.Count && IsEntryForSourceItem(Children[targetIndex], item))
            {
                Children[targetIndex].Parent = this;
                continue;
            }

            var existingIndex = -1;
            for (var candidateIndex = targetIndex + 1; candidateIndex < Children.Count; candidateIndex++)
            {
                if (IsEntryForSourceItem(Children[candidateIndex], item))
                {
                    existingIndex = candidateIndex;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                Children.Move(existingIndex, targetIndex);
                Children[targetIndex].Parent = this;
            }
            else
            {
                var child = FromSource(item!, IsFooter, NavigationView);
                child.Parent = this;
                child.AttachTo(NavigationView);
                Children.Insert(targetIndex, child);
            }
        }

        while (Children.Count > desired.Count)
        {
            var removed = Children[^1];
            Children.RemoveAt(Children.Count - 1);
            removed.Parent = null;
            removed.Dispose();
        }

        HasChildren = Children.Count > 0 || SourceModernNavigationViewItem?.HasUnrealizedChildren == true;
    }

    private void NotifyDepthChanged()
    {
        OnPropertyChanged(nameof(Depth));
        OnPropertyChanged(nameof(Indentation));
        foreach (var child in Children)
            child.NotifyDepthChanged();
    }

    private static bool IsEntryForSourceItem(ModernNavigationEntry entry, object? item)
    {
        if (item is ModernNavigationEntry existingEntry)
            return ReferenceEquals(entry, existingEntry);
        if (ReferenceEquals(entry.SourceItem, item))
            return true;
        return entry.SourceItem is string sourceText
            && item is string itemText
            && string.Equals(sourceText, itemText, StringComparison.Ordinal);
    }

    private void SetIsExpanded(bool value, bool updateSource)
    {
        if (_isExpanded != value)
        {
            _isExpanded = value;
            OnPropertyChanged(nameof(IsExpanded));
        }

        if (updateSource && SourceNavigationViewItem is not null && SourceNavigationViewItem.IsExpanded != value)
        {
            _updatingSourceExpansion = true;
            try
            {
                SourceNavigationViewItem.SetCurrentValue(NavigationViewItem.IsExpandedProperty, value);
            }
            finally
            {
                _updatingSourceExpansion = false;
            }
        }
        else if (updateSource && SourceModernNavigationViewItem is not null && SourceModernNavigationViewItem.IsExpanded != value)
        {
            _updatingSourceExpansion = true;
            try
            {
                SourceModernNavigationViewItem.SetCurrentValue(ModernNavigationViewItem.IsExpandedProperty, value);
            }
            finally
            {
                _updatingSourceExpansion = false;
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void Observe(DependencyObject source, DependencyProperty property, Action<ModernNavigationEntry> update)
    {
        var descriptor = DependencyPropertyDescriptor.FromProperty(property, source.GetType());
        if (descriptor is null) return;
        var weakEntry = new WeakReference<ModernNavigationEntry>(this);
        EventHandler handler = (_, _) => { if (weakEntry.TryGetTarget(out var entry)) update(entry); };
        descriptor.AddValueChanged(source, handler);
        _propertyObservers.Add((descriptor, source, handler));
    }

    private void OnSourceDataChanged(object? sender, PropertyChangedEventArgs e)
    {
        RefreshDisplayText();
        OnPropertyChanged(nameof(DisplayContent));
    }

    internal void Dispose()
    {
        if (SourceItem is INotifyPropertyChanged observedSource)
            PropertyChangedEventManager.RemoveHandler(observedSource, OnSourceDataChanged, string.Empty);
        if (_childrenSource is INotifyCollectionChanged childrenCollection)
            CollectionChangedEventManager.RemoveHandler(childrenCollection, OnChildrenCollectionChanged);
        _childrenSource = null;
        foreach (var observer in _propertyObservers) observer.Descriptor.RemoveValueChanged(observer.Source, observer.Handler);
        _propertyObservers.Clear();

        foreach (var child in Children)
            child.Dispose();
        _navigationView = null;
        Children.Clear();
    }

    private sealed record EntrySource(object Item, ModernNavigationView Owner, ModernNavigationViewItem? Container);

    private static string GetNavigationDictionary(string key)
    {
        return key switch
        {
            "TeamInfo" => AppI18nDictionaries.Team,
            "MapBP" or "BanHunter" or "BanSurvivor" or "PickCharacter" or "TalentAndTrait" => AppI18nDictionaries.Bp,
            "ScoreControl" => AppI18nDictionaries.Score,
            "PluginMarket" or "Plugins" => AppI18nDictionaries.PluginMarket,
            "LayoutPackages" => AppI18nDictionaries.FrontManage,
            "Settings" => AppI18nDictionaries.Common,
            "SmartBp" => AppI18nDictionaries.Shell,
            "Spout2" => AppI18nDictionaries.Spout2,
            _ => AppI18nDictionaries.Shell
        };
    }

}
