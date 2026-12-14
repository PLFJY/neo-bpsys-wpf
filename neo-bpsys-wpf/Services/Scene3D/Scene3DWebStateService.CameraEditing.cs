using System.Text.Json.Nodes;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

public sealed partial class Scene3DWebStateService
{
    internal sealed record DraftCameraTarget(string Kind, string? ShotId = null, string? FrameId = null);
    private DraftCameraTarget? _cameraDraftTarget;
    private long _cameraEditSequence;
    private bool _cameraEditAccepted;
    internal event EventHandler? CameraDraftEdited;

    internal void SetCameraDraftTarget(DraftCameraTarget? target)
    {
        if (!IsEditing) target = null;
        if (_cameraDraftTarget == target) return;
        _cameraDraftTarget = target;
        _draftRevision++;
    }
    internal void NotifyDraftChanged()
    {
        if (!IsEditing) return;
        _draftRevision++;
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }
    private CameraState? DraftCameraPose(DraftCameraTarget target)
    {
        if (target.Kind == "initial") return EditedInitialCamera;
        var shot = _draftShots?.FirstOrDefault(shot => shot.Id == target.ShotId);
        if (shot == null) return null;
        var frame = target.Kind == "frame" ? shot.Keyframes.FirstOrDefault(frame => frame.Id == target.FrameId)
            : shot.UseKeyframes ? shot.Keyframes.FirstOrDefault() : null;
        if (target.Kind == "frame" && frame == null) return null;
        return frame != null
            ? new CameraState { Position = frame.Position, LookDirection = frame.LookDirection, UpDirection = frame.UpDirection, FieldOfView = frame.FieldOfView }
            : new CameraState { Position = shot.Position, LookDirection = shot.LookDirection, UpDirection = shot.UpDirection, FieldOfView = shot.FieldOfView };
    }
    private bool WriteDraftCameraPose(DraftCameraTarget target, CameraState pose)
    {
        if (target.Kind == "initial") { _draftInitialCamera = pose; return true; }
        var shot = _draftShots?.FirstOrDefault(shot => shot.Id == target.ShotId);
        if (shot == null) return false;
        var frame = target.Kind == "frame" ? shot.Keyframes.FirstOrDefault(frame => frame.Id == target.FrameId)
            : shot.UseKeyframes ? shot.Keyframes.FirstOrDefault() : null;
        if (target.Kind == "frame" && frame == null) return false;
        if (frame != null)
        { frame.Position = pose.Position; frame.LookDirection = pose.LookDirection; frame.UpDirection = pose.UpDirection; frame.FieldOfView = pose.FieldOfView; }
        else
        { shot.Position = pose.Position; shot.LookDirection = pose.LookDirection; shot.UpDirection = pose.UpDirection; shot.FieldOfView = pose.FieldOfView; }
        return true;
    }
    private JsonObject? PreviewCameraTarget()
    {
        if (_cameraDraftTarget is not { } target || DraftCameraPose(target) is not { } pose) return null;
        return new JsonObject
        {
            ["kind"] = target.Kind, ["shotId"] = target.ShotId, ["frameId"] = target.FrameId,
            ["pose"] = CameraPoseNode(pose)
        };
    }
    private static JsonObject CameraPoseNode(CameraState state) => new()
    {
        ["position"] = Node(new[] { state.Position.X, state.Position.Y, state.Position.Z }),
        ["lookDirection"] = Node(new[] { state.LookDirection.X, state.LookDirection.Y, state.LookDirection.Z }),
        ["upDirection"] = Node(new[] { state.UpDirection.X, state.UpDirection.Y, state.UpDirection.Z }),
        ["horizontalFov"] = state.FieldOfView
    };
    private void EditDraftCamera(JsonObject command)
    {
        if (!IsEditing) return;
        var sequence = command["clientSequence"]!.GetValue<long>();
        if (sequence <= _draftClientSequence) return;
        _draftClientSequence = sequence;
        _cameraEditSequence = sequence; _cameraEditAccepted = false;
        try
        {
            if (command["expectedRevision"]?.GetValue<long>() != _draftRevision || command["target"] is not JsonObject node) return;
            var target = new DraftCameraTarget(node["kind"]!.GetValue<string>(), node["shotId"]?.GetValue<string>(), node["frameId"]?.GetValue<string>());
            if (target != _cameraDraftTarget || target.Kind is not ("initial" or "shot" or "frame") || command["pose"] is not JsonObject poseNode) return;
            if (ReadCameraPose(poseNode) is not { } pose || !WriteDraftCameraPose(target, pose)) return;
            _cameraEditAccepted = true;
            _draftRevision++;
            CameraDraftEdited?.Invoke(this, EventArgs.Empty);
        }
        finally { DraftChanged?.Invoke(this, EventArgs.Empty); }
    }
}
