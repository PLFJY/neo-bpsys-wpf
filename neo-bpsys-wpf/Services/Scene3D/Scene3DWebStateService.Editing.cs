using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Media.Media3D;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

public sealed partial class Scene3DWebStateService
{
    internal sealed record DraftTransform(double X, double Y, double Z, double Yaw, double Scale);
    private Dictionary<Scene3DCharacterSlot, DraftTransform>? _draft;
    private Dictionary<Scene3DCharacterSlot, DraftTransform>? _draftBaseline;
    private List<CameraShot>? _draftShots;
    private List<CameraShot>? _baselineShots;
    private DirectorPlan? _baselineDirectorPlan;
    private DirectorPlan? _draftDirectorPlan;
    internal DirectorPlan? DraftDirectorPlan => _draftDirectorPlan;
    internal void SetDirectorPlanDraft(DirectorPlan plan, IReadOnlyList<CameraShot>? defaults = null, bool replace = false)
    {
        if (!IsEditing) return;
        Scene3DCameraService.ValidateDirectorPlan(plan);
        _draftDirectorPlan = plan;
        if (defaults != null)
            foreach (var shot in defaults)
            {
                var index = _draftShots!.FindIndex(item => item.Id == shot.Id);
                if (index < 0) _draftShots.Add(shot.Clone()); else if (replace) _draftShots[index] = shot.Clone();
            }
        NotifyDraftChanged();
    }
    private CameraState? _baselineInitialCamera;
    private CameraState? _draftInitialCamera;
    internal CameraState EditedInitialCamera => _draftInitialCamera ?? _camera.DefaultInitialCamera;
    internal void SetInitialCameraDraft(CameraState? value)
    {
        if (!IsEditing) return;
        if (value is { } state) Scene3DCameraService.ValidateCameraPose(state);
        _draftInitialCamera = value;
        _draftRevision++;
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }
    internal IReadOnlyList<CameraShot>? DraftShots => _draftShots;
    internal void AddDraftShot(CameraShot shot) { _draftShots?.Add(shot); }
    internal void RemoveDraftShot(string id) { _draftShots?.RemoveAll(shot => shot.Id == id); }
    private long _editEpoch;
    private long _draftRevision;
    private long _draftClientSequence;
    internal bool IsEditing => _draft != null;
    internal long EditEpoch => _editEpoch;
    internal bool ShotDraftApplyFailed { get; private set; }
    internal JsonObject ObserverView(CameraState state) => new()
    {
        ["type"] = "sceneObserver", ["epoch"] = _editEpoch,
        ["camera"] = CameraPoseNode(state)
    };
    internal event EventHandler? DraftChanged;

    internal void BeginDraft()
    {
        if (_draft != null) return;
        _editEpoch++;
        ShotDraftApplyFailed = false;
        _draftRevision = 0;
        _draftClientSequence = 0;
        _cameraEditSequence = 0; _cameraEditAccepted = false; _cameraDraftTarget = null;
        _draft = _characters.Slots.ToDictionary(s => s.Slot, s => new DraftTransform(s.OffsetX, s.OffsetY, s.OffsetZ, s.Yaw, s.Scale));
        _draftBaseline = new(_draft);
        _baselineDirectorPlan = _camera.DirectorPlan; _draftDirectorPlan = _baselineDirectorPlan?.Clone();
        _baselineInitialCamera = _camera.SavedInitialCamera;
        _draftInitialCamera = _baselineInitialCamera;
        _baselineShots = _camera.Shots.Select(shot => shot.Clone()).ToList();
        _draftShots = _baselineShots.Select(shot => shot.Clone()).ToList();
        BeginEnvironmentDraft();
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }
    internal DraftTransform? GetDraft(Scene3DCharacterSlot slot) => _draft?.GetValueOrDefault(slot);
    internal void SetDraft(Scene3DCharacterSlot slot, DraftTransform value)
    {
        if (_draft == null || !_draft.ContainsKey(slot) || !double.IsFinite(value.X) || !double.IsFinite(value.Y) ||
            !double.IsFinite(value.Z) || !double.IsFinite(value.Yaw) || !double.IsFinite(value.Scale) || value.Scale <= 0 || value.Scale > 1000) return;
        if (_draft[slot] == value) return;
        _draft[slot] = value;
        _draftRevision++;
        DraftChanged?.Invoke(this, EventArgs.Empty);
    }
    internal bool FinishDraft(bool apply)
    {
        var draft = _draft;
        if (draft == null) return true;
        _committingDraft = true;
        try
        {
            var environment = apply ? PrepareEnvironmentCommit() : null;
            using var pending = environment == null ? null : _content.Configurations.WriteDraftBatch(environment.Files);
            if (apply && !_camera.ApplyShotDraft(_baselineShots!, _draftShots!, _baselineInitialCamera, _draftInitialCamera, _baselineDirectorPlan, _draftDirectorPlan))
            { ShotDraftApplyFailed = true; return false; }
            pending?.Commit();
            if (environment != null) ApplyEnvironmentMemory(environment);
            ShotDraftApplyFailed = false;
            _draftShots = null;
            _baselineShots = null;
            _baselineInitialCamera = _draftInitialCamera = null;
            _baselineDirectorPlan = _draftDirectorPlan = null;
            _cameraDraftTarget = null;
            var baseline = _draftBaseline!;
            _draft = null;
            _draftBaseline = null;
            ClearEnvironmentDraft();
            _editEpoch++;
            if (apply)
                foreach (var (slot, value) in draft)
                {
                    var original = baseline[slot];
                    if (value == original) continue;
                    var current = _characters.GetSlot(slot);
                    _characters.SetTransform(slot,
                        value.X != original.X ? value.X : current.OffsetX,
                        value.Y != original.Y ? value.Y : current.OffsetY,
                        value.Z != original.Z ? value.Z : current.OffsetZ,
                        value.Yaw != original.Yaw ? value.Yaw : current.Yaw,
                        value.Scale != original.Scale ? value.Scale : current.Scale);
                }
            DraftChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        finally { _committingDraft = false; Queue(); }
    }
    internal bool ApplyPreviewDraft(JsonObject snapshot)
    {
        if (!IsEditing || snapshot["epoch"]?.GetValue<long>() != _editEpoch || snapshot["revision"]?.GetValue<long>() != _draftRevision || snapshot["characters"] is not JsonArray characters || characters.Count != 5)
            return false;
        var parsed = new Dictionary<Scene3DCharacterSlot, DraftTransform>();
        foreach (var item in characters)
        {
            if (item is not JsonObject character) return false;
            var slot = character["slot"]!.GetValue<int>();
            if (slot is < 0 or > 4 || parsed.ContainsKey((Scene3DCharacterSlot)slot)) return false;
            var position = ReadVector(character, "position");
            var yaw = character["yaw"]!.GetValue<double>();
            var scale = character["scale"]!.GetValue<double>();
            if (!double.IsFinite(yaw) || !double.IsFinite(scale) || scale is <= 0 or > 1000) return false;
            var state = _characters.GetSlot((Scene3DCharacterSlot)slot);
            if (character["modelYawOffset"]?.GetValue<double>() != state.ModelYawOffset) return false;
            parsed.Add(state.Slot, new DraftTransform(position[0], position[1], position[2], yaw - state.ModelYawOffset, scale));
        }
        foreach (var (slot, transform) in parsed) SetDraft(slot, transform);
        return FinishDraft(true);
    }
    internal JsonObject PreviewDraft() => new()
    {
        ["type"] = "sceneDraft", ["editing"] = IsEditing, ["epoch"] = _editEpoch, ["revision"] = _draftRevision, ["clientSequence"] = _draftClientSequence,
        ["environment"] = _projectedDraftEnvironment?.DeepClone(), ["sceneVisible"] = _draftSceneVisible,
        ["characterAnimations"] = PreviewCharacterAnimations(), ["entranceSettings"] = PreviewEntranceSettings(), ["entranceReplay"] = PreviewEntranceReplay(),
        ["cameraTarget"] = PreviewCameraTarget(), ["cameraEditSequence"] = _cameraEditSequence, ["cameraEditAccepted"] = _cameraEditAccepted,
        ["characters"] = new JsonArray((_draft ?? new()).Select(item => (JsonNode)new JsonObject
        {
            ["slot"] = (int)item.Key, ["position"] = Node(new[] { item.Value.X, item.Value.Y, item.Value.Z }),
            ["yaw"] = item.Value.Yaw + _characters.GetSlot(item.Key).ModelYawOffset, ["scale"] = item.Value.Scale,
            ["modelYawOffset"] = _characters.GetSlot(item.Key).ModelYawOffset
        }).ToArray())
    };

    internal CameraState? ReadObserverCamera(JsonObject snapshot)
    {
        if (!IsEditing || snapshot["epoch"]?.GetValue<long>() != _editEpoch) return null;
        return ReadCameraPose(snapshot);
    }

    private static CameraState? ReadCameraPose(JsonObject snapshot)
    {
        var p = ReadVector(snapshot, "position");
        var l = ReadVector(snapshot, "lookDirection");
        var u = ReadVector(snapshot, "upDirection");
        var look = new Vector3D(l[0], l[1], l[2]);
        var up = new Vector3D(u[0], u[1], u[2]);
        var fov = snapshot["horizontalFov"]!.GetValue<double>();
        if (!double.IsFinite(fov) || fov is < 1 or > 170 || look.LengthSquared < 1e-8 || Vector3D.CrossProduct(look, up).LengthSquared < 1e-8) return null;
        look.Normalize(); up.Normalize();
        return new CameraState { Position = new Point3D(p[0], p[1], p[2]), LookDirection = look, UpDirection = up, FieldOfView = fov };
    }

    private static double[] ReadVector(JsonObject command, string key)
    {
        var array = command[key]?.AsArray() ?? throw new InvalidDataException("Missing vector.");
        if (array.Count != 3) throw new InvalidDataException("Invalid vector.");
        var values = array.Select(value => value!.GetValue<double>()).ToArray();
        if (values.Any(value => !double.IsFinite(value) || Math.Abs(value) > 100000)) throw new InvalidDataException("Invalid vector range.");
        return values;
    }
    private void Edit(object? sender, JsonObject command)
    {
        if (!_enabled || !_settings.Settings.IsScene3DEnabled) return;
        try
        {
            var type = command["type"]?.GetValue<string>();
            if (type == "modelRenderStatus")
            {
                var slot = command["slot"]!.GetValue<int>();
                if (slot is >= 0 and <= 4) _characters.SetRenderStatus((Scene3DCharacterSlot)slot,
                    command["generation"]!.GetValue<long>(), command["ready"]!.GetValue<int>(), command["failed"]!.GetValue<int>(),
                    command["statusSession"]!.GetValue<string>(), command["statusSequence"]!.GetValue<long>());
                return;
            }
            if (type == "entranceReady")
            {
                if (command["eventId"]?.GetValue<string>() is { Length: 32 } eventId) _characters.StartReadyEntrance(eventId);
                return;
            }
            // 选择也属于当前预览会话；切换或取消草稿后，排队的旧点击不应改变当前选中槽位。
            if (type is "camera" or "transform" or "select" or "cameraDraft")
            {
                if (command["editEpoch"]?.GetValue<long>() != _editEpoch) return;
            }
            if (type == "cameraDraft") { EditDraftCamera(command); return; }
            if (type == "camera")
            {
                if (IsEditing) return;
                var p = ReadVector(command, "position"); var l = ReadVector(command, "lookDirection"); var u = ReadVector(command, "upDirection");
                var look = new Vector3D(l[0], l[1], l[2]); var up = new Vector3D(u[0], u[1], u[2]);
                var fov = command["horizontalFov"]!.GetValue<double>();
                if (!double.IsFinite(fov) || fov is < 1 or > 170 || look.LengthSquared < 1e-8 || Vector3D.CrossProduct(look, up).LengthSquared < 1e-8) return;
                _camera.SetFreeCamera(new CameraState { Position = new Point3D(p[0], p[1], p[2]), LookDirection = look, UpDirection = up, FieldOfView = fov });
            }
            else if (type is "transform" or "select")
            {
                var slot = command["slot"]!.GetValue<int>();
                if (slot is < 0 or > 4) return;
                if (type == "select") { SlotSelected?.Invoke(this, (Scene3DCharacterSlot)slot); return; }
                var p = ReadVector(command, "position"); var yaw = command["yaw"]!.GetValue<double>(); var scale = command["scale"]!.GetValue<double>();
                if (!double.IsFinite(yaw) || !double.IsFinite(scale) || scale is <= 0 or > 1000) return;
                var state = _characters.GetSlot((Scene3DCharacterSlot)slot);
                if (IsEditing)
                {
                    var sequence = command["clientSequence"]!.GetValue<long>();
                    if (sequence <= _draftClientSequence) return;
                    _draftClientSequence = sequence;
                    if (command["modelYawOffset"]?.GetValue<double>() != state.ModelYawOffset)
                    {
                        // 确认已拒绝的旧变换，向预览重发当前草稿以解除等待。
                        DraftChanged?.Invoke(this, EventArgs.Empty);
                        return;
                    }
                    var revision = _draftRevision;
                    SetDraft(state.Slot, new DraftTransform(p[0], p[1], p[2], yaw - state.ModelYawOffset, scale));
                    if (revision == _draftRevision) DraftChanged?.Invoke(this, EventArgs.Empty);
                }
                else _characters.SetTransform(state.Slot, p[0], p[1], p[2], yaw - state.ModelYawOffset, scale);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or NullReferenceException or FormatException or OverflowException)
        { _logger.LogDebug(ex, "Rejected Scene3D preview edit"); }
    }

}
