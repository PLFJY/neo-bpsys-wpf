using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class Scene3DPageViewModel
{
    /// <summary>用于目标选择的本地化选项。</summary>
    public sealed record ShotTargetOption(string Id, string Label);
    /// <summary>镜头可选目标，包括不指定目标的兼容选项。</summary>
    public IReadOnlyList<ShotTargetOption> ShotTargetOptions => new[] { new ShotTargetOption("", ModelText("Scene3DTargetNone")) }
        .Concat(Enum.GetValues<CameraShotTarget>().Select(target => new ShotTargetOption(target.ToString(), ModelText("Scene3DTarget" + target)))).ToArray();
    /// <summary>选中镜头的目标标识，空值表示不指定目标。</summary>
    public string ShotTarget
    {
        get => _selectedCameraShot?.Target?.ToString() ?? "";
        set
        {
            if (_selectedCameraShot == null) return;
            CameraShotTarget? target = null;
            if (!string.IsNullOrEmpty(value))
            {
                if (!Enum.TryParse<CameraShotTarget>(value, out var parsed) || !Enum.IsDefined(parsed)) return;
                target = parsed;
            }
            _selectedCameraShot.Target = target; OnPropertyChanged(); OnPropertyChanged(nameof(HasPointTarget)); SaveSelectedCameraShot();
        }
    }
    /// <summary>选中的目标是否为指定坐标。</summary>
    public bool HasPointTarget => _selectedCameraShot?.Target == CameraShotTarget.Point;
    /// <summary>选中镜头的景深覆盖索引：继承、关闭、自动对焦或手动焦点。</summary>
    public int ShotDofModeIndex
    {
        get => _selectedCameraShot?.DofMode switch { CameraShotDofMode.Off => 1, CameraShotDofMode.Auto => 2, CameraShotDofMode.Manual => 3, _ => 0 };
        set
        {
            if (_selectedCameraShot == null || (uint)value > 3) return;
            _selectedCameraShot.DofMode = value == 0 ? null : (CameraShotDofMode)(value - 1);
            OnPropertyChanged(); SaveSelectedCameraShot();
        }
    }
    /// <summary>是否在运镜中持续跟踪目标。</summary>
    public bool ShotTrackTarget
    {
        get => _selectedCameraShot?.TrackTarget ?? false;
        set { if (_selectedCameraShot == null) return; _selectedCameraShot.TrackTarget = value; OnPropertyChanged(); SaveSelectedCameraShot(); }
    }
    private void SetShotTargetPoint(double? x = null, double? y = null, double? z = null)
    {
        if (_selectedCameraShot == null) return;
        var old = _selectedCameraShot.TargetPoint;
        var point = new Point3D(x ?? old.X, y ?? old.Y, z ?? old.Z);
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z) ||
            Math.Abs(point.X) > 100000 || Math.Abs(point.Y) > 100000 || Math.Abs(point.Z) > 100000) return;
        _selectedCameraShot.TargetPoint = point; RefreshCameraEditorProperties(); SaveSelectedCameraShot();
    }
    /// <summary>指定目标的 X 坐标。</summary>
    public double ShotTargetX { get => _selectedCameraShot?.TargetPoint.X ?? 0; set => SetShotTargetPoint(x: value); }
    /// <summary>指定目标的 Y 坐标。</summary>
    public double ShotTargetY { get => _selectedCameraShot?.TargetPoint.Y ?? 0; set => SetShotTargetPoint(y: value); }
    /// <summary>指定目标的 Z 坐标。</summary>
    public double ShotTargetZ { get => _selectedCameraShot?.TargetPoint.Z ?? 0; set => SetShotTargetPoint(z: value); }

    /// <summary>选中镜头是否使用自己的播放默认设置。</summary>
    public bool HasShotPlayback
    {
        get => _selectedCameraShot?.Playback != null;
        set
        {
            if (_selectedCameraShot == null || HasShotPlayback == value) return;
            if (_selectedCameraShot.Playback is { } old) old.PropertyChanged -= OnShotPlaybackChanged;
            _selectedCameraShot.Playback = value ? new CameraShotPlayback() : null;
            if (_selectedCameraShot.Playback is { } current) current.PropertyChanged += OnShotPlaybackChanged;
            OnPropertyChanged(); OnPropertyChanged(nameof(ShotPlayback)); SaveSelectedCameraShot();
        }
    }
    private void OnShotPlaybackChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => SaveSelectedCameraShot();
    /// <summary>镜头直接播放配置或返回资源不可用时的提示。</summary>
    public string ShotPlaybackStatus => _selectedCameraShot != null && _camera?.CanPlayShotDirectly(_selectedCameraShot) == false
        ? ModelText("Scene3DShotPlaybackInvalid") : "";
    /// <summary>选中镜头的显式播放设置。</summary>
    public CameraShotPlayback? ShotPlayback => _selectedCameraShot?.Playback;

    internal CameraState? EditedPose(bool keyframe) => keyframe
        ? _selectedShotKeyframe is { } frame ? new CameraState { Position = frame.Position, LookDirection = frame.LookDirection,
            UpDirection = frame.UpDirection, FieldOfView = frame.FieldOfView } : null
        : _selectedCameraShot is { UseKeyframes: true, Keyframes.Count: > 0 } ? FirstFramePose()
        : _selectedCameraShot is { } shot ? new CameraState { Position = shot.Position, LookDirection = shot.LookDirection,
            UpDirection = shot.UpDirection, FieldOfView = shot.FieldOfView } : null;

    private CameraState FirstFramePose()
    {
        var frame = _selectedCameraShot!.Keyframes[0];
        return new CameraState { Position = frame.Position, LookDirection = frame.LookDirection,
            UpDirection = frame.UpDirection, FieldOfView = frame.FieldOfView };
    }

    /// <summary>将已校验姿态写入选中镜头或关键帧；场景编辑期间仅修改草稿。</summary>
    /// <param name="state">目标姿态。</param>
    /// <param name="keyframe">是否写入选中的关键帧。</param>
    public void SetEditedShotPose(CameraState state, bool keyframe)
    {
        if (keyframe)
        {
            if (_selectedShotKeyframe is not { } frame) return;
            frame.Position = state.Position; frame.LookDirection = state.LookDirection;
            frame.UpDirection = state.UpDirection; frame.FieldOfView = state.FieldOfView;
        }
        else
        {
            if (_selectedCameraShot is not { } shot) return;
            if (shot.UseKeyframes && shot.Keyframes.Count > 0)
            {
                var first = shot.Keyframes[0];
                first.Position = state.Position; first.LookDirection = state.LookDirection;
                first.UpDirection = state.UpDirection; first.FieldOfView = state.FieldOfView;
            }
            else
            {
                shot.Position = state.Position; shot.LookDirection = state.LookDirection;
                shot.UpDirection = state.UpDirection; shot.FieldOfView = state.FieldOfView;
            }
        }
        RefreshCameraEditorProperties();
        SaveSelectedCameraShot();
    }

    private static (double Yaw, double Pitch, double Roll) PoseAngles(CameraState? state)
    {
        if (state is not { } pose || pose.LookDirection.LengthSquared < 1e-8) return (0, 0, 0);
        var look = pose.LookDirection; look.Normalize();
        var yaw = Math.Atan2(-look.X, -look.Z);
        var pitch = Math.Asin(Math.Clamp(-look.Y, -1, 1));
        var right = new Vector3D(Math.Cos(yaw), 0, -Math.Sin(yaw));
        var up = Vector3D.CrossProduct(right, look); up.Normalize();
        var roll = Math.Atan2(Vector3D.DotProduct(pose.UpDirection, right), Vector3D.DotProduct(pose.UpDirection, up));
        const double degrees = 180 / Math.PI;
        return (yaw * degrees, pitch * degrees, roll * degrees);
    }

    private void SetPoseAngle(bool keyframe, double? yaw = null, double? pitch = null, double? roll = null)
    {
        if (EditedPose(keyframe) is not { } pose) return;
        if (WithPoseAngles(pose, yaw, pitch, roll) is { } next) SetEditedShotPose(next, keyframe);
    }

    private static CameraState? WithPoseAngles(CameraState pose, double? yaw, double? pitch, double? roll)
    {
        var previous = PoseAngles(pose);
        var y = yaw ?? previous.Yaw; var p = pitch ?? previous.Pitch; var r = roll ?? previous.Roll;
        if (!double.IsFinite(y) || !double.IsFinite(p) || !double.IsFinite(r)) return null;
        y = Math.IEEERemainder(y, 360) * Math.PI / 180;
        p = Math.Clamp(p, -90, 90) * Math.PI / 180;
        r = Math.IEEERemainder(r, 360) * Math.PI / 180;
        var look = new Vector3D(-Math.Sin(y) * Math.Cos(p), -Math.Sin(p), -Math.Cos(y) * Math.Cos(p));
        var right = new Vector3D(Math.Cos(y), 0, -Math.Sin(y));
        var up = Vector3D.CrossProduct(right, look);
        pose.LookDirection = look; pose.UpDirection = up * Math.Cos(r) + right * Math.Sin(r);
        return pose;
    }

    private void SetFramePosition(double? x = null, double? y = null, double? z = null)
    {
        if (EditedPose(true) is not { } pose) return;
        var position = new Point3D(x ?? pose.Position.X, y ?? pose.Position.Y, z ?? pose.Position.Z);
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z) ||
            Math.Abs(position.X) > 100000 || Math.Abs(position.Y) > 100000 || Math.Abs(position.Z) > 100000) return;
        pose.Position = position; SetEditedShotPose(pose, true);
    }

    /// <summary>镜头起始姿态的 Yaw 角（度）。</summary>
    public double ShotYaw
    {
        get => PoseAngles(EditedPose(false)).Yaw;
        set => SetPoseAngle(false, yaw: value);
    }

    /// <summary>选中关键帧的 Yaw 角（度）。</summary>
    public double FrameYaw
    {
        get => PoseAngles(EditedPose(true)).Yaw;
        set => SetPoseAngle(true, yaw: value);
    }

    /// <summary>镜头起始姿态的 Pitch 角（度）。</summary>
    public double ShotPitch
    {
        get => PoseAngles(EditedPose(false)).Pitch;
        set => SetPoseAngle(false, pitch: value);
    }

    /// <summary>选中关键帧的 Pitch 角（度）。</summary>
    public double FramePitch
    {
        get => PoseAngles(EditedPose(true)).Pitch;
        set => SetPoseAngle(true, pitch: value);
    }

    /// <summary>镜头起始姿态的 Roll 角（度）。</summary>
    public double ShotRoll
    {
        get => PoseAngles(EditedPose(false)).Roll;
        set => SetPoseAngle(false, roll: value);
    }

    /// <summary>选中关键帧的 Roll 角（度）。</summary>
    public double FrameRoll
    {
        get => PoseAngles(EditedPose(true)).Roll;
        set => SetPoseAngle(true, roll: value);
    }

    /// <summary>选中关键帧的 X 坐标。</summary>
    public double FramePositionX
    {
        get => _selectedShotKeyframe?.Position.X ?? 0;
        set => SetFramePosition(x: value);
    }

    /// <summary>选中关键帧的 Y 坐标。</summary>
    public double FramePositionY
    {
        get => _selectedShotKeyframe?.Position.Y ?? 0;
        set => SetFramePosition(y: value);
    }

    /// <summary>选中关键帧的 Z 坐标。</summary>
    public double FramePositionZ
    {
        get => _selectedShotKeyframe?.Position.Z ?? 0;
        set => SetFramePosition(z: value);
    }

    /// <summary>选中关键帧的水平视场角（度）。</summary>
    public double FrameFieldOfView
    {
        get => _selectedShotKeyframe?.FieldOfView ?? 60;
        set
        {
            if (!double.IsFinite(value) || EditedPose(true) is not { } pose) return;
            pose.FieldOfView = Math.Clamp(value, 5, 150); SetEditedShotPose(pose, true);
        }
    }

    private CameraState? CurrentInitialPose => _webState?.IsEditing == true ? _webState.EditedInitialCamera : _camera?.InitialCamera;
    private void SetInitialPose(double? x = null, double? y = null, double? z = null, double? yaw = null,
        double? pitch = null, double? roll = null, double? fov = null)
    {
        if (_webState?.IsEditing != true || CurrentInitialPose is not { } pose) return;
        var next = pose;
        if (yaw.HasValue || pitch.HasValue || roll.HasValue)
        {
            if (WithPoseAngles(pose, yaw, pitch, roll) is not { } rotated) return;
            next = rotated;
        }
        next.Position = new Point3D(x ?? pose.Position.X, y ?? pose.Position.Y, z ?? pose.Position.Z);
        next.FieldOfView = fov.HasValue ? Math.Clamp(fov.Value, 1, 170) : pose.FieldOfView;
        if (!double.IsFinite(next.Position.X) || !double.IsFinite(next.Position.Y) || !double.IsFinite(next.Position.Z) ||
            Math.Abs(next.Position.X) > 100000 || Math.Abs(next.Position.Y) > 100000 || Math.Abs(next.Position.Z) > 100000 || !double.IsFinite(next.FieldOfView)) return;
        _webState.SetInitialCameraDraft(next);
    }

    /// <summary>场景初始摄像机草稿的 X 坐标。</summary>
    public double InitialCameraX
    {
        get => CurrentInitialPose?.Position.X ?? 0;
        set => SetInitialPose(x: value);
    }

    /// <summary>场景初始摄像机草稿的 Y 坐标。</summary>
    public double InitialCameraY
    {
        get => CurrentInitialPose?.Position.Y ?? 0;
        set => SetInitialPose(y: value);
    }

    /// <summary>场景初始摄像机草稿的 Z 坐标。</summary>
    public double InitialCameraZ
    {
        get => CurrentInitialPose?.Position.Z ?? 0;
        set => SetInitialPose(z: value);
    }

    /// <summary>场景初始摄像机草稿的 Yaw 角（度）。</summary>
    public double InitialCameraYaw
    {
        get => PoseAngles(CurrentInitialPose).Yaw;
        set => SetInitialPose(yaw: value);
    }

    /// <summary>场景初始摄像机草稿的 Pitch 角（度）。</summary>
    public double InitialCameraPitch
    {
        get => PoseAngles(CurrentInitialPose).Pitch;
        set => SetInitialPose(pitch: value);
    }

    /// <summary>场景初始摄像机草稿的 Roll 角（度）。</summary>
    public double InitialCameraRoll
    {
        get => PoseAngles(CurrentInitialPose).Roll;
        set => SetInitialPose(roll: value);
    }

    /// <summary>场景初始摄像机草稿的水平视场角。</summary>
    public double InitialCameraFov
    {
        get => CurrentInitialPose?.FieldOfView ?? 60;
        set => SetInitialPose(fov: value);
    }
    private CameraState? _lastInitialPose;
    private void RefreshInitialCameraProperties()
    {
        OnPropertyChanged(nameof(InitialCameraX));
        OnPropertyChanged(nameof(InitialCameraY));
        OnPropertyChanged(nameof(InitialCameraZ));
        OnPropertyChanged(nameof(InitialCameraYaw));
        OnPropertyChanged(nameof(InitialCameraPitch));
        OnPropertyChanged(nameof(InitialCameraRoll));
        OnPropertyChanged(nameof(InitialCameraFov));
    }

    private void OnCameraDraftEdited(object? sender, EventArgs e)
    {
        RefreshCameraEditorProperties();
        RefreshInitialCameraProperties();
    }

    private void RefreshCameraEditorProperties()
    {
        OnPropertyChanged(nameof(ShotDofModeIndex));
        OnPropertyChanged(nameof(ShotPlaybackStatus)); OnPropertyChanged(nameof(HasShotPlayback)); OnPropertyChanged(nameof(ShotPlayback));
        OnPropertyChanged(nameof(ShotTarget)); OnPropertyChanged(nameof(HasPointTarget)); OnPropertyChanged(nameof(ShotTrackTarget));
        OnPropertyChanged(nameof(ShotTargetX)); OnPropertyChanged(nameof(ShotTargetY)); OnPropertyChanged(nameof(ShotTargetZ));
        OnPropertyChanged(nameof(ShotPositionX));
        OnPropertyChanged(nameof(ShotPositionY));
        OnPropertyChanged(nameof(ShotPositionZ));
        OnPropertyChanged(nameof(ShotFieldOfView));
        OnPropertyChanged(nameof(ShotYaw));
        OnPropertyChanged(nameof(ShotPitch));
        OnPropertyChanged(nameof(ShotRoll));
        OnPropertyChanged(nameof(FramePositionX));
        OnPropertyChanged(nameof(FramePositionY));
        OnPropertyChanged(nameof(FramePositionZ));
        OnPropertyChanged(nameof(FrameFieldOfView));
        OnPropertyChanged(nameof(FrameYaw));
        OnPropertyChanged(nameof(FramePitch));
        OnPropertyChanged(nameof(FrameRoll));
    }
}
