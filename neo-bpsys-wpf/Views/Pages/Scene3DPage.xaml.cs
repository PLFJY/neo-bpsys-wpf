﻿﻿﻿using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Microsoft.Win32;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;
using neo_bpsys_wpf.ViewModels.Pages;
using SysMessageBox = System.Windows.MessageBox;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Views.Pages;

/// <summary>
/// 3D 场景展示页面。
/// 原生 WPF 3D 视口 + 角色模型库 + TransformGroup 平移/旋转/缩放 + BP 联动动效出场。
/// </summary>
[BackendPageInfo("scene-3d", "3D 场景", SymbolRegular.Globe24, BackendPageCategory.External)]
public partial class Scene3DPage : Page
{
    private Scene3DPageViewModel? _vm;

    // 宿主页面高度锁定：ModernFrame 可能以无限高度测量页面，导致星号行被内容撑高。
    private ModernFrame? _pageHost;

    // 鼠标拖动：左键第一人称视角转动（机位固定），右键/中键平移取景，滚轮推拉。
    private bool _isLooking;
    private bool _isPanning;
    private Point _lastMouse;
    private double _cameraYaw;
    private double _cameraPitch = -15;
    private double _cameraDistance = 10;
    private Point3D _cameraTarget = new(0, 1.0, 0);
    private bool _isSceneVisible = true;

    // 角色阵容：5 个槽位可视对象（共享服务驱动，工作台与输出窗口同步）
    private Scene3DCharacterService? _characters;
    private readonly Dictionary<Scene3DCharacterSlot, (Model3DGroup Group, Transform3DGroup Transform)> _slotVisuals = new();

    // WASD 自由机位：视口聚焦或悬停时，WASD 平移 / QE 升降 / Shift 加速
    private readonly HashSet<Key> _pressedKeys = new();
    private readonly Stopwatch _wasdClock = new();
    private DispatcherTimer? _wasdTimer;
    private Window? _hostWindow;

    // 出场动画由 CharacterEntranceAnimator 统一实现（碎片组合），槽位加载与手动重播都会触发。

    public Scene3DPage()
    {
        InitializeComponent();
        Loaded += Scene3DPage_Loaded;
        Unloaded += Scene3DPage_Unloaded;
    }

    private void Scene3DPage_Loaded(object sender, RoutedEventArgs e)
    {
        _vm = DataContext as Scene3DPageViewModel;
        if (_vm != null)
        {
            // 直接订阅共享相机总线，不依赖 ViewModel 转发：
            // 页面复用时 ViewModel 可能已被释放，转发链断开就会导致镜头能激活但画面不动。
            if (_vm.Camera != null)
            {
                _vm.Camera.CameraStateChanged -= OnCameraStateChanged;
                _vm.Camera.CameraStateChanged += OnCameraStateChanged;
                _vm.Camera.ShotSwitched -= OnShotSwitched;
                _vm.Camera.ShotSwitched += OnShotSwitched;
            }
            _vm.CharacterEnterAnimationRequested += OnCharacterEnterAnimationRequested;
            if (_vm.SceneContent != null)
            {
                _vm.SceneContent.SceneChanged -= OnSceneContentChanged;
                _vm.SceneContent.SceneChanged += OnSceneContentChanged;
            }
            if (_vm.Lighting != null)
            {
                _vm.Lighting.Changed -= OnLightingChanged;
                _vm.Lighting.Changed += OnLightingChanged;
            }
            if (_vm.Sky != null)
            {
                _vm.Sky.Changed -= OnSkyChanged;
                _vm.Sky.Changed += OnSkyChanged;
            }
            RenderSky();

            _characters = _vm.CharacterService;
            if (_characters != null)
            {
                _characters.SlotModelChanged -= OnSlotModelChanged;
                _characters.SlotModelChanged += OnSlotModelChanged;
                _characters.SlotTransformsChanged -= OnSlotTransformsChanged;
                _characters.SlotTransformsChanged += OnSlotTransformsChanged;
            }

            // 初始构建一次角色阵容
            RenderCharacterSlots();
        }

        SceneViewport.MouseLeftButtonDown += Viewport_MouseLeftButtonDown;
        SceneViewport.MouseLeftButtonUp += Viewport_MouseLeftButtonUp;
        SceneViewport.MouseMove += Viewport_MouseMove;
        SceneViewport.MouseWheel += Viewport_MouseWheel;
        SceneViewport.MouseRightButtonDown += Viewport_MouseRightButtonDown;
        SceneViewport.MouseRightButtonUp += Viewport_MouseRightButtonUp;
        SceneViewport.MouseDown -= Viewport_MouseDown;
        SceneViewport.MouseDown += Viewport_MouseDown;
        SceneViewport.MouseUp -= Viewport_MouseUp;
        SceneViewport.MouseUp += Viewport_MouseUp;
        SceneViewport.LostMouseCapture -= Viewport_LostMouseCapture;
        SceneViewport.LostMouseCapture += Viewport_LostMouseCapture;

        // Viewport3D 不一定能取得键盘焦点，因此在宿主窗口接收按键；
        // 仍只在视口聚焦或悬停且非文本输入时接管。
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow != null)
        {
            _hostWindow.PreviewKeyDown -= OnViewportKeyDown;
            _hostWindow.PreviewKeyDown += OnViewportKeyDown;
            _hostWindow.PreviewKeyUp -= OnViewportKeyUp;
            _hostWindow.PreviewKeyUp += OnViewportKeyUp;
        }
        LostKeyboardFocus -= Page_LostKeyboardFocus;
        LostKeyboardFocus += Page_LostKeyboardFocus;

        _wasdTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _wasdTimer.Tick -= OnWasdTick;
        _wasdTimer.Tick += OnWasdTick;
        _wasdClock.Restart();
        _wasdTimer.Start();

        Keyboard.Focus(SceneViewport);
        _vm?.RefreshOutputWindowState();

        InitializeScene();
        if (!TryRestoreCameraState())
        {
            ApplyDefaultCameraFraming();
            ApplyCamera();
        }
        HookPageHost();
    }

    // ========= 页面高度 =========

    /// <summary>
    /// 把页面高度锁定为宿主可视高度。
    /// 宿主以无限高度测量时，右侧面板会撑高页面并把 3D 视口挤出屏幕，
    /// 锁定后视口、时间轴稳定分配空间，右侧面板在自身 ScrollViewer 内滚动。
    /// </summary>
    private void HookPageHost()
    {
        var host = FindVisualAncestor<ModernFrame>(this);
        if (host == null) return;

        if (_pageHost != null && !ReferenceEquals(_pageHost, host))
            _pageHost.SizeChanged -= OnPageHostSizeChanged;

        _pageHost = host;
        _pageHost.SizeChanged -= OnPageHostSizeChanged;
        _pageHost.SizeChanged += OnPageHostSizeChanged;
        UpdatePageHeight();
    }

    private void OnPageHostSizeChanged(object sender, SizeChangedEventArgs e) => UpdatePageHeight();

    private void UpdatePageHeight()
    {
        if (_pageHost == null) return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_pageHost == null) return;

            var scrollHost = _pageHost.ContentScrollHost;
            var height = scrollHost is { IsVisible: true } && scrollHost.ViewportHeight > 0
                ? scrollHost.ViewportHeight
                : _pageHost.ActualHeight;

            if (height > 0) RootLayout.Height = height;
        }), DispatcherPriority.Loaded);
    }

    private static T? FindVisualAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var current = VisualTreeHelper.GetParent(start);
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    // ========= 场景 =========

    /// <summary>从共享快照初始化当前场景与灯光。</summary>
    private void InitializeScene()
    {
        RenderCurrentScene();
    }

    /// <summary>
    /// 首次进入页面（相机尚未被用户设置过）时使用设定的初始机位：
    /// 位置 (-7.47238628, 3.86202231, -8.41196873)，
    /// 朝向 (0.999601442, -0.025810406, -0.011435912)，FOV 45。
    /// </summary>
    private void ApplyDefaultCameraFraming()
    {
        var direction = new Vector3D(0.999601442, -0.025810406, -0.011435912);
        direction.Normalize();
        var position = new Point3D(-7.47238628, 3.86202231, -8.41196873);
        const double distance = 18.8;

        // 相机系统以「注视点 + 距离 + 俯仰/偏航」表示，按给定位置与朝向反解出对应参数。
        _cameraTarget = position + direction * distance;
        _cameraDistance = distance;
        _cameraPitch = Math.Asin(-direction.Y) * 180.0 / Math.PI;
        _cameraYaw = Math.Atan2(-direction.X, -direction.Z) * 180.0 / Math.PI;
    }

    /// <summary>
    /// 恢复共享相机服务里上一次的机位：切换页面再回来、或重新创建页面时不再跳回初始位置。
    /// </summary>
    /// <returns>成功恢复时返回 <c>true</c>。</returns>
    private bool TryRestoreCameraState()
    {
        var camera = _vm?.Camera;
        if (camera?.HasExplicitCameraState != true) return false;

        OnCameraStateChanged(null, camera.GetCurrentState());
        return true;
    }

    /// <summary>按共享快照重建灯光和场景模型，不修改相机与角色。</summary>
    private void RenderCurrentScene()
    {
        RenderLighting();

        var scene = _vm?.SceneContent?.CurrentScene;
        SceneModelGroup.Children.Clear();
        if (_isSceneVisible && scene is { Parts.Count: > 0 })
        {
            foreach (var part in scene.Parts)
                SceneModelGroup.Children.Add(SceneStageBuilder.CreateSceneModel(part));

            GroundModel.Material = null;
            GroundModel.BackMaterial = null;
            return;
        }

        GroundModel.Material = SceneStageBuilder.CreateFloorMaterial();
        GroundModel.BackMaterial = SceneStageBuilder.CreateFloorMaterial();
    }

    private void OnSceneContentChanged(object? sender, EventArgs e) => RenderCurrentScene();

    private void OnLightingChanged(object? sender, EventArgs e) => RenderLighting();

    private void OnSkyChanged(object? sender, EventArgs e) => RenderSky();

    /// <summary>按共享天空设置重建 2D 背景；未设置或图片不可用时隐藏，露出原底色。</summary>
    private void RenderSky()
    {
        var brush = SceneStageBuilder.CreateSkyBrush(_vm?.Sky?.ImagePath);
        SkyBackground.Background = brush;
        SkyBackground.Visibility = brush == null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>只重建灯光组，避免调节灯光时重复构建场景模型。</summary>
    private void RenderLighting()
    {
        var scene = _vm?.SceneContent?.CurrentScene;
        var lighting = _vm?.Lighting?.Settings;
        SceneLightingGroup.Children.Clear();
        foreach (var light in SceneStageBuilder.CreateLighting(scene?.ModelLights, lighting).Children)
            SceneLightingGroup.Children.Add(light);
    }

    /// <summary>显示/隐藏场景模型，灯光始终跟随当前快照。</summary>
    private void ToggleScene_Checked(object sender, RoutedEventArgs e)
    {
        _isSceneVisible = true;
        RenderCurrentScene();
    }

    private void ToggleScene_Unchecked(object sender, RoutedEventArgs e)
    {
        _isSceneVisible = false;
        RenderCurrentScene();
    }

    private void Scene3DPage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_vm != null)
        {
            if (_vm.Camera != null)
            {
                _vm.Camera.CameraStateChanged -= OnCameraStateChanged;
                _vm.Camera.ShotSwitched -= OnShotSwitched;
            }
            _vm.CharacterEnterAnimationRequested -= OnCharacterEnterAnimationRequested;
            if (_vm.SceneContent != null) _vm.SceneContent.SceneChanged -= OnSceneContentChanged;
            if (_vm.Lighting != null) _vm.Lighting.Changed -= OnLightingChanged;
            if (_vm.Sky != null) _vm.Sky.Changed -= OnSkyChanged;
            // 延迟释放：BP 选角等操作可能只是临时卸载本页再返回。
            // 页面复用时若 ViewModel 已被释放，相机 CameraStateChanged 的转发链会永久断开，
            // 表现为镜头能激活但画面不动。只有过了一小段时间仍未重新加载才释放。
            var vm = _vm;
            var disposeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            disposeTimer.Tick += (_, _) =>
            {
                disposeTimer.Stop();
                if (!IsLoaded) vm.Dispose();
            };
            disposeTimer.Start();
        }
        if (_characters != null)
        {
            _characters.SlotModelChanged -= OnSlotModelChanged;
            _characters.SlotTransformsChanged -= OnSlotTransformsChanged;
            _characters = null;
        }
        CharacterSlotsGroup.Children.Clear();
        _slotVisuals.Clear();
        if (_hostWindow != null)
        {
            _hostWindow.PreviewKeyDown -= OnViewportKeyDown;
            _hostWindow.PreviewKeyUp -= OnViewportKeyUp;
            _hostWindow = null;
        }
        if (_pageHost != null)
        {
            _pageHost.SizeChanged -= OnPageHostSizeChanged;
            _pageHost = null;
        }
        _wasdTimer?.Stop();
        _pressedKeys.Clear();
    }

    // ========= 相机回调 =========

    private static int _cameraStateCount;

    /// <summary>镜头切换过渡：快速淡出，机位切换后淡入，避免硬切。</summary>
    private void OnShotSwitched(object? sender, EventArgs e)
    {
        SceneViewport.BeginAnimation(OpacityProperty, null);
        var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(90))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn
            }
        };
        fadeOut.Completed += (_, _) =>
        {
            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            };
            SceneViewport.BeginAnimation(OpacityProperty, fadeIn);
        };
        SceneViewport.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnCameraStateChanged(object? sender, CameraState state)
    {
        if ((_cameraStateCount++ % 30) == 0)
            Scene3DCameraService.Trace($"preview pos={state.Position.X:F2},{state.Position.Y:F2},{state.Position.Z:F2}");
        SceneCamera.Position = state.Position;        SceneCamera.LookDirection = state.LookDirection;
        SceneCamera.UpDirection = state.UpDirection;
        SceneCamera.FieldOfView = state.FieldOfView;
        UpdateInternalCameraStateFromCamera();
    }

    // ========= 角色阵容渲染 =========

    private void OnSlotModelChanged(object? sender, Scene3DCharacterSlot slot)
    {
        RenderCharacterSlot(slot);
        // BP 选角 / 手动导入新模型后自动播放碎片组合入场动画。
        if (_slotVisuals.TryGetValue(slot, out var visual))
            CharacterEntranceAnimator.Start(visual.Group);
    }

    private void OnSlotTransformsChanged(object? sender, EventArgs e) => UpdateCharacterTransforms();

    /// <summary>按共享服务重建全部槽位可视对象。</summary>
    private void RenderCharacterSlots()
    {
        CharacterSlotsGroup.Children.Clear();
        _slotVisuals.Clear();
        if (_characters == null) return;

        foreach (var state in _characters.Slots)
            RenderCharacterSlot(state.Slot);
    }

    /// <summary>重建单个槽位；未放置角色时移除其可视对象。</summary>
    private void RenderCharacterSlot(Scene3DCharacterSlot slot)
    {
        if (_characters == null) return;

        if (_slotVisuals.Remove(slot, out var existing))
            CharacterSlotsGroup.Children.Remove(existing.Group);

        var state = _characters.GetSlot(slot);
        if (!state.IsLoaded) return;

        var group = SceneCharacterVisualBuilder.CreateSlotVisual(state, out var transform);
        _slotVisuals[slot] = (group, transform);
        CharacterSlotsGroup.Children.Add(group);
    }

    /// <summary>只更新变换，避免动画期间反复重建模型。</summary>
    private void UpdateCharacterTransforms()
    {
        if (_characters == null) return;

        foreach (var (slot, visual) in _slotVisuals)
            SceneCharacterVisualBuilder.ApplyTransform(visual.Transform, _characters.GetSlot(slot));
    }

    // ========= 出场动画 =========

    private void OnCharacterEnterAnimationRequested(object? sender, EventArgs e)
    {
        StartEnterAnimation();
    }

    private void StartEnterAnimation()
    {
        if (_vm == null) return;
        var slot = _vm.SelectedSlot;
        if (slot == null || !slot.IsLoaded) return;
        if (!_slotVisuals.TryGetValue(slot.Slot, out var visual)) return;

        CharacterEntranceAnimator.Start(visual.Group, () =>
        {
            if (_vm != null) _vm.IsCharacterEntering = false;
        });
    }

    // ========= 鼠标交互 =========

    /// <summary>左键拖动：第一人称视角转动，机位固定，只改变朝向。</summary>
    private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        TakeManualControl();
        Keyboard.Focus(SceneViewport);
        _isLooking = true;
        _lastMouse = e.GetPosition(SceneViewport);
        SceneViewport.CaptureMouse();
    }

    private void Viewport_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;

        TakeManualControl();
        Keyboard.Focus(SceneViewport);
        _isPanning = true;
        _lastMouse = e.GetPosition(SceneViewport);
        SceneViewport.Cursor = Cursors.SizeAll;
        SceneViewport.CaptureMouse();
        e.Handled = true;
    }

    private void Viewport_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        TakeManualControl();
        Keyboard.Focus(SceneViewport);
        _isPanning = true;
        _lastMouse = e.GetPosition(SceneViewport);
        SceneViewport.Cursor = Cursors.SizeAll;
        SceneViewport.CaptureMouse();
    }

    private void Viewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ReleaseViewportGesture();

    private void Viewport_MouseRightButtonUp(object sender, MouseButtonEventArgs e) => ReleaseViewportGesture();

    private void Viewport_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle) ReleaseViewportGesture();
    }

    private void Viewport_LostMouseCapture(object sender, MouseEventArgs e) => EndViewportGesture();

    private void ReleaseViewportGesture()
    {
        if (Mouse.Captured == SceneViewport) SceneViewport.ReleaseMouseCapture();
        EndViewportGesture();
    }

    /// <summary>结束当前鼠标拖动并恢复光标。</summary>
    private void EndViewportGesture()
    {
        _isLooking = false;
        _isPanning = false;
        SceneViewport.Cursor = null;
    }

    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(SceneViewport);
        var delta = pos - _lastMouse;
        _lastMouse = pos;

        if (_isLooking)
        {
            LookAround(delta);
        }
        else if (_isPanning)
        {
            var look = SceneCamera.LookDirection;
            look.Normalize();
            var right = Vector3D.CrossProduct(SceneCamera.UpDirection, look);
            if (right.LengthSquared < 1e-8) right = new Vector3D(1, 0, 0);
            else right.Normalize();
            var up = Vector3D.CrossProduct(look, right);
            up.Normalize();

            var scale = Math.Max(_cameraDistance, 2) * 0.0015;
            _cameraTarget += (-right * delta.X + up * delta.Y) * scale;
            ApplyCamera();
        }
    }

    /// <summary>按鼠标位移转动视角：机位不变，只更新朝向与注视点。</summary>
    private void LookAround(Vector delta)
    {
        _cameraYaw += delta.X * 0.25;
        _cameraPitch = Math.Clamp(_cameraPitch - delta.Y * 0.25, -85, 85);
        _cameraTarget = SceneCamera.Position + GetLookDirection() * _cameraDistance;
        ApplyCamera();
    }

    /// <summary>按当前偏航/俯仰角计算朝向单位向量。</summary>
    private Vector3D GetLookDirection()
    {
        var yawRad = _cameraYaw * Math.PI / 180.0;
        var pitchRad = _cameraPitch * Math.PI / 180.0;
        return new Vector3D(
            -Math.Cos(pitchRad) * Math.Sin(yawRad),
            -Math.Sin(pitchRad),
            -Math.Cos(pitchRad) * Math.Cos(yawRad));
    }

    private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        TakeManualControl();
        var factor = e.Delta > 0 ? 0.9 : 1.1;
        _cameraDistance = Math.Clamp(_cameraDistance * factor, 2, 90);
        ApplyCamera();
        e.Handled = true;
    }

    /// <summary>用户手动接管相机（鼠标 / 键盘）时暂停路径播放，避免后台循环继续驱动。</summary>
    private void TakeManualControl()
    {
        if (_vm?.IsPlaying == true) _vm.PlaybackService?.Pause();
    }

    // ========= 相机 =========

    private void ApplyCamera()
    {
        var yawRad = _cameraYaw * Math.PI / 180.0;
        var pitchRad = _cameraPitch * Math.PI / 180.0;
        var x = _cameraDistance * Math.Cos(pitchRad) * Math.Sin(yawRad) + _cameraTarget.X;
        var y = _cameraDistance * Math.Sin(pitchRad) + _cameraTarget.Y;
        var z = _cameraDistance * Math.Cos(pitchRad) * Math.Cos(yawRad) + _cameraTarget.Z;
        SceneCamera.Position = new Point3D(x, y, z);
        SceneCamera.LookDirection = new Vector3D(
            _cameraTarget.X - x, _cameraTarget.Y - y, _cameraTarget.Z - z);
        SceneCamera.UpDirection = new Vector3D(0, 1, 0);

        // 推送到共享相机服务：前台输出窗口与状态文本实时同步
        _vm?.Camera?.SetFreeCamera(new CameraState
        {
            Position = SceneCamera.Position,
            LookDirection = SceneCamera.LookDirection,
            UpDirection = SceneCamera.UpDirection,
            FieldOfView = SceneCamera.FieldOfView
        });
    }

    private void UpdateInternalCameraStateFromCamera()
    {
        var look = SceneCamera.LookDirection;
        if (look.LengthSquared < 1e-8) look = new Vector3D(0, 0, 1);
        else look.Normalize();
        _cameraDistance = Math.Max(_cameraDistance, 2);
        _cameraTarget = SceneCamera.Position + look * _cameraDistance;

        // Orbit 位置始终由当前朝向反推，数值机位和路径 Seek 后也能无缝手动接管。
        _cameraYaw = Math.Atan2(-look.X, -look.Z) * 180.0 / Math.PI;
        _cameraPitch = Math.Asin(Math.Clamp(-look.Y, -1, 1)) * 180.0 / Math.PI;
    }

    // ========= WASD 自由机位 =========

    private void OnViewportKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab) return;
        if (!IsViewportInputEnabled())
        {
            _pressedKeys.Remove(key);
            return;
        }

        if (key is Key.LeftShift or Key.RightShift)
        {
            _pressedKeys.Add(key);
            return;
        }
        if (key is not (Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E)) return;

        _pressedKeys.Add(key);
        TakeManualControl();
        e.Handled = true;
    }

    private void OnViewportKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        _pressedKeys.Remove(key);
    }

    private void Page_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => _pressedKeys.Clear();

    private bool IsViewportInputEnabled()
    {
        if (!SceneViewport.IsKeyboardFocusWithin && !SceneViewport.IsMouseOver) return false;

        // 输入框、密码框和下拉框始终优先接收键盘。
        DependencyObject? element = Keyboard.FocusedElement as DependencyObject;
        while (element != null)
        {
            if (element is TextBoxBase or System.Windows.Controls.PasswordBox or ComboBox) return false;
            var logicalParent = LogicalTreeHelper.GetParent(element);
            element = logicalParent ?? (element is Visual or Visual3D ? VisualTreeHelper.GetParent(element) : null);
        }
        return true;
    }

    private void OnWasdTick(object? sender, EventArgs e)
    {
        var elapsedSeconds = Math.Min(_wasdClock.Elapsed.TotalSeconds, 0.25);
        _wasdClock.Restart();
        if (_vm == null || _pressedKeys.Count == 0) return;
        if (!IsViewportInputEnabled())
        {
            _pressedKeys.Clear();
            return;
        }

        var speed = _vm.MovementSpeed * elapsedSeconds;
        if (_pressedKeys.Contains(Key.LeftShift) || _pressedKeys.Contains(Key.RightShift)) speed *= 3;

        var look = SceneCamera.LookDirection;
        var up = SceneCamera.UpDirection;

        // 右方向 = look × up（右手系），确保 D 向屏幕右、A 向屏幕左
        var right = Vector3D.CrossProduct(look, up);
        if (right.LengthSquared < 1e-8) right = new Vector3D(1, 0, 0);
        else right.Normalize();

        // 前进方向取 XZ 平面投影，避免抬头 / 俯视时 W 键带高度
        var forward = new Vector3D(look.X, 0, look.Z);
        if (forward.LengthSquared < 1e-8) forward = new Vector3D(0, 0, 1);
        else forward.Normalize();

        Vector3D move = new();
        if (_pressedKeys.Contains(Key.W)) move += forward;
        if (_pressedKeys.Contains(Key.S)) move -= forward;
        if (_pressedKeys.Contains(Key.D)) move += right;
        if (_pressedKeys.Contains(Key.A)) move -= right;
        if (_pressedKeys.Contains(Key.E)) move.Y += 1;
        if (_pressedKeys.Contains(Key.Q)) move.Y -= 1;

        if (move.LengthSquared < 1e-10) return;
        move.Normalize();
        _cameraTarget += move * speed;
        ApplyCamera();
    }

    // ========= 按钮点击 =========

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) { _vm?.TogglePlayback(); }
    private void StopButton_Click(object sender, RoutedEventArgs e) { _vm?.StopPlayback(); }

    // 相机与输出窗口
    private void ToggleOutputWindow_Click(object sender, RoutedEventArgs e) { _vm?.ToggleOutputWindow(); }
    private void ApplyCameraEdit_Click(object sender, RoutedEventArgs e) { _vm?.ApplyCameraEdit(); }
    private void CaptureShot_Click(object sender, RoutedEventArgs e) => _vm?.CaptureCameraShot();
    private void ActivateShot_Click(object sender, RoutedEventArgs e) => _vm?.ActivateSelectedCameraShot();
    private void StopShot_Click(object sender, RoutedEventArgs e) => _vm?.StopCameraShot();
    private void DeleteShot_Click(object sender, RoutedEventArgs e) => _vm?.DeleteSelectedCameraShot();
    private void SaveShot_Click(object sender, RoutedEventArgs e) => _vm?.SaveSelectedCameraShot();
    private void AddShotEffect_Click(object sender, RoutedEventArgs e) => _vm?.AddShotEffect();
    private void RemoveShotEffect_Click(object sender, RoutedEventArgs e) => _vm?.RemoveSelectedShotEffect();
    private void UpdateShotStart_Click(object sender, RoutedEventArgs e) => _vm?.UpdateSelectedShotStart();
    private void AddShotKeyframe_Click(object sender, RoutedEventArgs e) => _vm?.AddShotKeyframe();
    private void RemoveShotKeyframe_Click(object sender, RoutedEventArgs e) => _vm?.RemoveSelectedShotKeyframe();
    private void ResetLighting_Click(object sender, RoutedEventArgs e) => _vm?.ResetLighting();

    // ========= 天空贴图 =========

    private void PickSkyImage_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.Sky == null) return;

        var dlg = new OpenFileDialog
        {
            Filter = "图片 (*.png;*.jpg;*.jpeg;*.bmp;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件 (*.*)|*.*",
            Title = "选择天空贴图"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            _vm.Sky.SetImage(dlg.FileName);
        }
        catch (Exception ex)
        {
            SysMessageBox.Show($"天空贴图设置失败：{ex.Message}", "错误",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void ClearSkyImage_Click(object sender, RoutedEventArgs e) => _vm?.Sky?.Clear();

    private void EnterAnimationButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.TriggerEnterAnimation();
    }

    private void ResetTransformButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.ResetCharacterTransform();
    }

    // ========= 文件导入 =========

    private async void ImportModelPackageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null || _vm.IsImportingModelPackage) return;
        var dialog = new OpenFileDialog
        {
            Filter = "3D 模型安装包 (*.pvg3d;*.zip)|*.pvg3d;*.zip|所有文件 (*.*)|*.*",
            Title = "导入 3D 模型安装包"
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            await _vm.ImportModelPackageAsync(dialog.FileName);
            SysMessageBox.Show(
                _vm.IsScene3DEnabled ? "模型安装包导入完成。" : "模型安装包导入完成，请启用 3D 场景功能。",
                "3D 场景",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            SysMessageBox.Show($"模型安装包导入失败：{ex.Message}", "3D 场景",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void ImportSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SceneContent == null) return;

        var dlg = new OpenFileDialog
        {
            Filter = "场景模型 (*.wpfmesh;*.obj;*.gltf)|*.wpfmesh;*.obj;*.gltf|WPF 网格 (*.wpfmesh)|*.wpfmesh|Wavefront OBJ (*.obj)|*.obj|GLTF 2.0 (*.gltf)|*.gltf|所有文件 (*.*)|*.*",
            Title = "替换场景模型"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;

            // 先加载并统计三角面，再询问是否简化，避免对大文件重复解析。
            var (parts, lights) = _vm.SceneContent.Load(dlg.FileName);
            var triangles = parts.Sum(p => p.Geometry.TriangleIndices.Count) / 3;
            var vertices = parts.Sum(p => p.Geometry.Positions.Count);
            Mouse.OverrideCursor = null;

            var simplify = false;
            if (triangles > 0)
            {
                var message =
                    $"该模型包含 {triangles:N0} 个三角面 / {vertices:N0} 个顶点，共 {parts.Count} 个材质部件。\n\n" +
                    "是否简化模型以优化 3D 渲染性能？\n" +
                    "简化会在保留主要外观与贴图的前提下降低三角面数量（目标约 20 万面）。";
                simplify = SysMessageBox.Show(message, "导入场景模型",
                    System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question, System.Windows.MessageBoxResult.Yes) == System.Windows.MessageBoxResult.Yes;
            }

            Mouse.OverrideCursor = Cursors.Wait;
            IReadOnlyList<Scene3DPart> finalParts = simplify
                ? MeshDecimator.SimplifyScene(parts, MeshDecimator.DefaultTargetTriangleBudget)
                : parts;
            _vm.SceneContent.Apply(finalParts, lights);
            // 场景模型替换后强制进入人物校准：放入 4 名幸运儿 + 厂长，等待手动调整。
            _vm.BeginCharacterCalibration();
        }
        catch (Exception ex)
        {
            SysMessageBox.Show($"场景模型加载失败：{ex.Message}", "导入错误",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void RestoreDefaultSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SceneContent == null) return;

        try
        {
            _vm.SceneContent.RestoreDefault();
            // 场景模型替换后强制进入人物校准：放入 4 名幸运儿 + 厂长，等待手动调整。
            _vm.BeginCharacterCalibration();
        }
        catch (Exception ex)
        {
            SysMessageBox.Show($"默认场景恢复失败：{ex.Message}", "场景错误",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void ImportObjButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (_vm.SelectedSlot == null)
        {
            SysMessageBox.Show("请先在角色阵容中选择一个槽位。", "导入角色模型",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Filter = "3D 模型 (*.gltf;*.obj)|*.gltf;*.obj|GLTF 2.0 (*.gltf)|*.gltf|Wavefront OBJ (*.obj)|*.obj|所有文件 (*.*)|*.*",
            Title = "导入 3D 角色模型"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            IReadOnlyList<Scene3DCharacterPart> parts = ext switch
            {
                ".gltf" => GltfParser.Load(dlg.FileName)
                    .Select(result => new Scene3DCharacterPart(result.Geometry, result.Material))
                    .ToList(),
                ".obj" => [new Scene3DCharacterPart(ObjParser.Load(dlg.FileName), null)],
                _ => throw new NotSupportedException($"不支持的模型格式：{ext}")
            };

            _vm.ImportIntoSelectedSlot(parts, Path.GetFileName(dlg.FileName), dlg.FileName);
            // 入场动画由 SlotModelChanged 统一触发，无需在此重复调用。
        }
        catch (Exception ex)
        {
            SysMessageBox.Show($"模型加载失败：{ex.Message}", "导入错误",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void ClearCharacterSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CharacterSlotViewModel slot })
            slot.Clear();
    }

    // ========= 人物校准 =========

    private void RecalibrateCharactersButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.RecalibrateCharacters();
    }

    private void FinishCalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.FinishCharacterCalibration();
    }
}

