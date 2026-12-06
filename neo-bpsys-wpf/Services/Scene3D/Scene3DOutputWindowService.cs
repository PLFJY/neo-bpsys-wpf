using System.Windows;
using neo_bpsys_wpf.Views.Windows;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 3D 场景输出窗口宿主服务。
/// 懒创建并管理一个无边框、独立的输出窗口：不随工作台页面切换创建 / 销毁，
/// 也不进入前台窗口列表，仅由 3D 场景工作台的开关按钮控制显示。
/// </summary>
public sealed class Scene3DOutputWindowService
{
    private readonly Scene3DCameraService _camera;
    private readonly Scene3DContentService _content;
    private readonly Scene3DCharacterService _characters;
    private readonly Scene3DLightingService _lighting;
    private readonly Scene3DSkyService _sky;

    private Scene3DOutputWindow? _window;
    private double _pendingWidth;
    private double _pendingHeight;

    /// <summary>创建输出窗口宿主服务。</summary>
    /// <param name="camera">共享 3D 相机状态总线。</param>
    /// <param name="content">共享场景内容服务。</param>
    /// <param name="characters">共享角色阵容服务。</param>
    /// <param name="lighting">共享灯光设置服务。</param>
    /// <param name="sky">共享天空贴图设置服务。</param>
    public Scene3DOutputWindowService(
        Scene3DCameraService camera,
        Scene3DContentService content,
        Scene3DCharacterService characters,
        Scene3DLightingService lighting,
        Scene3DSkyService sky)
    {
        _camera = camera;
        _content = content;
        _characters = characters;
        _lighting = lighting;
        _sky = sky;
    }

    /// <summary>输出窗口当前是否可见。</summary>
    public bool IsOpen => _window?.IsVisible == true;

    /// <summary>输出窗口当前宽度（窗口未创建时返回最近一次设定值）。</summary>
    public double WindowWidth => _window?.Width ?? (_pendingWidth > 0 ? _pendingWidth : 960);

    /// <summary>输出窗口当前高度（窗口未创建时返回最近一次设定值）。</summary>
    public double WindowHeight => _window?.Height ?? (_pendingHeight > 0 ? _pendingHeight : 540);

    /// <summary>
    /// 实时设置输出窗口尺寸，宽高可自由取值（不锁比例），用于无极调节大小与画面比例。
    /// 窗口尚未创建时先记录，创建后自动应用。
    /// </summary>
    public void SetSize(double width, double height)
    {
        if (width > 0) _pendingWidth = width;
        if (height > 0) _pendingHeight = height;
        if (_window == null) return;
        if (_pendingWidth > 0) _window.Width = _pendingWidth;
        if (_pendingHeight > 0) _window.Height = _pendingHeight;
    }

    /// <summary>切换输出窗口显示 / 隐藏。</summary>
    public void Toggle()
    {
        if (IsOpen) Hide();
        else Show();
    }

    /// <summary>显示并激活输出窗口；首次调用时创建窗口。</summary>
    public void Show()
    {
        if (_window == null)
        {
            // 窗口只创建一次：关闭时由 FrontedWindowBase 隐藏而不是销毁，状态得以保留。
            _window = new Scene3DOutputWindow(_camera, _content, _characters, _lighting, _sky);
            if (_pendingWidth > 0) _window.Width = _pendingWidth;
            if (_pendingHeight > 0) _window.Height = _pendingHeight;
        }

        _window.Show();
        _window.Activate();
    }

    /// <summary>隐藏输出窗口（保留窗口实例与渲染状态）。</summary>
    public void Hide() => _window?.Hide();
}
