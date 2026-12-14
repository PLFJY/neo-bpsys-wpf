using System.IO;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Core.Services.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

public partial class Scene3DCameraService
{
    private CameraState? _savedInitialCamera;
    internal CameraState? SavedInitialCamera { get { lock (_gate) return _savedInitialCamera; } }

    internal bool SetInitialCameraFromScene(CameraState state)
    {
        ValidateCameraPose(state);
        CameraState previous;
        lock (_gate)
        {
            if (_savedInitialCamera != null) return false;
            previous = CurrentState;
            var normalized = NormalizeState(state);
            _savedInitialCamera = normalized;
            CurrentState = normalized;
            HasExplicitCameraState = true;
        }
        if (!SaveShots())
        {
            lock (_gate) { _savedInitialCamera = null; CurrentState = previous; HasExplicitCameraState = true; }
            return false;
        }
        BroadcastState(InitialCamera);
        return true;
    }
    /// <summary>当前场景初始机位；未显式配置时保持原有初始演示路径机位。</summary>
    public CameraState InitialCamera { get { lock (_gate) return _savedInitialCamera ?? DefaultInitialCamera; } }
    private static readonly CameraState BuiltInInitialCamera = CameraPlaybackService.CreateDemoTimeline().Sample(0);
    internal CameraState DefaultInitialCamera => BuiltInInitialCamera;

    internal static void ValidateCameraPose(CameraState state)
    {
        var components = new[] { state.Position.X, state.Position.Y, state.Position.Z,
            state.LookDirection.X, state.LookDirection.Y, state.LookDirection.Z,
            state.UpDirection.X, state.UpDirection.Y, state.UpDirection.Z };
        if (components.Any(value => !double.IsFinite(value) || Math.Abs(value) > 100000) ||
            !double.IsFinite(state.FieldOfView) || state.FieldOfView is < 1 or > 170 ||
            state.LookDirection.LengthSquared < 1e-8 || state.UpDirection.LengthSquared < 1e-8 ||
            Vector3D.CrossProduct(state.LookDirection, state.UpDirection).LengthSquared < 1e-8)
            throw new InvalidDataException("Invalid scene camera pose.");
    }
}

/// <summary>初始摄像机的显式配置；与镜头列表在同一文件中原子保存。</summary>
internal sealed class SceneInitialCameraDto
{
    /// <summary>摄像机位置。</summary>
    public Vec3Dto? Position { get; set; }
    /// <summary>视线方向。</summary>
    public Vec3Dto? LookDirection { get; set; }
    /// <summary>上方向。</summary>
    public Vec3Dto? UpDirection { get; set; }
    /// <summary>水平视场角。</summary>
    public double? FieldOfView { get; set; }
    /// <summary>读取并校验显式姿态。</summary>
    /// <returns>有效的摄像机姿态。</returns>
    /// <exception cref="InvalidDataException">姿态缺失或无效。</exception>
    public CameraState ToState()
    {
        if (Position == null || LookDirection == null || UpDirection == null || FieldOfView == null)
            throw new InvalidDataException("Incomplete initial camera pose.");
        var state = new CameraState { Position = Position.ToPoint3D(), LookDirection = LookDirection.ToVector3D(),
            UpDirection = UpDirection.ToVector3D(), FieldOfView = FieldOfView.Value };
        Scene3DCameraService.ValidateCameraPose(state);
        return state;
    }
    /// <summary>将有效姿态转换为持久化数据。</summary>
    /// <param name="state">摄像机姿态。</param>
    /// <returns>可持久化姿态。</returns>
    public static SceneInitialCameraDto From(CameraState state) => new()
    {
        Position = new(state.Position.X, state.Position.Y, state.Position.Z),
        LookDirection = new(state.LookDirection.X, state.LookDirection.Y, state.LookDirection.Z),
        UpDirection = new(state.UpDirection.X, state.UpDirection.Y, state.UpDirection.Z), FieldOfView = state.FieldOfView
    };
}
