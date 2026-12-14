using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace neo_bpsys_wpf.Services.Scene3D;

public sealed partial class Scene3DWebStateService
{
    private Scene3DEntranceSettings? _baselineEntrance;
    private Scene3DEntranceSettings? _draftEntrance;
    private Dictionary<string, Scene3DCharacterService.ClipSelection>? _baselineClips;
    private Dictionary<string, Scene3DCharacterService.ClipSelection>? _draftClips;
    private string? _draftReplayId;
    private long _draftReplayStartedAt;
    private bool _draftReplayModelsReady;
    private Dictionary<Scene3DCharacterSlot, long>? _draftReplayTargets;
    internal Scene3DEntranceSettings? EntranceDraft => _draftEntrance;
    private void BeginCharacterAnimationDraft()
    {
        _baselineEntrance = _draftEntrance = _characters.EntranceSettings;
        _baselineClips = _characters.CaptureClipSelections(); _draftClips = new(_baselineClips, StringComparer.Ordinal);
        _draftReplayId = null; _draftReplayTargets = null; _draftReplayStartedAt = 0; _draftReplayModelsReady = false;
    }
    internal void SetEntranceDraft(Scene3DEntranceSettings settings)
    {
        if (!IsEditing || settings.DurationMs is < 100 or > 30000 || !Enum.IsDefined(settings.Effect) || !Enum.IsDefined(settings.Easing)) return;
        if (settings == _draftEntrance) return;
        _draftEntrance = settings; NotifyDraftChanged();
    }
    internal (int Idle, int Entrance) EditedAnimationClips(Scene3DCharacterSlot slot)
    {
        var state = _characters.GetSlot(slot);
        if (!IsEditing || _draftClips == null || !_draftClips.TryGetValue(Scene3DCharacterService.ClipSelectionKey(state), out var selection))
            return (state.AnimationClipIndex, state.EntranceClipIndex);
        return (Scene3DCharacterService.ResolveClip(state.AnimationClips, selection.IdleName, selection.IdleIndex, 0),
            Scene3DCharacterService.ResolveClip(state.AnimationClips, selection.EntranceName, selection.EntranceIndex, -1));
    }
    internal void SetAnimationClipsDraft(Scene3DCharacterSlot slot, int idle, int entrance)
    {
        var state = _characters.GetSlot(slot);
        if (_draftClips == null || idle < 0 || idle >= state.AnimationClips.Count || entrance < -1 || entrance >= state.AnimationClips.Count) return;
        _draftClips[Scene3DCharacterService.ClipSelectionKey(state)] = new(idle, entrance, state.AnimationClips[idle], entrance < 0 ? null : state.AnimationClips[entrance]);
        NotifyDraftChanged();
    }
    private sealed record CharacterAnimationCommit(bool Entrance, Dictionary<string, Scene3DCharacterService.ClipSelection>? Clips);
    private CharacterAnimationCommit PrepareCharacterAnimationCommit(Dictionary<string, string> files)
    {
        var changedEntrance = _draftEntrance != _baselineEntrance;
        if (changedEntrance)
        {
            if (_characters.EntranceSettings != _baselineEntrance) throw new InvalidDataException("Entrance settings changed outside the editor.");
            files.Add("entrance.json", JsonSerializer.Serialize(_draftEntrance));
        }
        var current = _characters.CaptureClipSelections();
        var changed = _draftClips!.Where(item => !_baselineClips!.TryGetValue(item.Key, out var old) || old != item.Value).ToArray();
        foreach (var item in changed)
        {
            if (current.GetValueOrDefault(item.Key) != _baselineClips!.GetValueOrDefault(item.Key))
                throw new InvalidDataException("Animation clip settings changed outside the editor.");
            current[item.Key] = item.Value;
        }
        if (changed.Length > 0) files.Add("character_animations.json", JsonSerializer.Serialize(current));
        return new(changedEntrance, changed.Length > 0 ? current : null);
    }
    private JsonArray? PreviewCharacterAnimations() => !IsEditing ? null : new(_characters.Slots.Select(state =>
    {
        var clips = EditedAnimationClips(state.Slot);
        return (JsonNode)new JsonObject { ["slot"] = (int)state.Slot, ["generation"] = state.ModelGeneration,
            ["idle"] = clips.Idle, ["entrance"] = clips.Entrance };
    }).ToArray());
    private JsonNode? PreviewEntranceSettings() => !IsEditing || _draftEntrance == null ? null : Node(new
    {
        effect = _draftEntrance.Effect.ToString(), duration = _draftEntrance.DurationMs,
        easing = _draftEntrance.Easing.ToString(), playAnimation = _draftEntrance.PlayCharacterAnimation
    });
    private JsonObject? PreviewEntranceReplay() => !IsEditing || _draftReplayId == null ? null : new()
    {
        ["eventId"] = _draftReplayId, ["startedAt"] = _draftReplayStartedAt,
        ["targets"] = new JsonArray((_draftReplayTargets ?? []).Select(item => (JsonNode)new JsonObject { ["slot"] = (int)item.Key, ["generation"] = item.Value }).ToArray())
    };
    private void ReplayDraftEntrance()
    {
        _draftReplayId = Guid.NewGuid().ToString("N"); _draftReplayStartedAt = 0; _draftReplayModelsReady = false;
        _draftReplayTargets = _characters.Slots.Where(state => state.ModelPath != null).ToDictionary(state => state.Slot, state => state.ModelGeneration);
        NotifyDraftChanged();
    }
    internal void StartDraftEntrance(string id, long epoch)
    {
        if (!IsEditing || epoch != _editEpoch || id != _draftReplayId || _draftReplayStartedAt != 0) return;
        _draftReplayModelsReady = true;
        StartPendingDraftEntrance();
    }
    private void StartPendingDraftEntrance()
    {
        if (!IsEditing || !_draftReplayModelsReady || _draftReplayStartedAt != 0) return;
        if ((_draftReplayTargets ?? []).Any(item =>
            _characters.GetSlot(item.Key) is { } state && state.ModelGeneration == item.Value && state.ModelPath != null && !state.AnimationMetadataReady)) return;
        _draftReplayStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 150;
        NotifyDraftChanged();
    }
    private void ClearCharacterAnimationDraft()
    {
        _baselineEntrance = _draftEntrance = null; _baselineClips = _draftClips = null;
        _draftReplayId = null; _draftReplayTargets = null; _draftReplayStartedAt = 0; _draftReplayModelsReady = false;
    }
}
