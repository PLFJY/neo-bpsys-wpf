#nullable enable
using System.Windows;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Services.Registry;

namespace neo_bpsys_wpf.Services;

/// <summary>目标页面已完成呈现时的通知。</summary>
public sealed class NavigationPageChangedEventArgs : EventArgs
{
    /// <summary>目标页面类型。</summary>
    public required Type PageType { get; init; }
    /// <summary>目标实例。</summary>
    public object? PageContent { get; init; }
    /// <summary>导航原因。</summary>
    public string Reason { get; init; } = "Navigate";
}

/// <summary>应用路由创建或宿主加载失败的信息。</summary>
/// <param name="targetType">请求的目标类型。</param>
/// <param name="exception">实际失败原因。</param>
public sealed class BackendNavigationFailedEventArgs(Type targetType, Exception exception) : EventArgs
{
    /// <summary>目标类型。</summary>
    public Type TargetType { get; } = targetType;
    /// <summary>实际失败原因。</summary>
    public Exception Exception { get; } = exception;
    /// <summary>是否已处理异常；设为 true 后异步导航返回 false。</summary>
    public bool Handled { get; set; }
}

/// <summary>根据注册树激活祖先宿主，统一管理应用路由和完整路由历史。</summary>
/// <param name="services">应用 DI 容器。</param>
/// <param name="settingsHostService">运行模式设置。</param>
/// <param name="logger">导航日志。</param>
public sealed class NavigationService(IServiceProvider services, ISettingsHostService settingsHostService,
    ILogger<NavigationService> logger) : IBackendNavigationService
{
    private readonly Dictionary<string, HostRegistration> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Route> _lastRoutes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Route> _backStack = [];
    private readonly List<Route> _forwardStack = [];
    private BackendNavigationNode? _tree;
    private Route? _currentRoute;
    private CancellationTokenSource? _navigationCancellation;
    private Route? _pendingRoute;
    private Task<bool>? _pendingTask;
    private bool IsClassicMode => settingsHostService.Settings.IsClassicMode;

    /// <inheritdoc />
    public bool IsNavigationEnabled => !IsClassicMode;

    /// <inheritdoc />
    public Type? CurrentPageType => CurrentPageContent?.GetType();
    /// <inheritdoc />
    public object? CurrentPageContent { get; private set; }
    /// <inheritdoc />
    public event EventHandler<NavigationPageChangedEventArgs>? PageChanged;
    /// <inheritdoc />
    public event EventHandler<BackendNavigationFailedEventArgs>? NavigationFailed;

    /// <inheritdoc />
    public void AttachNavigationHost(IBackendNavigationView navigation, ModernFrame frame)
    {
        if (IsClassicMode) return;
        frame.Dispatcher.VerifyAccess();
        if (_hosts.TryGetValue("root", out var existing) && ReferenceEquals(existing.Navigation, navigation) && ReferenceEquals(existing.Frame, frame)) return;
        Dispose();
        _tree = BackendPagesRegistryService.BuildTree();
        RegisterHost("root", navigation, frame);
    }

    /// <inheritdoc />
    public IDisposable RegisterNavigationHost(string navigationId, IBackendNavigationView navigation, ModernFrame frame)
    {
        frame.Dispatcher.VerifyAccess();
        var node = Nodes().SingleOrDefault(node => node.Id.Equals(navigationId, StringComparison.OrdinalIgnoreCase));
        if (node is null || node.IsPage || node.Parent is null)
            throw new InvalidOperationException($"'{navigationId}' is not a registered child navigation node.");
        var registration = RegisterHost(node.Id, navigation, frame);
        if (navigation.MenuItems.Count == 0 && navigation.MenuItemsSource is null)
            foreach (var child in node.Children) navigation.MenuItems.Add(CreateMenuItem(child));
        return registration;
    }

    internal static ModernNavigationViewItem CreateMenuItem(BackendNavigationNode node) => new()
    {
        Content = node.Name, Icon = node.Icon, TargetPageType = node.ContentType, TargetPageTag = node.Id
    };

    private HostRegistration RegisterHost(string id, IBackendNavigationView navigation, ModernFrame frame)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(frame);
        if (_hosts.ContainsKey(id) || _hosts.Values.Any(host => ReferenceEquals(host.Frame, frame) || ReferenceEquals(host.Navigation, navigation)))
            throw new InvalidOperationException($"Navigation host '{id}' or its controls are already registered.");
        if (frame.CanGoBack || frame.CanGoForward)
            throw new InvalidOperationException("Clear the standalone frame journal before registering it as an application route host.");
        var registration = new HostRegistration(this, id, navigation, frame);
        _hosts.Add(id, registration);
        return registration;
    }

    /// <inheritdoc />
    public bool Navigate(Type pageType) => Navigate(pageType, null);
    /// <inheritdoc />
    public bool Navigate(Type pageType, object? dataContext) => Accept(Start(pageType, dataContext, true, default, null));
    /// <inheritdoc />
    public bool Navigate(string pageTag) => Navigate(pageTag, null);
    /// <inheritdoc />
    public bool Navigate(string pageTag, object? dataContext)
    {
        if (IsClassicMode) return false;
        var type = ResolveTag(pageTag);
        return type is not null && Navigate(type, dataContext);
    }
    /// <inheritdoc />
    public bool NavigateWithHierarchy(Type pageType) => Navigate(pageType);
    /// <inheritdoc />
    public bool NavigateWithHierarchy(Type pageType, object? dataContext) => Navigate(pageType, dataContext);

    /// <inheritdoc />
    public Task<bool> NavigateAsync(Type pageType, object? parameter = null, CancellationToken cancellationToken = default) =>
        Start(pageType, parameter, false, cancellationToken, null);
    /// <inheritdoc />
    public Task<bool> NavigateAsync(string pageTag, object? parameter = null, CancellationToken cancellationToken = default)
    {
        if (IsClassicMode) return Task.FromResult(false);
        var type = ResolveTag(pageTag);
        return type is null ? Task.FromResult(false) : NavigateAsync(type, parameter, cancellationToken);
    }

    private Type? ResolveTag(string tag)
    {
        VerifyAccess();
        if (string.IsNullOrWhiteSpace(tag)) return null;
        return Nodes().FirstOrDefault(node => node.Id.Equals(tag, StringComparison.OrdinalIgnoreCase) || node.ContentType?.FullName == tag)?.ContentType
            ?? _hosts.Values.SelectMany(host => Entries(host.Navigation)).FirstOrDefault(entry =>
                string.Equals(entry.TargetPageTag, tag, StringComparison.OrdinalIgnoreCase)
                || string.Equals((entry.SourceItem as FrameworkElement)?.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))?.TargetPageType;
    }

    private Task<bool> Start(Type type, object? parameter, bool legacyDataContext, CancellationToken token,
        ModernNavigationTransitionInfo? transition)
    {
        if (IsClassicMode) return Task.FromResult(false);
        ArgumentNullException.ThrowIfNull(type);
        VerifyAccess();
        var target = Nodes().FirstOrDefault(node => node.ContentType == type);
        if (target is not null)
        {
            while (!target.IsPage && target.Children.Count > 0)
            {
                if (_lastRoutes.TryGetValue(target.Id, out var remembered))
                {
                    target = remembered.Path[^1];
                    parameter ??= remembered.Parameter;
                    break;
                }
                target = target.Children.FirstOrDefault(child => child.Id.Equals(target.DefaultChildId, StringComparison.OrdinalIgnoreCase)) ?? target.Children[0];
            }
        }
        // Unregistered root pages retain the V3 Type-navigation contract.
        var path = target is null ? Array.Empty<BackendNavigationNode>() : PathTo(target).ToArray();
        var route = new Route(target?.ContentType ?? type, path, parameter, legacyDataContext);
        if (_pendingRoute is { } pending && _pendingTask is { IsCompleted: false } task
            && SameDestination(pending, route) && _navigationCancellation?.IsCancellationRequested == false)
            return WaitForExistingRequestAsync(task, token);
        if (_navigationCancellation is null && _currentRoute is { } current && SameDestination(current, route) && IsRouteActive(route))
            return Task.FromResult(!token.IsCancellationRequested);
        return Begin(route, transition, 0, token);
    }

    private static bool SameDestination(Route first, Route second) =>
        first.Type == second.Type && Equals(first.Parameter, second.Parameter) && first.LegacyDataContext == second.LegacyDataContext;

    private bool IsRouteActive(Route route) => route.Path.Length == 0
        ? _hosts["root"].Frame.CurrentContent?.GetType() == route.Type
        : route.Path.All(node => _hosts.TryGetValue(node.ParentId!, out var host) && host.Frame.CurrentContent?.GetType() == node.ContentType);

    private static async Task<bool> WaitForExistingRequestAsync(Task<bool> task, CancellationToken token)
    {
        try { return await task.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }

    private Task<bool> Begin(Route route, ModernNavigationTransitionInfo? transition, int direction, CancellationToken token)
    {
        _navigationCancellation?.Cancel();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _navigationCancellation = cancellation;
        CaptureContext(_currentRoute);
        _pendingRoute = route;
        return _pendingTask = ExecuteAsync(route, transition, direction, cancellation);
    }

    private async Task<bool> ExecuteAsync(Route route, ModernNavigationTransitionInfo? transition, int direction, CancellationTokenSource cancellation, bool restoreOnFailure = true)
    {
        var token = cancellation.Token;
        var previousRoute = _currentRoute;
        var committed = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var mode = direction < 0 ? ModernFrameNavigationMode.Back : direction > 0 ? ModernFrameNavigationMode.Forward : ModernFrameNavigationMode.New;
            var targetContent = CreateContent(route.Type);
            var targetEvent = new ModernFrameNavigationEventArgs(targetContent, route.Parameter, mode, transition);
            var departures = GetDepartingDescendantFrames(route).ToArray();
            foreach (var frame in departures)
            {
                if (!frame.RequestRouteDeparture(targetEvent)) return false;
                token.ThrowIfCancellationRequested();
            }
            var steps = route.Path.Length == 0 ? new BackendNavigationNode?[] { null } : route.Path.Cast<BackendNavigationNode?>().ToArray();
            HostRegistration? terminalHost = null;
            var terminalNavigated = false;
            for (var index = 0; index < steps.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var node = steps[index];
                var hostId = node?.ParentId ?? "root";
                if (!_hosts.TryGetValue(hostId, out var host))
                    throw new InvalidOperationException($"Navigation '{hostId}' did not register its host during Loaded.");
                terminalHost = host;
                var last = index == steps.Length - 1;
                var type = node?.ContentType ?? route.Type;
                var parameter = last ? route.Parameter : null;
                // Compare actual content: a superseded route may have activated only part of its path.
                var sameContent = host.Frame.CurrentContent?.GetType() == type;
                if (!sameContent || last && !Equals(host.Parameter, parameter))
                {
                    var content = last ? targetContent : CreateContent(type);
                    if (last && route.LegacyDataContext && parameter is not null) content.DataContext = parameter;
                    if (!host.Frame.NavigateForRoute(content, parameter, last ? transition : new SuppressNavigationTransitionInfo(), mode)) return false;
                    token.ThrowIfCancellationRequested();
                    host.Parameter = parameter;
                    if (last) terminalNavigated = true;
                }
                host.Navigation.SelectedItem = Entries(host.Navigation).FirstOrDefault(entry => entry.TargetPageType == type)?.SourceItem;
                if (last)
                {
                    Commit(route, direction);
                    committed = true;
                    CurrentPageContent = host.Frame.CurrentContent;
                    foreach (var frame in departures) frame.CompleteRouteDeparture(targetEvent);
                    UpdateBackButtons();
                }
                await WaitForFrameAsync(host.Frame, token);
                token.ThrowIfCancellationRequested();
                if (!last && node is not null && !_hosts.ContainsKey(node.Id))
                    throw new InvalidOperationException($"Navigation '{node.Id}' must register its local host from Loaded.");
            }
            if (!terminalNavigated) terminalHost!.Frame.CompleteRouteArrival(targetEvent);
            if (direction != 0 && route.Context is { } saved)
            {
                var scroll = terminalHost!.Frame.ContentScrollHost;
                scroll.ScrollToHorizontalOffset(saved.X);
                scroll.ScrollToVerticalOffset(saved.Y);
                if (saved.Focus?.TryGetTarget(out var focus) == true && focus.IsVisible
                    && terminalHost.Frame.IsAncestorOf(focus)) focus.Focus();
            }
            PageChanged?.Invoke(this, new NavigationPageChangedEventArgs
            {
                PageType = route.Type, PageContent = terminalHost!.Frame.CurrentContent,
                Reason = direction < 0 ? "GoBack" : direction > 0 ? "GoForward" : "Navigate"
            });
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception exception)
        {
            var args = new BackendNavigationFailedEventArgs(route.Type, exception);
            NavigationFailed?.Invoke(this, args);
            if (args.Handled) return false;
            throw;
        }
        finally
        {
            // An ancestor may already be mounted when a later child refuses/cancels/fails.
            // Restore the last committed route only while this request still owns the UI;
            // a superseding request must be allowed to continue from the actual mounted path.
            if (restoreOnFailure && !committed && previousRoute is not null
                && ReferenceEquals(_navigationCancellation, cancellation) && !IsRouteActive(previousRoute))
            {
                var restoration = new CancellationTokenSource();
                _navigationCancellation = restoration;
                _pendingRoute = previousRoute;
                if (!await ExecuteAsync(previousRoute, new SuppressNavigationTransitionInfo(), 0, restoration, restoreOnFailure: false))
                    logger.LogError("The previously committed route {PageType} could not be restored after navigation failed.", previousRoute.Type);
            }
            if (ReferenceEquals(_navigationCancellation, cancellation))
            {
                _navigationCancellation = null;
                _pendingRoute = null;
            }
            cancellation.Dispose();
        }
    }

    private FrameworkElement CreateContent(Type type)
    {
        var registered = Nodes().Any(node => node.ContentType == type);
        return services.GetService(type) as FrameworkElement
            ?? (!registered ? Activator.CreateInstance(type) as FrameworkElement : null)
            ?? throw new InvalidOperationException($"Navigation type '{type.FullName}' must be registered in DI as a FrameworkElement.");
    }

    private IEnumerable<ModernFrame> GetDepartingDescendantFrames(Route route)
    {
        if (_currentRoute is not { } previous || !IsRouteActive(previous)) yield break;
        var common = 0;
        while (common < previous.Path.Length && common < route.Path.Length
            && previous.Path[common].ContentType == route.Path[common].ContentType) common++;
        // The frame at the divergence receives Navigate itself. Its descendants would otherwise
        // only receive WPF Unloaded, losing their cancellable navigation lifecycle.
        foreach (var node in previous.Path.Skip(common + 1).Reverse())
            if (_hosts.TryGetValue(node.ParentId!, out var host)) yield return host.Frame;
    }

    private void Commit(Route route, int direction)
    {
        if (_currentRoute is { } previous && (previous.Type != route.Type || !Equals(previous.Parameter, route.Parameter)))
        {
            if (direction < 0) { _backStack.RemoveAt(_backStack.Count - 1); _forwardStack.Add(previous); }
            else if (direction > 0) { _forwardStack.RemoveAt(_forwardStack.Count - 1); _backStack.Add(previous); }
            else { _backStack.Add(previous); _forwardStack.Clear(); }
        }
        _currentRoute = route;
        foreach (var node in route.Path.Where(node => !node.IsPage)) _lastRoutes[node.Id] = route;
    }

    private void CaptureContext(Route? route)
    {
        if (route is null || !_hosts.TryGetValue(route.Path.LastOrDefault()?.ParentId ?? "root", out var host)) return;
        var scroll = host.Frame.ContentScrollHost;
        var focus = System.Windows.Input.Keyboard.FocusedElement as UIElement;
        if (focus is not null && !host.Frame.IsAncestorOf(focus)) focus = null;
        route.Context = new(scroll.HorizontalOffset, scroll.VerticalOffset, focus is null ? null : new(focus));
    }

    private static async Task WaitForFrameAsync(ModernFrame frame, CancellationToken token)
    {
        var expectedContent = frame.CurrentContent as FrameworkElement;
        if (expectedContent is null) throw new InvalidOperationException("A navigation host has no current content.");
        if (!frame.IsNavigationPending && expectedContent.IsLoaded) return;
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void TryReady()
        {
            if (!frame.IsNavigationPending && expectedContent.IsLoaded) ready.TrySetResult(true);
        }
        void Complete(object? sender, ModernFrameNavigationEventArgs args)
        {
            if (ReferenceEquals(args.Content, expectedContent)) TryReady();
        }
        void Loaded(object sender, RoutedEventArgs args) => TryReady();
        void Stop(object? sender, ModernFrameNavigationEventArgs args) => ready.TrySetCanceled();
        frame.NavigationCompleted += Complete;
        frame.NavigationStopped += Stop;
        expectedContent.Loaded += Loaded;
        try { TryReady(); await ready.Task.WaitAsync(token); }
        finally { frame.NavigationCompleted -= Complete; frame.NavigationStopped -= Stop; expectedContent.Loaded -= Loaded; }
    }

    /// <inheritdoc />
    public bool GoBack() => MoveHistory(-1);
    /// <inheritdoc />
    public bool GoForward() => MoveHistory(1);
    private bool MoveHistory(int direction)
    {
        if (IsClassicMode) return false;
        VerifyAccess();
        var stack = direction < 0 ? _backStack : _forwardStack;
        return stack.Count > 0 && Accept(Begin(stack[^1], new EntranceNavigationTransitionInfo(), direction, default));
    }
    private bool Accept(Task<bool> task)
    {
        if (task.IsCompleted) return task.GetAwaiter().GetResult();
        Observe(task);
        return true;
    }
    private async void Observe(Task<bool> task)
    {
        try { await task; }
        catch (Exception ex) { logger.LogError(ex, "Application navigation failed."); }
    }
    private void VerifyAccess()
    {
        if (!_hosts.TryGetValue("root", out var root)) throw new InvalidOperationException("Root navigation host has not been attached.");
        root.Frame.Dispatcher.VerifyAccess();
    }
    private IEnumerable<BackendNavigationNode> Nodes() => _tree is null ? [] : Descendants(_tree);
    private static IEnumerable<BackendNavigationNode> Descendants(BackendNavigationNode node) => new[] { node }.Concat(node.Children.SelectMany(Descendants));
    private static IEnumerable<BackendNavigationNode> PathTo(BackendNavigationNode node) => node.Parent?.Parent is not null ? PathTo(node.Parent).Append(node) : [node];
    private static IEnumerable<ModernNavigationEntry> Entries(IBackendNavigationView view) => view.MenuEntries.Concat(view.FooterMenuEntries).SelectMany(EntryTree);
    private static IEnumerable<ModernNavigationEntry> EntryTree(ModernNavigationEntry entry) => new[] { entry }.Concat(entry.Children.SelectMany(EntryTree));
    private void UpdateBackButtons()
    {
        foreach (var host in _hosts.Values) host.Navigation.IsBackEnabled = _backStack.Count > 0;
    }

    /// <summary>释放运行时宿主和导航等待；静态 Attribute 注册信息保持不变。</summary>
    public void Dispose()
    {
        _navigationCancellation?.Cancel();
        _navigationCancellation = null;
        _pendingRoute = null;
        _pendingTask = null;
        foreach (var host in _hosts.Values.ToArray()) host.Dispose();
        _lastRoutes.Clear();
        _backStack.Clear();
        _forwardStack.Clear();
        _currentRoute = null;
        CurrentPageContent = null;
    }
    private sealed record Route(Type Type, BackendNavigationNode[] Path, object? Parameter, bool LegacyDataContext)
    {
        public RouteContext? Context { get; set; }
    }
    private sealed record RouteContext(double X, double Y, WeakReference<UIElement>? Focus);
    private sealed class HostRegistration : IDisposable
    {
        private readonly NavigationService _owner;
        private readonly string _id;
        private readonly bool _previousStackEnabled;
        private bool _disposed;
        public HostRegistration(NavigationService owner, string id, IBackendNavigationView navigation, ModernFrame frame)
        {
            _owner = owner; _id = id; Navigation = navigation; Frame = frame;
            Parameter = frame.CurrentNavigationParameter;
            _previousStackEnabled = frame.IsNavigationStackEnabled;
            frame.IsNavigationStackEnabled = false;
            navigation.NavigationItemInvoked += Invoked;
            navigation.BackRequested += BackRequested;
        }
        public IBackendNavigationView Navigation { get; }
        public ModernFrame Frame { get; }
        public object? Parameter { get; set; }
        private void Invoked(object? sender, ModernNavigationViewItemInvokedEventArgs args)
        {
            if (args.TargetPageType is not { } type) return;
            args.Handled = true;
            args.NavigationSucceeded = _owner.Accept(_owner.Start(type, null, false, default, args.RecommendedNavigationTransitionInfo));
        }
        private void BackRequested(object? sender, ModernNavigationViewBackRequestedEventArgs args)
        {
            args.Handled = true;
            _owner.GoBack();
        }
        public void Dispose()
        {
            Frame.Dispatcher.VerifyAccess();
            if (_disposed) return;
            _disposed = true;
            Navigation.NavigationItemInvoked -= Invoked;
            Navigation.BackRequested -= BackRequested;
            Frame.IsNavigationStackEnabled = _previousStackEnabled;
            _owner._hosts.Remove(_id);
        }
    }
}
