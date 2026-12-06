using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;

namespace neo_bpsys_wpf.Views.Windows;

/// <summary>
/// 3D 场景输出窗口。
/// 无边框、独立于工作台页面的输出窗口，供 OBS / vMix 窗口捕获；
/// 相机状态由 <see cref="Scene3DCameraService"/> 从工作台同步而来。
/// 由 <see cref="Scene3DOutputWindowService"/> 管理显示，不进入前台窗口列表。
/// </summary>
public partial class Scene3DOutputWindow : Window
{
    private readonly Scene3DCameraService _camera;
    private readonly Scene3DContentService _sceneContent;
    private readonly Scene3DCharacterService _characters;
    private readonly Scene3DLightingService _lighting;
    private readonly Scene3DSkyService _sky;
    private readonly Model3DGroup _lightingModels = new();
    private readonly Model3DGroup _sceneModels = new();
    private readonly Model3DGroup _characterModels = new();
    private readonly Dictionary<Scene3DCharacterSlot, (Model3DGroup Group, Transform3DGroup Transform)> _slotVisuals = new();
    private readonly GeometryModel3D _groundModel = CreateGroundModel();
    private bool _subscribed;

    /// <summary>初始化前台输出窗口。</summary>
    /// <param name="camera">共享 3D 相机状态总线。</param>
    /// <param name="sceneContent">共享场景内容服务。</param>
    /// <param name="characters">共享角色阵容服务。</param>
    /// <param name="lighting">共享灯光设置服务。</param>
    /// <param name="sky">共享天空贴图设置服务。</param>
    public Scene3DOutputWindow(
        Scene3DCameraService camera,
        Scene3DContentService sceneContent,
        Scene3DCharacterService characters,
        Scene3DLightingService lighting,
        Scene3DSkyService sky)
    {
        _camera = camera;
        _sceneContent = sceneContent;
        _characters = characters;
        _lighting = lighting;
        _sky = sky;
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        BuildScene();
        if (!_subscribed)
        {
            _camera.CameraStateChanged += OnCameraStateChanged;
            _camera.ShotSwitched += OnShotSwitched;
            _sceneContent.SceneChanged += OnSceneContentChanged;
            _characters.SlotModelChanged += OnSlotModelChanged;
            _characters.SlotTransformsChanged += OnSlotTransformsChanged;
            _lighting.Changed += OnLightingChanged;
            _sky.Changed += OnSkyChanged;
            _subscribed = true;
        }
        RenderCharacterSlots();
        RenderSky();
        ApplyCamera(_camera.GetCurrentState());
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_subscribed)
        {
            _camera.CameraStateChanged -= OnCameraStateChanged;
            _camera.ShotSwitched -= OnShotSwitched;
            _sceneContent.SceneChanged -= OnSceneContentChanged;
            _characters.SlotModelChanged -= OnSlotModelChanged;
            _characters.SlotTransformsChanged -= OnSlotTransformsChanged;
            _lighting.Changed -= OnLightingChanged;
            _sky.Changed -= OnSkyChanged;
            _subscribed = false;
        }
    }

    private void OnSkyChanged(object? sender, EventArgs e) => RenderSky();

    /// <summary>按共享设置重建天空背景；未设置或图片不可用时回退为纯色背景。</summary>
    private void RenderSky()
    {
        var brush = SceneStageBuilder.CreateSkyBrush(_sky.ImagePath);
        SkyBackground.Background = brush;
        SkyBackground.Visibility = brush == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCameraStateChanged(object? sender, CameraState state) => ApplyCamera(state);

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

    private void OnSceneContentChanged(object? sender, EventArgs e) => RenderCurrentScene();

    private void OnLightingChanged(object? sender, EventArgs e) => RenderLighting();

    private void RenderLighting()
    {
        var scene = _sceneContent.CurrentScene;
        _lightingModels.Children.Clear();
        foreach (var light in SceneStageBuilder.CreateLighting(scene.ModelLights, _lighting.Settings).Children)
            _lightingModels.Children.Add(light);
    }

    /// <summary>构建独立灯光与可视组，并读取当前共享场景快照。</summary>
    private void BuildScene()
    {
        var group = new Model3DGroup();
        group.Children.Add(_lightingModels);
        group.Children.Add(_groundModel);
        group.Children.Add(_sceneModels);
        group.Children.Add(_characterModels);
        SceneRoot.Content = group;
        RenderCurrentScene();
    }

    private void OnSlotModelChanged(object? sender, Scene3DCharacterSlot slot)
    {
        RenderCharacterSlot(slot);
        // BP 选角 / 手动导入新模型后自动播放碎片组合入场动画。
        if (_slotVisuals.TryGetValue(slot, out var visual))
            CharacterEntranceAnimator.Start(visual.Group);
    }

    private void OnSlotTransformsChanged(object? sender, EventArgs e) => UpdateCharacterTransforms();

    /// <summary>按共享服务重建全部角色槽位。</summary>
    private void RenderCharacterSlots()
    {
        _characterModels.Children.Clear();
        _slotVisuals.Clear();
        foreach (var state in _characters.Slots)
            RenderCharacterSlot(state.Slot);
    }

    private void RenderCharacterSlot(Scene3DCharacterSlot slot)
    {
        if (_slotVisuals.Remove(slot, out var existing))
            _characterModels.Children.Remove(existing.Group);

        var state = _characters.GetSlot(slot);
        if (!state.IsLoaded) return;

        var group = SceneCharacterVisualBuilder.CreateSlotVisual(state, out var transform);
        _slotVisuals[slot] = (group, transform);
        _characterModels.Children.Add(group);
    }

    private void UpdateCharacterTransforms()
    {
        foreach (var (slot, visual) in _slotVisuals)
            SceneCharacterVisualBuilder.ApplyTransform(visual.Transform, _characters.GetSlot(slot));
    }

    private void RenderCurrentScene()
    {
        RenderLighting();

        var scene = _sceneContent.CurrentScene;
        _sceneModels.Children.Clear();
        if (scene.Parts.Count > 0)
        {
            foreach (var part in scene.Parts)
                _sceneModels.Children.Add(SceneStageBuilder.CreateSceneModel(part));

            _groundModel.Material = null;
            _groundModel.BackMaterial = null;
            return;
        }

        _groundModel.Material = SceneStageBuilder.CreateFloorMaterial();
        _groundModel.BackMaterial = SceneStageBuilder.CreateFloorMaterial();
    }

    private static GeometryModel3D CreateGroundModel() => new()
    {
        Geometry = new MeshGeometry3D
        {
            Positions = new Point3DCollection
            {
                new(-20, 0, -20), new(-20, 0, 20), new(20, 0, 20), new(20, 0, -20)
            },
            TriangleIndices = new Int32Collection { 0, 1, 2, 0, 2, 3 }
        },
        Material = SceneStageBuilder.CreateFloorMaterial(),
        BackMaterial = SceneStageBuilder.CreateFloorMaterial()
    };

    private void ApplyCamera(CameraState state)
    {
        SceneCamera.Position = state.Position;
        SceneCamera.LookDirection = state.LookDirection;
        SceneCamera.UpDirection = state.UpDirection;
        SceneCamera.FieldOfView = state.FieldOfView > 0 ? state.FieldOfView : 60;
    }
}
