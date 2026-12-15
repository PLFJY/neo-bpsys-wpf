using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Enums;

namespace neo_bpsys_wpf.Core.Models.Scene3D;

/// <summary>镜头自带的运镜动画类型。</summary>
public enum CameraShotMotion
{
    /// <summary>不运镜，切换到该机位后保持静止。</summary>
    None,
    /// <summary>沿视线方向前后位移（推拉）。</summary>
    Dolly,
    /// <summary>围绕镜头正前方焦点做水平环绕。</summary>
    Orbit,
    /// <summary>放大 / 缩小（改变视场角）。</summary>
    Zoom,
    /// <summary>机位不动，只旋转镜头朝向（由正到斜的摇镜）。</summary>
    Pan,
    /// <summary>沿水平画面右方向横移；负幅度向左。</summary>
    Truck,
    /// <summary>沿世界 Y 轴升降；负幅度向下。</summary>
    Pedestal
}

/// <summary>
/// 单个运镜效果。一个镜头可以叠加多个效果，每个效果有独立的幅度 / 时长 / 缓动 / 循环设置。
/// </summary>
public class CameraShotEffect : System.ComponentModel.INotifyPropertyChanged
{
    private CameraShotMotion _motion = CameraShotMotion.Dolly;
    private int _durationMs = 6000;
    private bool _loop = true;
    private double _amplitude = 1.0;
    private EasingType _easing = EasingType.CubicInOut;

    /// <summary>稳定标识（用于 UI 选中）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>运镜类型。</summary>
    public CameraShotMotion Motion
    {
        get => _motion;
        set { if (_motion == value) return; _motion = value; OnPropertyChanged(); }
    }

    /// <summary>运镜一轮的时长（毫秒）。</summary>
    public int DurationMs
    {
        get => _durationMs;
        set { if (_durationMs == value) return; _durationMs = value; OnPropertyChanged(); }
    }

    /// <summary>是否循环播放（否则播放一次后停在结束姿态）。</summary>
    public bool Loop
    {
        get => _loop;
        set { if (_loop == value) return; _loop = value; OnPropertyChanged(); }
    }

    /// <summary>运镜幅度：位移为米，环绕 / 摇镜为角度，缩放为视场角比例。</summary>
    public double Amplitude
    {
        get => _amplitude;
        set { if (_amplitude.Equals(value)) return; _amplitude = value; OnPropertyChanged(); }
    }

    /// <summary>缓动曲线。</summary>
    public EasingType Easing
    {
        get => _easing;
        set { if (_easing == value) return; _easing = value; OnPropertyChanged(); }
    }

    /// <summary>属性变化通知。</summary>
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    /// <summary>复制一份（用于编辑缓存）。</summary>
    public CameraShotEffect Clone()
    {
        var clone = (CameraShotEffect)MemberwiseClone();
        clone.PropertyChanged = null;
        return clone;
    }

    /// <summary>输出显示名称。</summary>
    public override string ToString() => Motion.ToString();
}

/// <summary>
/// 镜头关键帧：记录某一时刻的机位。相邻关键帧之间按起始帧的时长与缓动插值。
/// </summary>
public class CameraShotKeyframe : System.ComponentModel.INotifyPropertyChanged
{
    private Point3D _position;
    private Vector3D _lookDirection = new(0, 0, 1);
    private Vector3D _upDirection = new(0, 1, 0);
    private double _fieldOfView = 60;
    private int _durationMs = 2000;
    private EasingType _easing = EasingType.CubicInOut;

    /// <summary>稳定标识（用于 UI 选中）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>在列表中的序号（仅界面显示，不持久化）。</summary>
    public int Index { get; set; }

    /// <summary>机位位置。</summary>
    public Point3D Position
    {
        get => _position;
        set
        {
            if (_position.Equals(value)) return;
            _position = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PositionDisplay));
        }
    }

    /// <summary>朝向（已归一化）。</summary>
    public Vector3D LookDirection
    {
        get => _lookDirection;
        set
        {
            if (_lookDirection.Equals(value)) return;
            _lookDirection = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FacingYaw));
            OnPropertyChanged(nameof(FacingPitch));
            OnPropertyChanged(nameof(FacingDisplay));
        }
    }

    /// <summary>界面显示：机位坐标（X / Y / Z），仅供列表选中时展示，不参与持久化。</summary>
    public string PositionDisplay => $"X {Position.X:F2}   Y {Position.Y:F2}   Z {Position.Z:F2}";

    /// <summary>界面显示：摄像机水平朝向角（度），与场景页面 yaw 的定义一致。</summary>
    public double FacingYaw => Math.Atan2(-LookDirection.X, -LookDirection.Z) * 180.0 / Math.PI;

    /// <summary>界面显示：摄像机俯仰角（度），与场景页面 pitch 的定义一致。</summary>
    public double FacingPitch => Math.Asin(Math.Clamp(-LookDirection.Y, -1.0, 1.0)) * 180.0 / Math.PI;

    /// <summary>界面显示：摄像机面朝角度（偏航 / 俯仰）。</summary>
    public string FacingDisplay => $"偏航 {FacingYaw:F1}°   俯仰 {FacingPitch:F1}°";

    /// <summary>上方向。</summary>
    public Vector3D UpDirection
    {
        get => _upDirection;
        set { if (_upDirection.Equals(value)) return; _upDirection = value; OnPropertyChanged(); }
    }

    /// <summary>视场角（度）。</summary>
    public double FieldOfView
    {
        get => _fieldOfView;
        set { if (_fieldOfView.Equals(value)) return; _fieldOfView = value; OnPropertyChanged(); }
    }

    /// <summary>从本帧过渡到下一帧的时长（毫秒）；最后一帧忽略。</summary>
    public int DurationMs
    {
        get => _durationMs;
        set { if (_durationMs == value) return; _durationMs = value; OnPropertyChanged(); }
    }

    /// <summary>从本帧过渡到下一帧的缓动曲线。</summary>
    public EasingType Easing
    {
        get => _easing;
        set { if (_easing == value) return; _easing = value; OnPropertyChanged(); }
    }

    /// <summary>属性变化通知。</summary>
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

    /// <summary>复制一份。</summary>
    public CameraShotKeyframe Clone()
    {
        var clone = (CameraShotKeyframe)MemberwiseClone();
        clone.PropertyChanged = null;
        return clone;
    }

    /// <summary>输出显示名称。</summary>
    public override string ToString() => $"关键帧 {Index + 1}";
}

/// <summary>镜头可选的构图及环绕目标。</summary>
public enum CameraShotTarget
{
    /// <summary>求生者一号槽位。</summary>
    Survivor1,
    /// <summary>求生者二号槽位。</summary>
    Survivor2,
    /// <summary>求生者三号槽位。</summary>
    Survivor3,
    /// <summary>求生者四号槽位。</summary>
    Survivor4,
    /// <summary>监管者槽位。</summary>
    Hunter,
    /// <summary>四名求生者的阵容中心。</summary>
    Survivors,
    /// <summary>全部五个槽位的阵容中心。</summary>
    Lineup,
    /// <summary>显式指定的场景坐标。</summary>
    Point
}

/// <summary>镜头对景深设置的覆盖模式；空值表示继承场景设置。</summary>
public enum CameraShotDofMode
{
    /// <summary>沿用场景景深设置。</summary>
    Inherit,
    /// <summary>此镜头关闭景深。</summary>
    Off,
    /// <summary>启用景深并跟随镜头目标对焦。</summary>
    Auto,
    /// <summary>启用景深并沿用场景手动焦点距离。</summary>
    Manual
}

/// <summary>镜头直接播放时的显式默认行为；事件绑定可以独立指定自己的行为。</summary>
public sealed class CameraShotPlayback : System.ComponentModel.INotifyPropertyChanged
{
    private DirectorTransition _transition = DirectorTransition.Fade;
    private int _transitionMs = 300;
    private EasingType _transitionEasing = EasingType.SineInOut;
    private DirectorShotEnd _endBehavior = DirectorShotEnd.ResumeAutomatic;
    private string? _returnShotId;
    private int _holdDurationMs = 3000;
    /// <summary>播放设置变化通知。</summary>
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    /// <summary>进入镜头的转场方式。</summary>
    public DirectorTransition Transition { get => _transition; set => SetValue(ref _transition, value); }
    /// <summary>转场总时长，毫秒。</summary>
    public int TransitionMs { get => _transitionMs; set => SetValue(ref _transitionMs, value); }
    /// <summary>转场缓动曲线。</summary>
    public EasingType TransitionEasing { get => _transitionEasing; set => SetValue(ref _transitionEasing, value); }
    /// <summary>镜头结束后的行为。</summary>
    public DirectorShotEnd EndBehavior { get => _endBehavior; set => SetValue(ref _endBehavior, value); }
    /// <summary>结束后返回的镜头稳定标识；资源缺失时保留引用。</summary>
    public string? ReturnShotId { get => _returnShotId; set => SetValue(ref _returnShotId, value); }
    /// <summary>静态镜头的展示时长，毫秒。</summary>
    public int HoldDurationMs { get => _holdDurationMs; set => SetValue(ref _holdDurationMs, value); }
    private void SetValue<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
    /// <summary>复制独立的播放设置。</summary>
    /// <returns>不共享可修改属性的副本。</returns>
    public CameraShotPlayback Clone() => new() { Transition = Transition, TransitionMs = TransitionMs, TransitionEasing = TransitionEasing, EndBehavior = EndBehavior, ReturnShotId = ReturnShotId, HoldDurationMs = HoldDurationMs };
}

/// <summary>
/// 可保存的摄像机机位（镜头）。
/// 记录切换到该镜头时的初始机位，以及切换后自动播放的运镜动画参数。
/// </summary>
public class CameraShot : System.ComponentModel.INotifyPropertyChanged
{
    private string _name = string.Empty;
    /// <summary>稳定标识（用于持久化与切换）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>镜头名称。</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Name)));
        }
    }

    /// <summary>镜头可见属性变化通知。</summary>
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// <summary>触发动作：对局引导到达该动作时自动播放此镜头；None 表示不自动触发。</summary>
    public GameAction TriggerAction { get; set; } = GameAction.None;

    /// <summary>机位位置。</summary>
    public Point3D Position { get; set; }

    /// <summary>朝向（已归一化）。</summary>
    public Vector3D LookDirection { get; set; } = new(0, 0, 1);

    /// <summary>上方向。</summary>
    public Vector3D UpDirection { get; set; } = new(0, 1, 0);

    /// <summary>视场角（度）。</summary>
    public double FieldOfView { get; set; } = 60;

    /// <summary>直接播放的显式默认设置；为空时沿用原切换及接管恢复行为。</summary>
    public CameraShotPlayback? Playback { get; set; }
    /// <summary>可选目标；为空时保持旧镜头的方向及固定半径环绕语义。</summary>
    public CameraShotTarget? Target { get; set; }
    /// <summary>目标为 Point 时使用的世界坐标。</summary>
    public Point3D TargetPoint { get; set; }
    /// <summary>运镜时持续朝向目标；关闭后仅将目标作为显式环绕中心。</summary>
    public bool TrackTarget { get; set; }
    /// <summary>镜头景深覆盖；空值保留旧配置的场景继承行为。</summary>
    public CameraShotDofMode? DofMode { get; set; }

    /// <summary>叠加的运镜效果列表（可同时启用多个）。</summary>
    public List<CameraShotEffect> Effects { get; set; } = [];

    /// <summary>是否启用关键帧动画；启用后 <see cref="Effects"/> 不再生效。</summary>
    public bool UseKeyframes { get; set; }

    /// <summary>关键帧列表；切换镜头时从第一帧依次播放到最后一帧。</summary>
    public List<CameraShotKeyframe> Keyframes { get; set; } = [];

    /// <summary>关键帧路径是否循环；与旧版单效果循环设置独立。</summary>
    public bool KeyframeLoop { get; set; }

    /// <summary>关键帧使用完整姿态球面插值；关闭时保留旧版方向插值。</summary>
    public bool KeyframeSphericalRotation { get; set; }

    /// <summary>旧版单运镜类型；仅在 <see cref="Effects"/> 为空时使用。</summary>
    public CameraShotMotion Motion { get; set; } = CameraShotMotion.None;

    /// <summary>旧版运镜时长（毫秒）；仅在 <see cref="Effects"/> 为空时使用。</summary>
    public int DurationMs { get; set; } = 6000;

    /// <summary>旧版是否循环；仅在 <see cref="Effects"/> 为空时使用。</summary>
    public bool Loop { get; set; } = true;

    /// <summary>旧版运镜幅度；仅在 <see cref="Effects"/> 为空时使用。</summary>
    public double Amplitude { get; set; } = 1.0;

    /// <summary>旧版缓动曲线；仅在 <see cref="Effects"/> 为空时使用。</summary>
    public EasingType Easing { get; set; } = EasingType.CubicInOut;

    /// <summary>复制一份（用于编辑缓存）。</summary>
    public CameraShot Clone()
    {
        var clone = (CameraShot)MemberwiseClone();
        clone.PropertyChanged = null;
        clone.Playback = Playback?.Clone();
        clone.Effects = Effects.Select(effect => effect.Clone()).ToList();
        clone.Keyframes = Keyframes.Select(frame => frame.Clone()).ToList();
        return clone;
    }

    /// <summary>输出显示名称。</summary>
    public override string ToString() => Name;
}
