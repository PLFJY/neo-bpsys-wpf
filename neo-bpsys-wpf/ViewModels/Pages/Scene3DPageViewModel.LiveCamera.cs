using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using neo_bpsys_wpf.Core.Enums;
using System.Windows;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;

namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class Scene3DPageViewModel
{
    // ======== 运镜时间轴（原接口，底层走共享服务） ========

    /// <summary>底层播放服务（code-behind 用于拖动滑块时暂停）。</summary>
    public Scene3DCameraService? PlaybackService => _camera;

    /// <summary>是否正在播放（由共享播放服务驱动，只读）。</summary>
    public bool IsPlaying => _camera?.IsPlaying ?? false;

    /// <summary>播放 / 暂停按钮文本。</summary>
    public string PlayButtonLabel => ModelText(IsPlaying ? "Scene3DPausePath" : "Scene3DPlayPath");

    /// <summary>播放倍速（0.1～10 倍）。</summary>
    public double PlaybackSpeed
    {
        get => _playbackSpeed;
        set
        {
            if (!double.IsFinite(value)) return;
            _camera?.SetSpeed(value);
            _playbackSpeed = _camera?.CurrentSpeed ?? Math.Clamp(value, 0.1, 10);
            OnPropertyChanged();
        }
    }

    /// <summary>是否循环播放当前时间轴。</summary>
    public bool IsLooping
    {
        get => _isLooping;
        set
        {
            _isLooping = value;
            if (_camera != null) _camera.Timeline.Loop = value;
            OnPropertyChanged();
        }
    }

    /// <summary>当前播放时间（毫秒），修改时立即定位并预览。</summary>
    public int PlaybackTimeMs
    {
        get => _camera?.CurrentTimeMs ?? 0;
        set
        {
            if (_camera == null) return;
            if (_camera.CurrentTimeMs == value && _camera.Mode == CameraControlMode.Path) return;
            _camera.Seek(value);
            OnPropertyChanged();
        }
    }

    /// <summary>时间轴总时长（毫秒）。</summary>
    public int PlaybackTotalMs => _camera?.Timeline.TotalDurationMs ?? 0;

    /// <summary>滑块是否正在拖动。</summary>
    public bool IsDragging
    {
        get => _isDragging;
        set { _isDragging = value; OnPropertyChanged(); }
    }

    /// <summary>切换播放 / 暂停。</summary>
    public void TogglePlayback()
    {
        if (_camera == null) return;
        if (_camera.IsPlaying) _camera.Pause();
        else _camera.Play();
    }

    /// <summary>停止播放并回到起点。</summary>
    public void StopPlayback() => _camera?.Stop();

    /// <summary>重新加载默认演示运镜路径。</summary>
    public void ReloadDemoTimeline() => _camera?.ReloadDemoTimeline();

    // ======== 相机坐标显示（新） ========

    /// <summary>当前相机位置文本。</summary>
    public string CameraPositionText { get => _cameraPositionText; set { _cameraPositionText = value; OnPropertyChanged(); } }
    /// <summary>当前视场角文本。</summary>
    public string CameraFovText { get => _cameraFovText; set { _cameraFovText = value; OnPropertyChanged(); } }
    /// <summary>当前控制模式文本。</summary>
    public string CameraModeText { get => _cameraModeText; set { _cameraModeText = value; OnPropertyChanged(); } }

    /// <summary>自由机位移动速度（单位/秒）。</summary>
    public double MovementSpeed
    {
        get => _movementSpeed;
        set
        {
            if (!double.IsFinite(value)) return;
            _movementSpeed = Math.Clamp(value, 0.1, 100);
            OnPropertyChanged();
        }
    }

    /// <summary>数值编辑：相机位置 X。</summary>
    public string CameraPosX { get => _cameraPosX; set => SetCameraEditValue(ref _cameraPosX, value); }
    /// <summary>数值编辑：相机位置 Y。</summary>
    public string CameraPosY { get => _cameraPosY; set => SetCameraEditValue(ref _cameraPosY, value); }
    /// <summary>数值编辑：相机位置 Z。</summary>
    public string CameraPosZ { get => _cameraPosZ; set => SetCameraEditValue(ref _cameraPosZ, value); }
    /// <summary>数值编辑：看向方向 X。</summary>
    public string CameraLookX { get => _cameraLookX; set => SetCameraEditValue(ref _cameraLookX, value); }
    /// <summary>数值编辑：看向方向 Y。</summary>
    public string CameraLookY { get => _cameraLookY; set => SetCameraEditValue(ref _cameraLookY, value); }
    /// <summary>数值编辑：看向方向 Z。</summary>
    public string CameraLookZ { get => _cameraLookZ; set => SetCameraEditValue(ref _cameraLookZ, value); }
    /// <summary>数值编辑：视场角（度）。</summary>
    public string CameraFieldOfView { get => _cameraFieldOfView; set => SetCameraEditValue(ref _cameraFieldOfView, value); }

    /// <summary>当前数值输入是否未通过校验。</summary>
    public bool HasCameraEditError
    {
        get => _hasCameraEditError;
        private set { _hasCameraEditError = value; OnPropertyChanged(); }
    }

    /// <summary>校验并应用数值机位，同时接管为自由模式。</summary>
    /// <returns>所有输入合法并已应用时返回 <c>true</c>。</returns>
    public bool ApplyCameraEdit()
    {
        if (_camera == null) return false;
        if (!TryParseFinite(CameraPosX, out var px) || !TryParseFinite(CameraPosY, out var py) ||
            !TryParseFinite(CameraPosZ, out var pz) || !TryParseFinite(CameraLookX, out var lx) ||
            !TryParseFinite(CameraLookY, out var ly) || !TryParseFinite(CameraLookZ, out var lz) ||
            !TryParseFinite(CameraFieldOfView, out var fov) || fov <= 0 || fov >= 180)
        {
            HasCameraEditError = true;
            return false;
        }

        var look = new System.Windows.Media.Media3D.Vector3D(lx, ly, lz);
        if (look.LengthSquared < 1e-8)
        {
            HasCameraEditError = true;
            return false;
        }

        HasCameraEditError = false;
        _cameraEditDirty = false;
        _camera.SetFreeCamera(new CameraState
        {
            Position = new System.Windows.Media.Media3D.Point3D(px, py, pz),
            LookDirection = look,
            UpDirection = new System.Windows.Media.Media3D.Vector3D(0, 1, 0),
            FieldOfView = fov
        });
        return true;
    }

    private void SetCameraEditValue(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        if (!_suppressCameraEditTracking)
        {
            _cameraEditDirty = true;
            HasCameraEditError = false;
        }
        OnPropertyChanged(name);
    }

    private static bool TryParseFinite(string text, out double value)
    {
        return (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) &&
               double.IsFinite(value);
    }

    private void UpdateCameraEditBuffer(CameraState state)
    {
        if (_cameraEditDirty) return;
        _suppressCameraEditTracking = true;
        CameraPosX = state.Position.X.ToString("G9", CultureInfo.CurrentCulture);
        CameraPosY = state.Position.Y.ToString("G9", CultureInfo.CurrentCulture);
        CameraPosZ = state.Position.Z.ToString("G9", CultureInfo.CurrentCulture);
        CameraLookX = state.LookDirection.X.ToString("G9", CultureInfo.CurrentCulture);
        CameraLookY = state.LookDirection.Y.ToString("G9", CultureInfo.CurrentCulture);
        CameraLookZ = state.LookDirection.Z.ToString("G9", CultureInfo.CurrentCulture);
        CameraFieldOfView = state.FieldOfView.ToString("G9", CultureInfo.CurrentCulture);
        _suppressCameraEditTracking = false;
    }

    // ======== 关键帧路径编辑（新） ========

    /// <summary>时间轴关键帧集合（UI 列表绑定）。</summary>
    public ObservableCollection<CameraKeyframe> Keyframes { get; }

    /// <summary>当前选中的关键帧（编辑表单绑定）。</summary>
    public CameraKeyframe? SelectedKeyframe
    {
        get => _selectedKeyframe;
        set
        {
            if (ReferenceEquals(_selectedKeyframe, value)) return;
            _selectedKeyframe = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedKeyframe));
            LoadEditFromSelected();
            if (value != null && _camera != null && !_isRebuildingKeyframes)
            {
                _camera.Pause();
                _camera.Seek(value.TimeMs);
            }
        }
    }

    /// <summary>是否有选中关键帧。</summary>
    public bool HasSelectedKeyframe => _selectedKeyframe != null;

    // ===== 关键帧编辑缓冲（绑定到编辑表单） =====
    /// <summary>编辑缓冲：标签。</summary>
    public string EditLabel { get => _editLabel; set { _editLabel = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：时间（毫秒）。</summary>
    public string EditTimeMs { get => _editTimeMs; set { _editTimeMs = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：位置 X。</summary>
    public string EditPosX { get => _editPosX; set { _editPosX = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：位置 Y。</summary>
    public string EditPosY { get => _editPosY; set { _editPosY = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：位置 Z。</summary>
    public string EditPosZ { get => _editPosZ; set { _editPosZ = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：朝向 X。</summary>
    public string EditLookX { get => _editLookX; set { _editLookX = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：朝向 Y。</summary>
    public string EditLookY { get => _editLookY; set { _editLookY = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：朝向 Z。</summary>
    public string EditLookZ { get => _editLookZ; set { _editLookZ = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：FOV（空表示不覆盖）。</summary>
    public string EditFov { get => _editFov; set { _editFov = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：缓动曲线。</summary>
    public EasingType EditEasing { get => _editEasing; set { _editEasing = value; OnPropertyChanged(); } }

    private void LoadEditFromSelected()
    {
        var k = _selectedKeyframe;
        if (k == null) return;
        EditLabel = k.Label;
        EditTimeMs = k.TimeMs.ToString();
        EditPosX = k.Position.X.ToString("F2");
        EditPosY = k.Position.Y.ToString("F2");
        EditPosZ = k.Position.Z.ToString("F2");
        EditLookX = k.LookDirection.X.ToString("F2");
        EditLookY = k.LookDirection.Y.ToString("F2");
        EditLookZ = k.LookDirection.Z.ToString("F2");
        EditFov = k.FieldOfView.HasValue ? k.FieldOfView.Value.ToString("F1") : "";
        EditEasing = k.Easing;
    }

    /// <summary>可选缓动类型列表。</summary>
    public IReadOnlyList<EasingType> EasingOptions { get; }

    /// <summary>可选对局触发动作列表（自定义镜头绑定到该动作时自动播放）。</summary>
    public IReadOnlyList<GameAction> GameActionOptions { get; } = Enum.GetValues<GameAction>().ToList();

    /// <summary>把当前相机视角捕获为新关键帧并选中预览。</summary>
    public void AddKeyframeFromCurrent()
    {
        var kf = _camera?.AddKeyframeFromCurrent();
        if (kf != null) SelectedKeyframe = kf;
    }

    /// <summary>删除当前选中的关键帧。</summary>
    public void DeleteSelectedKeyframe() { if (_selectedKeyframe != null) _camera?.RemoveKeyframe(_selectedKeyframe); }

    /// <summary>应用对选中关键帧的编辑（从编辑缓冲写回）并跳转到该帧预览。</summary>
    public void ApplyKeyframeEdit()
    {
        var k = _selectedKeyframe;
        if (k == null || _camera == null) return;

        var fov = default(double?);
        if (!string.IsNullOrWhiteSpace(EditFov))
        {
            if (!TryParseFinite(EditFov, out var parsed) || parsed is <= 0 or >= 180) { HasCameraEditError = true; return; }
            fov = parsed;
        }
        if (!int.TryParse(EditTimeMs, out var time) || time < 0 ||
            !TryParseFinite(EditPosX, out var px) || !TryParseFinite(EditPosY, out var py) || !TryParseFinite(EditPosZ, out var pz) ||
            !TryParseFinite(EditLookX, out var lx) || !TryParseFinite(EditLookY, out var ly) || !TryParseFinite(EditLookZ, out var lz))
        { HasCameraEditError = true; return; }
        var look = new Vector3D(lx, ly, lz);
        if (look.LengthSquared < 1e-8) { HasCameraEditError = true; return; }
        HasCameraEditError = false;
        k.Label = EditLabel; k.TimeMs = time;
        k.Position = new Point3D(px, py, pz); k.LookDirection = look;
        k.FieldOfView = fov; k.Easing = EditEasing;

        _camera.NotifyKeyframesChanged();
        _camera.Seek(k.TimeMs);
    }

    /// <summary>提交时间轴拖动结果，一次完成时间修改、重排序、表单刷新与定位。</summary>
    public void CommitKeyframeTime(CameraKeyframe keyframe, int timeMs)
    {
        if (_camera == null || !_camera.Timeline.Keyframes.Contains(keyframe)) return;
        SelectedKeyframe = keyframe;
        keyframe.TimeMs = Math.Max(0, timeMs);
        _camera.NotifyKeyframesChanged();
        _camera.Seek(keyframe.TimeMs);
        EditTimeMs = keyframe.TimeMs.ToString();
    }

    /// <summary>跳转到选中关键帧所在时间。</summary>
    public void SeekToSelectedKeyframe() { if (_selectedKeyframe != null) _camera?.Seek(_selectedKeyframe.TimeMs); }

    /// <summary>移动选中关键帧顺序（交换相邻时间）。</summary>
    public void MoveSelectedKeyframe(bool up)
    {
        if (_camera == null || _selectedKeyframe == null) return;
        var list = _camera.Timeline.Keyframes;
        int idx = list.IndexOf(_selectedKeyframe);
        int swapWith = up ? idx - 1 : idx + 1;
        if (swapWith < 0 || swapWith >= list.Count) return;
        var other = list[swapWith];
        (_selectedKeyframe.TimeMs, other.TimeMs) = (other.TimeMs, _selectedKeyframe.TimeMs);
        _camera.NotifyKeyframesChanged();
        _camera.Seek(_selectedKeyframe.TimeMs);
    }

    /// <summary>清空所有关键帧。</summary>
    public void ClearKeyframes() => _camera?.ClearKeyframes();

    // ======== 路径持久化（新） ========

    /// <summary>已保存路径名列表。</summary>
    public ObservableCollection<string> SavedPaths { get; }

    /// <summary>选中的已保存路径名。</summary>
    public string? SelectedSavedPath { get => _selectedSavedPath; set { _selectedSavedPath = value; OnPropertyChanged(); } }

    /// <summary>保存 / 另存为时使用的路径名。</summary>
    public string PathName { get => _pathName; set { _pathName = value; OnPropertyChanged(); } }

    /// <summary>保存当前时间轴为命名路径。</summary>
    public void SaveCurrentPath()
    {
        if (string.IsNullOrWhiteSpace(_pathName)) return;
        _camera?.SavePath(_pathName.Trim());
        RefreshSavedPaths();
    }

    /// <summary>加载选中的已保存路径。</summary>
    public void LoadSelectedPath() { if (_selectedSavedPath != null) _camera?.LoadPath(_selectedSavedPath); }

    /// <summary>删除选中的已保存路径。</summary>
    public void DeleteSelectedPath()
    {
        if (_selectedSavedPath != null) { _camera?.DeletePath(_selectedSavedPath); RefreshSavedPaths(); }
    }

    private void RefreshSavedPaths()
    {
        if (_camera == null) return;
        SavedPaths.Clear();
        foreach (var p in _camera.ListSavedPaths()) SavedPaths.Add(p);
    }

    // ======== 服务事件处理 ========

    private void OnCameraStateChanged(object? sender, CameraState state)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            UpdateCameraText(state);
            UpdateCameraEditBuffer(state);
            CameraStateChanged?.Invoke(this, state);
            OnPropertyChanged(nameof(PlaybackTimeMs));
            OnPropertyChanged(nameof(IsPlaying));
            OnPropertyChanged(nameof(PlayButtonLabel));
        });
    }

    private void OnTimelineChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            _isLooping = _camera?.Timeline.Loop ?? _isLooping;
            RebuildKeyframes();
            OnPropertyChanged(nameof(PlaybackTotalMs));
            OnPropertyChanged(nameof(PlaybackTimeMs));
            OnPropertyChanged(nameof(IsLooping));
        });
    }

    private void OnPlaybackStateChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            OnPropertyChanged(nameof(IsPlaying));
            OnPropertyChanged(nameof(PlayButtonLabel));
            OnPropertyChanged(nameof(PlaybackTimeMs));
        });
    }

    private void UpdateCameraText(CameraState s)
    {
        CameraPositionText = $"({s.Position.X:F1}, {s.Position.Y:F1}, {s.Position.Z:F1})";
        CameraFovText = $"{s.FieldOfView:F0}°";
        CameraModeText = ModelText(_camera?.Mode switch
        {
            CameraControlMode.Path => "Scene3DCameraModePath",
            CameraControlMode.Shot => "Scene3DCameraModeShot",
            _ => "Scene3DCameraModeFree"
        });
    }

    private void RebuildKeyframes()
    {
        if (_camera == null) return;
        var keep = _selectedKeyframe;
        _isRebuildingKeyframes = true;
        Keyframes.Clear();
        foreach (var k in _camera.Timeline.Keyframes) Keyframes.Add(k);
        if (keep != null && Keyframes.Contains(keep)) SelectedKeyframe = keep;
        else SelectedKeyframe = Keyframes.FirstOrDefault();
        _isRebuildingKeyframes = false;
    }

}
