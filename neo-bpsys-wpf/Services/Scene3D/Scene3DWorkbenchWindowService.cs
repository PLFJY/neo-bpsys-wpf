using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Views.Pages;
using neo_bpsys_wpf.Views.Windows;
using neo_bpsys_wpf.Services;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>在主导航与独立窗口间转移唯一的 3D 工作台页面实例。</summary>
public sealed class Scene3DWorkbenchWindowService
{
    private readonly IBackendNavigationService _navigation;
    private readonly IServiceProvider _services;
    private Scene3DWorkbenchWindow? _window;
    private Scene3DPage? _page;
    private bool _docking;
    private static string BoundsPath => Path.Combine(AppConstants.AppDataPath, "Scene3D", "workbench-window.json");

    /// <summary>创建工作台窗口协调器。</summary>
    /// <param name="navigation">后台主窗口导航服务。</param>
    /// <param name="services">用于获取单例工作台页面和新窗口的服务容器。</param>
    public Scene3DWorkbenchWindowService(IBackendNavigationService navigation, IServiceProvider services)
    { _navigation = navigation; _services = services; }

    /// <summary>窗口是否正在将工作台重新停靠。</summary>
    public bool IsDocking => _docking;

    /// <summary>完整工作台当前是否位于独立窗口。</summary>
    public bool IsFloating => _window is { IsVisible: true };

    /// <summary>独立窗口位置变化后触发，供工作台切换按钮更新状态。</summary>
    public event EventHandler? StateChanged;

    /// <summary>切换工作台的承载窗口。</summary>
    public void Toggle()
    {
        if (_docking) return;
        if (IsFloating) Dock(); else Float();
    }

    private bool _transferring;

    /// <summary>将当前工作台转移到独立可调整窗口。</summary>
    public async void Float()
    {
        if (_transferring) return;
        if (_window is { IsVisible: true }) { _window.Activate(); return; }
        _transferring = true;
        try
        {
            var page = _page ??= _services.GetRequiredService<Scene3DPage>();
            var window = _window ??= _services.GetRequiredService<Scene3DWorkbenchWindow>();
            window.LocationChanged -= OnWindowBoundsChanged;
            window.SizeChanged -= OnWindowBoundsChanged;
            window.StateChanged -= OnWindowStateChanged;
            window.LocationChanged += OnWindowBoundsChanged;
            window.SizeChanged += OnWindowBoundsChanged;
            window.StateChanged += OnWindowStateChanged;
            page.PrepareWorkbenchRehost();
            if (!await ChangeHostAsync(page, false, () =>
            {
                // 先释放内部 WPF Frame 的 Page，避免 ModernFrame 退场动画保留旧宿主。
                if (page.NavigationService is { } navigation) navigation.Content = null;
                return _navigation.Navigate(typeof(HomePage));
            }))
            {
                await page.CompleteWorkbenchRehostAsync();
                return;
            }
            RestoreBounds(window);
            await ChangeHostAsync(page, true, () =>
            {
                var accepted = window.HostFrame.Navigate(page);
                window.Show();
                window.Activate();
                return accepted;
            });
            await page.CompleteWorkbenchRehostAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Scene3D workbench float failed: {ex}");
        }
        finally
        {
            _transferring = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>将独立工作台页面放回主窗口并关闭独立窗口。</summary>
    public async void Dock()
    {
        if (_transferring || _window is not { } window || _page is not { } page) return;
        _transferring = _docking = true;
        try
        {
            SaveBounds(window);
            page.PrepareWorkbenchRehost();
            await ChangeHostAsync(page, false, () => window.HostFrame.Navigate(new Page()));
            if (!await ChangeHostAsync(page, true, () => _navigation.Navigate(typeof(Scene3DPage))))
            {
                await ChangeHostAsync(page, true, () => window.HostFrame.Navigate(page));
                await page.CompleteWorkbenchRehostAsync();
                return;
            }
            await page.CompleteWorkbenchRehostAsync();
            window.Close();
            _window = null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Scene3D workbench dock failed: {ex}");
        }
        finally
        {
            _docking = _transferring = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static async Task<bool> ChangeHostAsync(Page page, bool loading, Func<bool> navigate)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object sender, RoutedEventArgs args) => completion.TrySetResult();
        if (loading) page.Loaded += OnChanged; else page.Unloaded += OnChanged;
        try
        {
            var needsNotification = loading || page.IsLoaded;
            if (!navigate()) return false;
            if (needsNotification) await completion.Task;
            await page.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            return true;
        }
        finally
        {
            if (loading) page.Loaded -= OnChanged; else page.Unloaded -= OnChanged;
        }
    }

    private static void RestoreBounds(Window window)
    {
        try
        {
            if (!File.Exists(BoundsPath)) return;
            var bounds = JsonSerializer.Deserialize<WindowBounds>(File.ReadAllText(BoundsPath));
            if (bounds == null) return;
            window.Width = Math.Clamp(bounds.Width, window.MinWidth, Math.Max(window.MinWidth, SystemParameters.VirtualScreenWidth));
            window.Height = Math.Clamp(bounds.Height, window.MinHeight, Math.Max(window.MinHeight, SystemParameters.VirtualScreenHeight));
            window.Topmost = bounds.Topmost;
            var left = bounds.Left;
            var top = bounds.Top;
            if (!double.IsFinite(left) || !double.IsFinite(top)) return;
            var dpi = VisualTreeHelper.GetDpi(window);
            if (MonitorFromPoint(new NativePoint { X = (int)((left + window.Width / 2) * dpi.DpiScaleX), Y = (int)((top + 20) * dpi.DpiScaleY) }, 0) == IntPtr.Zero) return;
            window.Left = left; window.Top = top;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
    }

    private static void SaveBounds(Window window)
    {
        try
        {
            var directory = Path.GetDirectoryName(BoundsPath)!;
            Directory.CreateDirectory(directory);
            var bounds = new WindowBounds
            {
                Left = window.WindowState == WindowState.Normal ? window.Left : window.RestoreBounds.Left,
                Top = window.WindowState == WindowState.Normal ? window.Top : window.RestoreBounds.Top,
                Width = window.WindowState == WindowState.Normal ? window.Width : window.RestoreBounds.Width,
                Height = window.WindowState == WindowState.Normal ? window.Height : window.RestoreBounds.Height,
                Topmost = window.Topmost
            };
            var temp = BoundsPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(bounds));
            File.Move(temp, BoundsPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void OnWindowBoundsChanged(object? sender, EventArgs e)
    {
        if (sender is Window window && window.WindowState != WindowState.Minimized) SaveBounds(window);
    }
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (sender is Window window && window.WindowState == WindowState.Normal) SaveBounds(window);
    }

    private sealed class WindowBounds { public double Left { get; set; } = 80; public double Top { get; set; } = 80; public double Width { get; set; } = 1440; public double Height { get; set; } = 900; public bool Topmost { get; set; } }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X; public int Y; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
}
