#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using neo_bpsys_wpf.Controls.Modern.Scrolling;

namespace neo_bpsys_wpf.Controls.Modern.Frame;

[TemplatePart(Name = RootPartName, Type = typeof(Grid))]
[TemplatePart(Name = OldContentPresenterPartName, Type = typeof(ContentPresenter))]
[TemplatePart(Name = NewContentPresenterPartName, Type = typeof(ContentPresenter))]
[TemplatePart(Name = DirectContentPresenterPartName, Type = typeof(ContentPresenter))]
[TemplatePart(Name = ContentScrollHostPartName, Type = typeof(ModernScrollViewer))]
/// <summary>
/// 现代帧控件，提供带过渡动画的页面导航功能，支持导航历史堆栈和返回操作。
/// </summary>
public class ModernFrame : Control
{
    private const string RootPartName = "PART_Root";
    private const string OldContentPresenterPartName = "PART_OldContentPresenter";
    private const string NewContentPresenterPartName = "PART_NewContentPresenter";
    private const string DirectContentPresenterPartName = "PART_DirectContentPresenter";
    private const string ContentScrollHostPartName = "PART_ContentScrollHost";
    private const int DefaultCacheSize = 10;
    private static readonly object PageHostOwnersLock = new();
    private static readonly ConditionalWeakTable<Page, PageHostOwner> PageHostOwners = new();

    /// <summary>Identifies the attached page cache mode property.</summary>
    public static readonly DependencyProperty NavigationCacheModeProperty = DependencyProperty.RegisterAttached(
        "NavigationCacheMode", typeof(ModernNavigationCacheMode?), typeof(ModernFrame), new FrameworkPropertyMetadata(null));

    /// <summary>Identifies the transient navigation cache size property.</summary>
    public static readonly DependencyProperty CacheSizeProperty = DependencyProperty.Register(
        nameof(CacheSize), typeof(int), typeof(ModernFrame), new PropertyMetadata(DefaultCacheSize, OnCacheSizeChanged), IsValidCacheSize);

    /// <summary>
    /// <see cref="DefaultTransitionInfo"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty DefaultTransitionInfoProperty =
        DependencyProperty.Register(
            nameof(DefaultTransitionInfo),
            typeof(ModernNavigationTransitionInfo),
            typeof(ModernFrame),
            new PropertyMetadata(null));

    /// <summary>
    /// <see cref="TransitionDuration"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty TransitionDurationProperty =
        DependencyProperty.Register(
            nameof(TransitionDuration),
            typeof(TimeSpan?),
            typeof(ModernFrame),
            new PropertyMetadata(null));

    /// <summary>
    /// <see cref="IsAnimationEnabled"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsAnimationEnabledProperty =
        DependencyProperty.Register(
            nameof(IsAnimationEnabled),
            typeof(bool),
            typeof(ModernFrame),
            new PropertyMetadata(true));

    /// <summary>
    /// <see cref="IsContentScrollHostEnabled"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsContentScrollHostEnabledProperty =
        DependencyProperty.Register(
            nameof(IsContentScrollHostEnabled),
            typeof(bool),
            typeof(ModernFrame),
            new PropertyMetadata(true, OnIsContentScrollHostEnabledChanged));

    /// <summary>
    /// <see cref="ContentScrollHostMode"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty ContentScrollHostModeProperty =
        DependencyProperty.Register(
            nameof(ContentScrollHostMode),
            typeof(ModernFrameContentScrollHostMode),
            typeof(ModernFrame),
            new PropertyMetadata(ModernFrameContentScrollHostMode.Enabled, OnContentScrollHostModeChanged));

    /// <summary>
    /// <see cref="ResetScrollOnNavigation"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty ResetScrollOnNavigationProperty =
        DependencyProperty.Register(
            nameof(ResetScrollOnNavigation),
            typeof(bool),
            typeof(ModernFrame),
            new PropertyMetadata(true));

    /// <summary>
    /// <see cref="CurrentContent"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty CurrentContentProperty =
        DependencyProperty.Register(
            nameof(CurrentContent),
            typeof(FrameworkElement),
            typeof(ModernFrame),
            new PropertyMetadata(null));

    /// <summary>
    /// <see cref="CanGoBack"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty CanGoBackProperty =
        DependencyProperty.Register(
            nameof(CanGoBack),
            typeof(bool),
            typeof(ModernFrame),
            new PropertyMetadata(false));

    /// <summary><see cref="CanGoForward"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty CanGoForwardProperty = DependencyProperty.Register(
        nameof(CanGoForward), typeof(bool), typeof(ModernFrame), new PropertyMetadata(false));

    private static readonly DependencyPropertyKey BackStackDepthPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(BackStackDepth), typeof(int), typeof(ModernFrame), new PropertyMetadata(0));

    /// <summary><see cref="BackStackDepth"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty BackStackDepthProperty = BackStackDepthPropertyKey.DependencyProperty;

    /// <summary><see cref="IsNavigationStackEnabled"/> 依赖属性的标识符。</summary>
    public static readonly DependencyProperty IsNavigationStackEnabledProperty = DependencyProperty.Register(
        nameof(IsNavigationStackEnabled), typeof(bool), typeof(ModernFrame), new PropertyMetadata(true, OnIsNavigationStackEnabledChanged));

    /// <summary>Identifies the horizontal scroll bar visibility property.</summary>
    public static readonly DependencyProperty HorizontalScrollBarVisibilityProperty = DependencyProperty.Register(
        nameof(HorizontalScrollBarVisibility), typeof(ScrollBarVisibility), typeof(ModernFrame),
        new PropertyMetadata(ScrollBarVisibility.Disabled, OnHorizontalScrollBarVisibilityChanged));

    private readonly List<ModernFrameJournalEntry> _backStack = new();
    private readonly List<ModernFrameJournalEntry> _forwardStack = new();
    private readonly Dictionary<Type, FrameworkElement> _transientPageCache = new();
    private readonly LinkedList<Type> _transientPageCacheMru = new();
    private readonly Dictionary<Type, FrameworkElement> _requiredPageCache = new();
    private Storyboard? _activeExitStoryboard;
    private Storyboard? _activeEnterStoryboard;
    private DispatcherOperation? _pendingTransitionOperation;
    private FrameworkElement? _activeContent;
    private Type? _currentPageType;
    private object? _currentParameter;
    private ModernNavigationTransitionInfo? _currentTransitionInfo;
    private Grid? _root;
    private ContentPresenter? _oldContentPresenter;
    private ContentPresenter? _newContentPresenter;
    private ContentPresenter? _directContentPresenter;
    private ModernScrollViewer? _contentScrollHost;
    private FrameworkElement? _activeHostedContent;
    private bool _isUsingContentScrollHostForActiveContent = true;
    private int _navigationVersion;
    private FrameworkElement? _waitingContent;
    private RoutedEventHandler? _contentLoaded;
    private EventHandler? _exitCompleted;
    private EventHandler? _enterCompleted;
    private ModernFrameNavigationEventArgs? _pendingNavigation;
    private ModernFrameJournalEntry? _pendingRestoreEntry;
    private int _requestVersion;

    internal object? CurrentNavigationParameter => _currentParameter;
    private long _navigationStartedAt;

    internal bool IsNavigationPending => _pendingNavigation is not null;

    /// <summary>
    /// 初始化 <see cref="ModernFrame"/> 的新实例。
    /// </summary>
    public ModernFrame()
    {
        Focusable = false;
        IsTabStop = false;
        ClipToBounds = true;
        SetCurrentValue(DefaultTransitionInfoProperty, new EntranceNavigationTransitionInfo());
        Template = CreateDefaultTemplate();
        Unloaded += (_, _) => StopTransition();
    }

    /// <summary>
    /// 获取或设置默认的导航过渡信息。
    /// </summary>
    public ModernNavigationTransitionInfo DefaultTransitionInfo
    {
        get => (ModernNavigationTransitionInfo)GetValue(DefaultTransitionInfoProperty);
        set => SetValue(DefaultTransitionInfoProperty, value);
    }

    /// <summary>
    /// 获取或设置实际总时长覆盖；null 使用当前应用档位的默认 Profile，显式值不再缩放。
    /// </summary>
    public TimeSpan? TransitionDuration
    {
        get => (TimeSpan?)GetValue(TransitionDurationProperty);
        set => SetValue(TransitionDurationProperty, value);
    }

    /// <summary>
    /// 获取或设置一个值，指示是否启用导航过渡动画。
    /// </summary>
    public bool IsAnimationEnabled
    {
        get => (bool)GetValue(IsAnimationEnabledProperty);
        set => SetValue(IsAnimationEnabledProperty, value);
    }

    /// <summary>
    /// 获取或设置一个值，指示是否启用内容滚动宿主。
    /// </summary>
    public bool IsContentScrollHostEnabled
    {
        get => (bool)GetValue(IsContentScrollHostEnabledProperty);
        set => SetValue(IsContentScrollHostEnabledProperty, value);
    }

    /// <summary>
    /// 获取或设置内容滚动宿主的行为模式。
    /// </summary>
    public ModernFrameContentScrollHostMode ContentScrollHostMode
    {
        get => (ModernFrameContentScrollHostMode)GetValue(ContentScrollHostModeProperty);
        set => SetValue(ContentScrollHostModeProperty, value);
    }

    /// <summary>
    /// 获取或设置一个值，指示导航时是否重置滚动位置。
    /// </summary>
    public bool ResetScrollOnNavigation
    {
        get => (bool)GetValue(ResetScrollOnNavigationProperty);
        set => SetValue(ResetScrollOnNavigationProperty, value);
    }

    /// <summary>
    /// 获取当前显示的内容元素。
    /// </summary>
    public FrameworkElement? CurrentContent
    {
        get => (FrameworkElement?)GetValue(CurrentContentProperty);
        private set => SetValue(CurrentContentProperty, value);
    }

    /// <summary>
    /// 获取一个值，指示是否可以执行后退导航。
    /// </summary>
    public bool CanGoBack
    {
        get => (bool)GetValue(CanGoBackProperty);
        private set => SetValue(CanGoBackProperty, value);
    }

    /// <summary>获取一个值，指示是否可以前进。</summary>
    public bool CanGoForward
    {
        get => (bool)GetValue(CanGoForwardProperty);
        private set => SetValue(CanGoForwardProperty, value);
    }

    /// <summary>获取后退历史中的条目数。</summary>
    public int BackStackDepth => (int)GetValue(BackStackDepthProperty);

    /// <summary>获取或设置是否记录导航历史。</summary>
    public bool IsNavigationStackEnabled
    {
        get => (bool)GetValue(IsNavigationStackEnabledProperty);
        set => SetValue(IsNavigationStackEnabledProperty, value);
    }

    /// <summary>
    /// Gets or sets the visibility mode of the frame content host's horizontal scroll bar.
    /// </summary>
    public ScrollBarVisibility HorizontalScrollBarVisibility
    {
        get => (ScrollBarVisibility)GetValue(HorizontalScrollBarVisibilityProperty);
        set => SetValue(HorizontalScrollBarVisibilityProperty, value);
    }

    /// <summary>Gets or sets the maximum number of least-recently-used pages retained in the transient cache.</summary>
    public int CacheSize
    {
        get => (int)GetValue(CacheSizeProperty);
        set => SetValue(CacheSizeProperty, value);
    }

    /// <summary>Gets a page's explicit cache mode. A <see langword="null"/> value preserves legacy journal instance behavior.</summary>
    /// <param name="element">The page or content element.</param>
    /// <returns>The explicitly configured mode, or <see langword="null"/> when no mode was set.</returns>
    public static ModernNavigationCacheMode? GetNavigationCacheMode(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (ModernNavigationCacheMode?)element.GetValue(NavigationCacheModeProperty);
    }

    /// <summary>Sets a page's explicit cache mode.</summary>
    /// <param name="element">The page or content element.</param>
    /// <param name="value">The cache mode to apply.</param>
    public static void SetNavigationCacheMode(DependencyObject element, ModernNavigationCacheMode? value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(NavigationCacheModeProperty, value);
    }

    /// <summary>
    /// 获取或设置用于依赖注入的服务Provider。
    /// </summary>
    public IServiceProvider? ServiceProvider { get; set; }

    /// <summary>获取或设置按页面类型创建导航内容的应用工厂；提供时优先于 <see cref="ServiceProvider"/>。</summary>
    /// <remarks>工厂收到本次导航参数，因此未缓存页面在回退或前进时也能用原参数重新创建。</remarks>
    public Func<Type, object?, FrameworkElement>? NavigationContentFactory { get; set; }

    /// <summary>
    /// 获取内部的内容滚动宿主控件。
    /// </summary>
    public ModernScrollViewer ContentScrollHost
    {
        get
        {
            EnsureTemplateParts();
            return _contentScrollHost!;
        }
    }

    /// <summary>
    /// 在导航即将发生时引发，允许取消导航。
    /// </summary>
    public event EventHandler<ModernFrameNavigatingEventArgs>? Navigating;

    /// <summary>
    /// 在导航完成后引发。
    /// </summary>
    public event EventHandler<ModernFrameNavigationEventArgs>? Navigated;

    /// <summary>在目标内容加载且转场完成后引发；被新导航或卸载取消的导航不引发此事件。</summary>
    public event EventHandler<ModernFrameNavigationEventArgs>? NavigationCompleted;

    /// <summary>在目标内容加载或转场完成前，当前导航被后续导航、卸载或模板重应用中止时引发。</summary>
    public event EventHandler<ModernFrameNavigationEventArgs>? NavigationStopped;

    /// <summary>创建目标内容失败时引发。处理程序可将事件参数的 <see cref="ModernFrameNavigationFailedEventArgs.Handled"/> 设为 <see langword="true"/> 以处理异常。</summary>
    public event EventHandler<ModernFrameNavigationFailedEventArgs>? NavigationFailed;

    /// <summary>
    /// 导航到指定页面类型。
    /// </summary>
    /// <param name="pageType">目标页面类型，必须可创建 <see cref="FrameworkElement"/>。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    public bool Navigate(Type pageType)
    {
        return Navigate(pageType, null, null);
    }

    /// <summary>
    /// 导航到指定页面类型并传递参数。
    /// </summary>
    /// <param name="pageType">目标页面类型。</param>
    /// <param name="parameter">导航参数。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    public bool Navigate(Type pageType, object? parameter)
    {
        return Navigate(pageType, parameter, null);
    }

    /// <summary>
    /// 导航到指定页面类型，使用指定的过渡信息并传递参数。
    /// </summary>
    /// <param name="pageType">目标页面类型。</param>
    /// <param name="parameter">导航参数。</param>
    /// <param name="transitionInfo">过渡信息，为 <c>null</c> 时使用 <see cref="DefaultTransitionInfo"/>。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    public bool Navigate(Type pageType, object? parameter, ModernNavigationTransitionInfo? transitionInfo)
    {
        ArgumentNullException.ThrowIfNull(pageType);
        EnsureTemplateParts();
        return NavigateCore(() => GetPageContent(pageType, parameter), parameter, transitionInfo, addCurrentToBackStack: true, ModernFrameNavigationMode.New, pageType);
    }

    // Application routes own their journal, but frame lifecycle callbacks still carry the route's direction.
    internal bool NavigateForRoute(FrameworkElement content, object? parameter, ModernNavigationTransitionInfo? transitionInfo,
        ModernFrameNavigationMode navigationMode) => NavigateCore(content, parameter, transitionInfo, false, navigationMode);

    // A parent frame can unload this entire region without calling Navigate on this frame.
    // Allow the active descendant to veto that departure before the parent changes its visual tree.
    internal bool RequestRouteDeparture(ModernFrameNavigationEventArgs target)
    {
        var args = new ModernFrameNavigatingEventArgs(target.Content, target.Parameter, target.NavigationMode, target.TransitionInfo);
        if (_activeContent is IModernFrameNavigationAware page) page.OnNavigatingFrom(args);
        Navigating?.Invoke(this, args);
        return !args.Cancel;
    }

    internal void CompleteRouteDeparture(ModernFrameNavigationEventArgs target)
    {
        if (_activeContent is IModernFrameNavigationAware page) page.OnNavigatedFrom(target);
    }

    internal void CompleteRouteArrival(ModernFrameNavigationEventArgs target)
    {
        if (_activeContent is IModernFrameNavigationAware page) page.OnNavigatedTo(target);
    }

    /// <summary>
    /// 导航到指定的 <see cref="FrameworkElement"/> 内容。
    /// </summary>
    /// <param name="content">要导航到的内容元素。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    public bool Navigate(FrameworkElement content)
    {
        return Navigate(content, null);
    }

    /// <summary>
    /// 导航到指定的 <see cref="FrameworkElement"/> 内容，使用指定的过渡信息。
    /// </summary>
    /// <param name="content">要导航到的内容元素。</param>
    /// <param name="transitionInfo">过渡信息。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    public bool Navigate(FrameworkElement content, ModernNavigationTransitionInfo? transitionInfo)
    {
        ArgumentNullException.ThrowIfNull(content);
        EnsureTemplateParts();
        return NavigateCore(content, null, transitionInfo, addCurrentToBackStack: true, ModernFrameNavigationMode.New);
    }

    /// <summary>
    /// 使用内容工厂方法进行导航，支持延迟创建内容元素。
    /// </summary>
    /// <param name="contentFactory">创建内容元素的工厂方法。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    public bool Navigate(Func<FrameworkElement> contentFactory)
    {
        return Navigate(contentFactory, null);
    }

    /// <summary>
    /// 使用内容工厂方法进行导航，使用指定的过渡信息。
    /// </summary>
    /// <param name="contentFactory">创建内容元素的工厂方法。</param>
    /// <param name="transitionInfo">过渡信息。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    public bool Navigate(Func<FrameworkElement> contentFactory, ModernNavigationTransitionInfo? transitionInfo)
    {
        ArgumentNullException.ThrowIfNull(contentFactory);
        EnsureTemplateParts();
        return NavigateCore(contentFactory, null, transitionInfo, addCurrentToBackStack: true, ModernFrameNavigationMode.New);
    }

    /// <summary>
    /// 导航到指定内容。内容可以是 <see cref="Type"/>、<see cref="FrameworkElement"/> 或 <see cref="Func{FrameworkElement}"/>。
    /// </summary>
    /// <param name="content">要导航到的内容。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    public bool Navigate(object content)
    {
        return Navigate(content, null, null);
    }

    /// <summary>
    /// 导航到指定内容，传递参数并使用指定的过渡信息。
    /// 内容可以是 <see cref="Type"/>、<see cref="FrameworkElement"/> 或 <see cref="Func{FrameworkElement}"/>。
    /// </summary>
    /// <param name="content">要导航到的内容。</param>
    /// <param name="parameter">导航参数。</param>
    /// <param name="transitionInfo">过渡信息。</param>
    /// <returns>如果导航成功则为 <c>true</c>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="content"/> 不是有效的导航内容类型时抛出。</exception>
    public bool Navigate(object content, object? parameter, ModernNavigationTransitionInfo? transitionInfo = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        EnsureTemplateParts();

        return content switch
        {
            Type pageType => Navigate(pageType, parameter, transitionInfo),
            FrameworkElement element => NavigateCore(element, parameter, transitionInfo, addCurrentToBackStack: true, ModernFrameNavigationMode.New),
            Func<FrameworkElement> factory => NavigateCore(factory, parameter, transitionInfo, addCurrentToBackStack: true, ModernFrameNavigationMode.New),
            _ => throw new ArgumentException("ModernFrame content must be a Type, FrameworkElement, or Func<FrameworkElement>.", nameof(content))
        };
    }

    /// <summary>
    /// 返回到上一个页面。
    /// </summary>
    /// <returns>如果成功返回则为 <c>true</c>，如果导航堆栈为空则为 <c>false</c>。</returns>
    public bool GoBack()
    {
        EnsureTemplateParts();

        if (!IsNavigationStackEnabled || _backStack.Count == 0)
        {
            return false;
        }

        var entry = _backStack[^1];
        var oldContent = _activeContent;
        var oldParameter = _currentParameter;
        var oldTransitionInfo = _currentTransitionInfo;
        var oldPageType = _currentPageType;
        var outgoingEntry = oldContent is null ? null : CreateJournalEntry(oldContent, oldPageType, oldParameter, oldTransitionInfo);
        if (!NavigateCore(entry.CreateContent, entry.Parameter, entry.TransitionInfo, addCurrentToBackStack: false, ModernFrameNavigationMode.Back, entry.PageType, entry))
            return false;

        _backStack.RemoveAt(_backStack.Count - 1);
        if (outgoingEntry is not null)
            _forwardStack.Add(outgoingEntry);
        UpdateCanGoBack();
        return true;
    }

    /// <summary>前进到下一个页面。</summary>
    /// <returns>成功导航时为 <see langword="true"/>。</returns>
    public bool GoForward()
    {
        EnsureTemplateParts();
        if (!IsNavigationStackEnabled || _forwardStack.Count == 0)
            return false;

        var entry = _forwardStack[^1];
        var oldContent = _activeContent;
        var oldParameter = _currentParameter;
        var oldTransitionInfo = _currentTransitionInfo;
        var oldPageType = _currentPageType;
        var outgoingEntry = oldContent is null ? null : CreateJournalEntry(oldContent, oldPageType, oldParameter, oldTransitionInfo);
        if (!NavigateCore(entry.CreateContent, entry.Parameter, entry.TransitionInfo, addCurrentToBackStack: false, ModernFrameNavigationMode.Forward, entry.PageType, entry))
            return false;

        _forwardStack.RemoveAt(_forwardStack.Count - 1);
        if (outgoingEntry is not null)
            _backStack.Add(outgoingEntry);
        UpdateCanGoBack();
        return true;
    }

    /// <summary>
    /// 清除导航历史记录。
    /// </summary>
    public void ClearJournal()
    {
        _backStack.Clear();
        _forwardStack.Clear();
        UpdateCanGoBack();
    }

    /// <summary>
    /// 当控件模板应用时，初始化模板部件并恢复活动内容。
    /// </summary>
    public override void OnApplyTemplate()
    {
        var oldHostedContent = _activeHostedContent;
        StopTransition();
        DetachFromActiveHost();
        ReleaseHostedContent(oldHostedContent);

        base.OnApplyTemplate();

        _root = GetTemplateChild(RootPartName) as Grid
            ?? throw new InvalidOperationException($"ModernFrame template must contain a {nameof(Grid)} named {RootPartName}.");
        _oldContentPresenter = GetTemplateChild(OldContentPresenterPartName) as ContentPresenter
            ?? throw new InvalidOperationException($"ModernFrame template must contain a {nameof(ContentPresenter)} named {OldContentPresenterPartName}.");
        _newContentPresenter = GetTemplateChild(NewContentPresenterPartName) as ContentPresenter
            ?? throw new InvalidOperationException($"ModernFrame template must contain a {nameof(ContentPresenter)} named {NewContentPresenterPartName}.");
        _directContentPresenter = GetTemplateChild(DirectContentPresenterPartName) as ContentPresenter
            ?? throw new InvalidOperationException($"ModernFrame template must contain a {nameof(ContentPresenter)} named {DirectContentPresenterPartName}.");
        _contentScrollHost = GetTemplateChild(ContentScrollHostPartName) as ModernScrollViewer
            ?? throw new InvalidOperationException($"ModernFrame template must contain a {nameof(ModernScrollViewer)} named {ContentScrollHostPartName}.");
        _contentScrollHost.SetCurrentValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, HorizontalScrollBarVisibility);

        if (!ReferenceEquals(_contentScrollHost.Content, _newContentPresenter))
        {
            _contentScrollHost.Content = _newContentPresenter;
        }

        if (_activeContent is not null)
        {
            AttachToActiveHost(_activeContent);
        }
    }

    private static void OnIsContentScrollHostEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ModernFrame)d).UpdateActiveHost();
    }

    private static void OnHorizontalScrollBarVisibilityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var frame = (ModernFrame)d;
        frame._contentScrollHost?.SetCurrentValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, e.NewValue);
    }

    private static void OnContentScrollHostModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ModernFrame)d).UpdateActiveHost();
    }

    private static void OnIsNavigationStackEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var frame = (ModernFrame)d;
        if ((bool)e.NewValue)
            return;

        frame._backStack.Clear();
        frame._forwardStack.Clear();
        frame.UpdateCanGoBack();
    }

    private static bool IsValidCacheSize(object value) => value is int cacheSize && cacheSize >= 0;

    private static void OnCacheSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var frame = (ModernFrame)d;
        while (frame._transientPageCacheMru.Count > frame.CacheSize)
            frame.RemoveLeastRecentlyUsedPage();
    }

    private bool NavigateCore(
        Func<FrameworkElement> contentFactory,
        object? parameter,
        ModernNavigationTransitionInfo? transitionInfo,
        bool addCurrentToBackStack,
        ModernFrameNavigationMode navigationMode,
        Type? pageType = null,
        ModernFrameJournalEntry? restoreEntry = null)
    {
        FrameworkElement content;
        var requestVersion = _requestVersion;
        try
        {
            content = contentFactory();
            if (content is null)
                throw new InvalidOperationException("The navigation content factory returned null.");
        }
        catch (Exception exception)
        {
            var args = new ModernFrameNavigationFailedEventArgs(exception);
            NavigationFailed?.Invoke(this, args);
            if (args.Handled)
                return false;
            throw;
        }

        return requestVersion == _requestVersion
            && NavigateCore(content, parameter, transitionInfo, addCurrentToBackStack, navigationMode, pageType, restoreEntry);
    }

    private bool NavigateCore(
        FrameworkElement newContent,
        object? parameter,
        ModernNavigationTransitionInfo? transitionInfo,
        bool addCurrentToBackStack,
        ModernFrameNavigationMode navigationMode,
        Type? pageType = null,
        ModernFrameJournalEntry? restoreEntry = null)
    {
        var requestVersion = ++_requestVersion;
        EnsureTemplateParts();

        var effectiveTransitionInfo = transitionInfo ?? DefaultTransitionInfo;
        var navigatingArgs = new ModernFrameNavigatingEventArgs(newContent, parameter, navigationMode, effectiveTransitionInfo);
        if (_activeContent is IModernFrameNavigationAware currentPage)
            currentPage.OnNavigatingFrom(navigatingArgs);
        if (requestVersion != _requestVersion) return false;
        Navigating?.Invoke(this, navigatingArgs);

        if (navigatingArgs.Cancel || requestVersion != _requestVersion)
        {
            return false;
        }

        if (!TryAcquirePageHost(newContent, out var pageHostException))
        {
            var failedArgs = new ModernFrameNavigationFailedEventArgs(pageHostException!);
            NavigationFailed?.Invoke(this, failedArgs);
            if (failedArgs.Handled)
                return false;
            throw pageHostException!;
        }

        var oldContent = _activeContent;
        var oldHostedContent = _activeHostedContent;
        var oldPageJournalEntry = addCurrentToBackStack && IsNavigationStackEnabled && oldContent is not null
            ? CreateJournalEntry(oldContent, _currentPageType, _currentParameter, _currentTransitionInfo)
            : null;

        StopTransition();
        if (requestVersion != _requestVersion)
        {
            if (newContent is Page acquiredPage) ReleasePageHost(acquiredPage, this);
            return false;
        }

        if (oldPageJournalEntry is not null)
        {
            _backStack.Add(oldPageJournalEntry);
            UpdateCanGoBack();
        }
        if (navigationMode == ModernFrameNavigationMode.New)
        {
            _forwardStack.Clear();
            UpdateCanGoForward();
        }

        _activeContent = newContent;
        _currentPageType = pageType;
        _currentParameter = parameter;
        _currentTransitionInfo = effectiveTransitionInfo;
        CurrentContent = newContent;
        _pendingRestoreEntry = restoreEntry;
        var committedNavigation = new ModernFrameNavigationEventArgs(newContent, parameter, navigationMode, effectiveTransitionInfo);
        _pendingNavigation = committedNavigation;
        _navigationStartedAt = Stopwatch.GetTimestamp();

        BeginContentSwap(
            oldContent,
            oldHostedContent,
            newContent,
            effectiveTransitionInfo,
            navigationMode == ModernFrameNavigationMode.Back,
            ResetScrollOnNavigation && navigationMode == ModernFrameNavigationMode.New);
        if (requestVersion != _requestVersion) return false;
        if (oldContent is IModernFrameNavigationAware previousPage)
            previousPage.OnNavigatedFrom(committedNavigation);
        if (requestVersion != _requestVersion) return false;
        Navigated?.Invoke(this, new ModernFrameNavigationEventArgs(newContent, parameter, navigationMode, effectiveTransitionInfo));
        if (requestVersion == _requestVersion && ReferenceEquals(_pendingNavigation, committedNavigation)
            && _activeEnterStoryboard is null && _activeExitStoryboard is null)
            WhenContentReady(_navigationVersion, () => CompleteTransition(newContent), deferTransition: false);
        return true;
    }

    private FrameworkElement CreateContentFromType(Type pageType, object? parameter)
    {
        if (NavigationContentFactory is { } contentFactory)
            return contentFactory(pageType, parameter)
                ?? throw new InvalidOperationException("The navigation content factory returned null.");

        object? instance = null;

        if (ServiceProvider is not null)
        {
            instance = ServiceProvider.GetService(pageType);
        }

        instance ??= Activator.CreateInstance(pageType);

        return instance as FrameworkElement
            ?? throw new InvalidOperationException($"ModernFrame page type '{pageType.FullName}' must create a FrameworkElement.");
    }

    private FrameworkElement GetPageContent(Type pageType, object? parameter)
    {
        if (TryGetCachedPage(pageType, out var cachedPage))
            return cachedPage;

        var page = CreateContentFromType(pageType, parameter);
        switch (GetNavigationCacheMode(page))
        {
            case ModernNavigationCacheMode.Required:
                _requiredPageCache[pageType] = page;
                break;
            case ModernNavigationCacheMode.Enabled when CacheSize > 0:
                AddTransientPage(pageType, page);
                break;
        }

        return page;
    }

    private ModernFrameJournalEntry CreateJournalEntry(
        FrameworkElement content,
        Type? pageType,
        object? parameter,
        ModernNavigationTransitionInfo? transitionInfo)
    {
        var horizontalOffset = _isUsingContentScrollHostForActiveContent ? _contentScrollHost?.HorizontalOffset ?? 0 : 0;
        var verticalOffset = _isUsingContentScrollHostForActiveContent ? _contentScrollHost?.VerticalOffset ?? 0 : 0;
        WeakReference<UIElement>? focusedElement = null;
        if (Keyboard.FocusedElement is UIElement focused && IsVisualDescendantOf(focused, content))
            focusedElement = new WeakReference<UIElement>(focused);

        if (pageType is null || GetNavigationCacheMode(content) is null)
            return new ModernFrameJournalEntry(content, pageType, parameter, transitionInfo, horizontalOffset, verticalOffset, focusedElement);

        return new ModernFrameJournalEntry(() => GetPageContent(pageType, parameter), pageType, parameter, transitionInfo, horizontalOffset, verticalOffset, focusedElement);
    }

    private bool TryGetCachedPage(Type pageType, out FrameworkElement page)
    {
        if (_requiredPageCache.TryGetValue(pageType, out page!))
        {
            var cacheMode = GetNavigationCacheMode(page);
            if (cacheMode == ModernNavigationCacheMode.Required)
                return true;

            _requiredPageCache.Remove(pageType);
            if (cacheMode == ModernNavigationCacheMode.Enabled && CacheSize > 0)
            {
                AddTransientPage(pageType, page);
                return true;
            }
        }

        if (_transientPageCache.TryGetValue(pageType, out page!))
        {
            var cacheMode = GetNavigationCacheMode(page);
            if (cacheMode == ModernNavigationCacheMode.Enabled && CacheSize > 0)
            {
                var node = _transientPageCacheMru.Find(pageType);
                if (node is not null)
                {
                    _transientPageCacheMru.Remove(node);
                    _transientPageCacheMru.AddLast(node);
                }
                return true;
            }

            if (cacheMode == ModernNavigationCacheMode.Required)
            {
                RemoveTransientPage(pageType);
                _requiredPageCache[pageType] = page;
                return true;
            }

            RemoveTransientPage(pageType);
        }

        page = null!;
        return false;
    }

    private void AddTransientPage(Type pageType, FrameworkElement page)
    {
        RemoveTransientPage(pageType);
        _requiredPageCache.Remove(pageType);
        while (_transientPageCacheMru.Count >= CacheSize)
            RemoveLeastRecentlyUsedPage();

        _transientPageCache[pageType] = page;
        _transientPageCacheMru.AddLast(pageType);
    }

    private void RemoveLeastRecentlyUsedPage()
    {
        if (_transientPageCacheMru.First is not { } first)
            return;
        RemoveTransientPage(first.Value);
    }

    private void RemoveTransientPage(Type pageType)
    {
        _transientPageCache.Remove(pageType);
        var node = _transientPageCacheMru.Find(pageType);
        if (node is not null)
            _transientPageCacheMru.Remove(node);
    }

    private static ControlTemplate CreateDefaultTemplate()
    {
        var root = new FrameworkElementFactory(typeof(Grid), RootPartName);

        var oldContentPresenter = new FrameworkElementFactory(typeof(ContentPresenter), OldContentPresenterPartName);
        oldContentPresenter.SetValue(VisibilityProperty, Visibility.Collapsed);
        oldContentPresenter.SetValue(IsHitTestVisibleProperty, false);
        root.AppendChild(oldContentPresenter);

        var contentScrollHost = new FrameworkElementFactory(typeof(ModernScrollViewer), ContentScrollHostPartName);
        contentScrollHost.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        contentScrollHost.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        contentScrollHost.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter), NewContentPresenterPartName));
        root.AppendChild(contentScrollHost);

        var directContentPresenter = new FrameworkElementFactory(typeof(ContentPresenter), DirectContentPresenterPartName);
        directContentPresenter.SetValue(VisibilityProperty, Visibility.Collapsed);
        root.AppendChild(directContentPresenter);

        return new ControlTemplate(typeof(ModernFrame))
        {
            VisualTree = root
        };
    }

    private void BeginContentSwap(
        FrameworkElement? oldContent,
        FrameworkElement? oldHostedContent,
        FrameworkElement newContent,
        ModernNavigationTransitionInfo? transitionInfo,
        bool movingBackwards,
        bool resetScroll)
    {
        DetachFromActiveHost();

        if (oldContent is null || ReferenceEquals(oldContent, newContent) || !ShouldAnimate(transitionInfo))
        {
            ReleaseHostedContent(oldHostedContent);
            _oldContentPresenter.Content = null;
            _oldContentPresenter.Visibility = Visibility.Collapsed;
            _oldContentPresenter.IsHitTestVisible = false;

            AttachToActiveHost(newContent, pageHostAlreadyAcquired: true);
            if (resetScroll)
            {
                ResetActiveScrollHostToTop();
            }

            ClearAnimatedState(newContent);
            RestoreActiveHostState();
            return;
        }

        _oldContentPresenter.Content = oldHostedContent ?? oldContent;
        _oldContentPresenter.Visibility = Visibility.Visible;
        _oldContentPresenter.Opacity = 1;
        _oldContentPresenter.IsHitTestVisible = false;

        AttachToActiveHost(newContent, restoreActiveHostState: false, pageHostAlreadyAcquired: true);
        PrepareActiveHostForEnterTransition();
        if (resetScroll)
        {
            ResetActiveScrollHostToTop();
        }

        var activeHost = GetActiveTransitionElement();

        var fast = Motion.ApplicationMotion.Mode == Core.Enums.PageTransitionAnimationMode.Fast
            && transitionInfo is EntranceNavigationTransitionInfo or FadeNavigationTransitionInfo or SlideNavigationTransitionInfo;
        var duration = TransitionDuration ?? (fast ? TimeSpan.FromMilliseconds(500) : transitionInfo!.NativeDuration);
        _activeExitStoryboard = fast ? null : transitionInfo?.CreateExitStoryboard(_oldContentPresenter, movingBackwards, duration);
        _activeEnterStoryboard = fast
            ? transitionInfo?.CreateFastEnterStoryboard(activeHost, movingBackwards, duration)
            : transitionInfo?.CreateEnterStoryboard(activeHost, movingBackwards, duration);

        var version = _navigationVersion;
        WhenContentReady(version, () =>
        {
            RestoreNavigationScrollPosition(_pendingRestoreEntry);
            if (HasAnimatingAncestorFrame())
            {
                CompleteTransition(newContent);
                return;
            }
            Trace.WriteLine($"NavigationTransitionStarted: {newContent.GetType().Name}, ready={Stopwatch.GetElapsedTime(_navigationStartedAt).TotalMilliseconds:F1}ms");
            var remaining = (_activeExitStoryboard is null ? 0 : 1) + (_activeEnterStoryboard is null ? 0 : 1);
            if (remaining == 0)
            {
                CompleteTransition(newContent);
                return;
            }

            void Finished()
            {
                if (version == _navigationVersion && --remaining == 0)
                    CompleteTransition(newContent);
            }

            if (_activeExitStoryboard is not null)
            {
                _exitCompleted = (_, _) => Finished();
                _activeExitStoryboard.Completed += _exitCompleted;
            }
            if (_activeEnterStoryboard is not null)
            {
                _enterCompleted = (_, _) => Finished();
                _activeEnterStoryboard.Completed += _enterCompleted;
            }
            try
            {
                // Fast performs one handoff once the real target is loaded. No exit clock or blank phase.
                if (fast)
                {
                    ClearOldTransitionPresenter();
                    // Commit the first visible state before the animation clock's first sample.
                    activeHost.Opacity = transitionInfo is SlideNavigationTransitionInfo ? 1 : 0;
                }
                Panel.SetZIndex(activeHost, 2);
                RestoreActiveHostVisibilityForEnter(activeHost);
                _activeExitStoryboard?.Begin(_oldContentPresenter, true);
                _activeEnterStoryboard?.Begin(activeHost, true);
            }
            catch (InvalidOperationException ex)
            {
                Trace.WriteLine($"Navigation transition failed: {ex}");
                CompleteTransition(newContent);
            }
        }, deferTransition: !fast);
    }

    private bool ShouldAnimate(ModernNavigationTransitionInfo? transitionInfo)
    {
        return IsAnimationEnabled
            && neo_bpsys_wpf.Controls.Modern.Motion.ApplicationMotion.IsEnabled
            && (TransitionDuration is null || TransitionDuration > TimeSpan.Zero)
            && transitionInfo is not null
            && transitionInfo is not SuppressNavigationTransitionInfo;
    }

    private bool HasAnimatingAncestorFrame()
    {
        for (var ancestor = VisualTreeHelper.GetParent(this); ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
            if (ancestor is ModernFrame frame && (frame._activeEnterStoryboard is not null || frame._activeExitStoryboard is not null))
                return true;
        return false;
    }

    private void WhenContentReady(int version, Action action, bool deferTransition = true)
    {
        void Queue()
        {
            if (!deferTransition)
            {
                if (version == _navigationVersion) action();
                return;
            }
            _pendingTransitionOperation = Dispatcher.BeginInvoke(() =>
            {
                _pendingTransitionOperation = null;
                if (version == _navigationVersion) action();
            }, DispatcherPriority.Loaded);
        }
        if (_activeContent is not { IsLoaded: false } content)
        {
            Queue();
            return;
        }
        _waitingContent = content;
        _contentLoaded = (_, _) =>
        {
            content.Loaded -= _contentLoaded;
            _contentLoaded = null;
            _waitingContent = null;
            if (version == _navigationVersion) Queue();
        };
        content.Loaded += _contentLoaded;
    }

    private void CompleteTransition(FrameworkElement? activeContent)
    {
        if (!HasTemplateParts)
        {
            return;
        }

        RemoveStoryboards();

        ClearOldTransitionPresenter();

        _contentScrollHost.IsHitTestVisible = true;
        NormalizeActiveTransitionElement(_contentScrollHost);

        _directContentPresenter.IsHitTestVisible = true;
        NormalizeActiveTransitionElement(_directContentPresenter);
        RestoreActiveHostState();
        RestoreNavigationContext(_pendingRestoreEntry);
        _pendingRestoreEntry = null;

        if (activeContent is not null)
        {
            ClearAnimatedState(activeContent);
        }
        var completed = _pendingNavigation;
        _pendingNavigation = null;
        if (completed is not null)
        {
            if (completed.Content is IModernFrameNavigationAware currentPage)
                currentPage.OnNavigatedTo(completed);
            NavigationCompleted?.Invoke(this, completed);
        }
    }

    private void StopTransition()
    {
        _navigationVersion++;
        var stoppedNavigation = _pendingNavigation;
        _pendingNavigation = null;
        _pendingRestoreEntry = null;
        if (stoppedNavigation is not null)
            NavigationStopped?.Invoke(this, stoppedNavigation);
        if (_waitingContent is not null && _contentLoaded is not null)
            _waitingContent.Loaded -= _contentLoaded;
        _waitingContent = null;
        _contentLoaded = null;
        _pendingTransitionOperation?.Abort();
        _pendingTransitionOperation = null;
        if (!HasTemplateParts)
        {
            return;
        }

        RemoveStoryboards();

        ClearOldTransitionPresenter();

        _contentScrollHost.IsHitTestVisible = true;
        _contentScrollHost.ClearValue(OpacityProperty);
        _contentScrollHost.ClearValue(RenderTransformProperty);

        _directContentPresenter.IsHitTestVisible = true;
        _directContentPresenter.ClearValue(OpacityProperty);
        _directContentPresenter.ClearValue(RenderTransformProperty);
        RestoreActiveHostState();
    }

    private void RemoveStoryboards()
    {
        if (_activeExitStoryboard is not null)
        {
            _activeExitStoryboard.Completed -= _exitCompleted;
            _activeExitStoryboard.Remove(_oldContentPresenter!);
        }
        if (_activeEnterStoryboard is not null)
        {
            _activeEnterStoryboard.Completed -= _enterCompleted;
            _activeEnterStoryboard.Remove(GetActiveTransitionElement());
        }
        _exitCompleted = null;
        _enterCompleted = null;
        _activeExitStoryboard = null;
        _activeEnterStoryboard = null;
    }

    private void ClearOldTransitionPresenter()
    {
        if (!HasTemplateParts)
        {
            return;
        }

        ReleaseHostedContent(_oldContentPresenter.Content as FrameworkElement);
        _oldContentPresenter.Content = null;
        _oldContentPresenter.Visibility = Visibility.Collapsed;
        _oldContentPresenter.IsHitTestVisible = false;
        _oldContentPresenter.ClearValue(OpacityProperty);
        _oldContentPresenter.ClearValue(RenderTransformProperty);
    }

    private void RestoreActiveHostVisibilityForEnter(FrameworkElement activeHost)
    {
        activeHost.Visibility = Visibility.Visible;
        activeHost.IsHitTestVisible = false;
    }

    private void UpdateActiveHost()
    {
        EnsureTemplateParts();

        if (_activeContent is null)
        {
            return;
        }

        StopTransition();
        var oldHostedContent = _activeHostedContent;
        DetachFromActiveHost();
        ReleaseHostedContent(oldHostedContent);
        AttachToActiveHost(_activeContent);
    }

    private void AttachToActiveHost(
        FrameworkElement content,
        bool restoreActiveHostState = true,
        bool pageHostAlreadyAcquired = false)
    {
        EnsureTemplateParts();

        if (!pageHostAlreadyAcquired && !TryAcquirePageHost(content, out var pageHostException))
            throw pageHostException!;

        var hostedContent = CreateHostedContent(content);
        _activeHostedContent = hostedContent;
        _isUsingContentScrollHostForActiveContent = ShouldUseContentScrollHost(content, hostedContent);

        if (_isUsingContentScrollHostForActiveContent)
        {
            _directContentPresenter.Content = null;
            _directContentPresenter.Visibility = Visibility.Collapsed;
            _contentScrollHost.Visibility = Visibility.Visible;
            _newContentPresenter.Content = hostedContent;
            _contentScrollHost.Content = _newContentPresenter;
        }
        else
        {
            _newContentPresenter.Content = null;
            _contentScrollHost.Visibility = Visibility.Collapsed;
            _directContentPresenter.Visibility = Visibility.Visible;
            _directContentPresenter.Content = hostedContent;
        }

        if (restoreActiveHostState)
        {
            RestoreActiveHostState();
        }
    }

    private void DetachFromActiveHost()
    {
        if (!HasTemplateParts)
        {
            return;
        }

        _newContentPresenter.Content = null;
        _directContentPresenter.Content = null;
        _activeHostedContent = null;

        if (!ReferenceEquals(_contentScrollHost.Content, _newContentPresenter))
        {
            _contentScrollHost.Content = _newContentPresenter;
        }
    }

    private bool ShouldUseContentScrollHost(FrameworkElement content, FrameworkElement hostedContent)
    {
        if (!IsContentScrollHostEnabled)
        {
            return false;
        }

        return ContentScrollHostMode switch
        {
            ModernFrameContentScrollHostMode.Enabled => true,
            ModernFrameContentScrollHostMode.Disabled => false,
            ModernFrameContentScrollHostMode.Auto => !ContentRequestsDirectScrollOwnership(content, hostedContent),
            _ => true
        };
    }

    private static bool ContentRequestsDirectScrollOwnership(FrameworkElement content, FrameworkElement hostedContent)
    {
        return ModernScroll.GetOwnership(content) == ModernScrollOwnership.Self
            || ModernScroll.GetOwnership(hostedContent) == ModernScrollOwnership.Self;
    }

    private FrameworkElement CreateHostedContent(FrameworkElement content)
    {
        if (content is not Page page)
        {
            return content;
        }

        return new ModernFramePageHost(this, page);
    }

    private bool TryAcquirePageHost(FrameworkElement content, out Exception? exception)
    {
        if (content is not Page page)
        {
            exception = null;
            return true;
        }

        lock (PageHostOwnersLock)
        {
            if (PageHostOwners.TryGetValue(page, out var existingOwner))
            {
                if (!ReferenceEquals(existingOwner.Frame, this))
                {
                    exception = CreatePageOwnershipException(page);
                    return false;
                }

                existingOwner.ReferenceCount++;
                exception = null;
                return true;
            }

            if (page.Parent is not null)
            {
                exception = CreatePageOwnershipException(page);
                return false;
            }

            PageHostOwners.Add(page, new PageHostOwner(this));
            exception = null;
            return true;
        }
    }

    private static InvalidOperationException CreatePageOwnershipException(Page page) => new(
        $"The WPF Page '{page.GetType().FullName}' is already hosted by another frame. Register page views as transient or navigate distinct Page instances in independent frames.");

    private static void ReleasePageHost(Page page, ModernFrame owner)
    {
        lock (PageHostOwnersLock)
        {
            if (!PageHostOwners.TryGetValue(page, out var currentOwner)
                || !ReferenceEquals(currentOwner.Frame, owner))
            {
                return;
            }

            currentOwner.ReferenceCount--;
            if (currentOwner.ReferenceCount <= 0)
                PageHostOwners.Remove(page);
        }
    }

    private static void ReleaseHostedContent(FrameworkElement? hostedContent)
    {
        if (hostedContent is ModernFramePageHost frame)
        {
            frame.ClearPage();
        }
    }

    private FrameworkElement GetActiveTransitionElement()
    {
        EnsureTemplateParts();
        return _isUsingContentScrollHostForActiveContent ? _contentScrollHost : _directContentPresenter;
    }

    private void ResetActiveScrollHostToTop()
    {
        if (!HasTemplateParts || !_isUsingContentScrollHostForActiveContent)
        {
            return;
        }

        ScrollAnimationHelper.CancelVerticalAnimation(_contentScrollHost!);
        ScrollAnimationHelper.CancelHorizontalAnimation(_contentScrollHost!);
        _contentScrollHost!.ScrollToHorizontalOffset(0);
        _contentScrollHost!.ScrollToVerticalOffset(0);
        _contentScrollHost.UpdateLayout();
    }

    private void RestoreNavigationContext(ModernFrameJournalEntry? entry)
    {
        if (entry is null)
            return;

        RestoreNavigationScrollPosition(entry);
        if (entry.FocusedElement?.TryGetTarget(out var focusedElement) == true
            && focusedElement.IsVisible
            && focusedElement.IsEnabled
            && focusedElement.Focusable
            && IsVisualDescendantOf(focusedElement, _activeContent))
        {
            focusedElement.Focus();
        }
    }

    private void RestoreNavigationScrollPosition(ModernFrameJournalEntry? entry)
    {
        if (entry is null || !_isUsingContentScrollHostForActiveContent || _contentScrollHost is null)
            return;

        ScrollAnimationHelper.CancelVerticalAnimation(_contentScrollHost);
        ScrollAnimationHelper.CancelHorizontalAnimation(_contentScrollHost);
        _contentScrollHost.ScrollToHorizontalOffset(entry.HorizontalOffset);
        _contentScrollHost.ScrollToVerticalOffset(entry.VerticalOffset);
        _contentScrollHost.UpdateLayout();
    }

    private static bool IsVisualDescendantOf(DependencyObject? element, DependencyObject? ancestor)
    {
        if (element is null || ancestor is null)
            return false;

        var current = element;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;

            DependencyObject? parent = null;
            if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
            {
                parent = VisualTreeHelper.GetParent(current);
            }
            else
            {
                parent = LogicalTreeHelper.GetParent(current);
            }
            current = parent;
        }

        return false;
    }

    private void PrepareActiveHostForEnterTransition()
    {
        if (!HasTemplateParts)
        {
            return;
        }

        _contentScrollHost.IsHitTestVisible = false;
        _directContentPresenter.IsHitTestVisible = false;

        if (_isUsingContentScrollHostForActiveContent)
        {
            _contentScrollHost.Visibility = Visibility.Visible;
            _contentScrollHost.Opacity = 0;
            _directContentPresenter.Visibility = Visibility.Collapsed;
            return;
        }

        _directContentPresenter.Visibility = Visibility.Visible;
        _directContentPresenter.Opacity = 0;
        _contentScrollHost.Visibility = Visibility.Collapsed;
    }

    private void RestoreActiveHostState()
    {
        if (!HasTemplateParts)
        {
            return;
        }

        if (_isUsingContentScrollHostForActiveContent)
        {
            _contentScrollHost.Visibility = Visibility.Visible;
            _contentScrollHost.IsHitTestVisible = true;
            NormalizeActiveTransitionElement(_contentScrollHost);

            _directContentPresenter.Visibility = Visibility.Collapsed;
        }
        else
        {
            _directContentPresenter.Visibility = Visibility.Visible;
            _directContentPresenter.IsHitTestVisible = true;
            NormalizeActiveTransitionElement(_directContentPresenter);

            _contentScrollHost.Visibility = Visibility.Collapsed;
        }
    }

    private static void ClearAnimatedState(FrameworkElement element)
    {
        element.ClearValue(OpacityProperty);
    }

    private static void NormalizeActiveTransitionElement(FrameworkElement element)
    {
        element.Opacity = 1;
        element.ClearValue(Panel.ZIndexProperty);

        if (element.RenderTransform is TranslateTransform translateTransform)
        {
            translateTransform.X = 0;
            translateTransform.Y = 0;
        }
    }

    private void UpdateCanGoBack()
    {
        CanGoBack = _backStack.Count > 0;
        SetValue(BackStackDepthPropertyKey, _backStack.Count);
        UpdateCanGoForward();
    }

    private void UpdateCanGoForward() => CanGoForward = _forwardStack.Count > 0;

    private bool HasTemplateParts =>
        _root is not null
        && _oldContentPresenter is not null
        && _newContentPresenter is not null
        && _directContentPresenter is not null
        && _contentScrollHost is not null;

    private void EnsureTemplateParts()
    {
        if (HasTemplateParts)
        {
            return;
        }

        ApplyTemplate();

        if (!HasTemplateParts)
        {
            throw new InvalidOperationException("ModernFrame template parts are unavailable.");
        }
    }

    private sealed class ModernFramePageHost : System.Windows.Controls.Frame
    {
        private readonly ModernFrame _owner;
        private readonly Page _page;
        private bool _isPageNavigated;
        private bool _isCleared;
        private DispatcherOperation? _pendingPageNavigation;

        public ModernFramePageHost(ModernFrame owner, Page page)
        {
            _owner = owner;
            _page = page;
            Focusable = false;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            NavigationUIVisibility = System.Windows.Navigation.NavigationUIVisibility.Hidden;
            Loaded += OnLoaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_isCleared || _isPageNavigated)
            {
                return;
            }

            _pendingPageNavigation ??= Dispatcher.BeginInvoke(NavigateToPage, DispatcherPriority.Loaded);
        }

        private void NavigateToPage()
        {
            _pendingPageNavigation = null;
            if (_isCleared || _isPageNavigated)
            {
                return;
            }

            _isPageNavigated = true;
            Navigate(_page);
        }

        public void ClearPage()
        {
            if (_isCleared)
                return;

            _pendingPageNavigation?.Abort();
            _pendingPageNavigation = null;
            Loaded -= OnLoaded;
            _isCleared = true;
            _isPageNavigated = false;

            while (CanGoBack)
            {
                RemoveBackEntry();
            }

            Content = null;
            ReleasePageHost(_page, _owner);
        }
    }

    private sealed class PageHostOwner(ModernFrame frame)
    {
        public ModernFrame Frame { get; } = frame;
        public int ReferenceCount { get; set; } = 1;
    }
}
