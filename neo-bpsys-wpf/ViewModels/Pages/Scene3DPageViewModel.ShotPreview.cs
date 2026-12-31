using System.Text.Json;
using System.IO;
using System.Windows;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Core.Services.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;

namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class Scene3DPageViewModel
{
    private readonly CameraPlaybackService _shotPreview = new();
    private CameraShot? _previewShot;
    private string? _previewSource;
    private bool _previewLoop;
    private string _shotPreviewError = "";
    internal event EventHandler<CameraState>? ObserverCameraRequested;
    private void InitializeShotPreview()
    {
        _shotPreview.FrameUpdated += OnShotPreviewFrame;
        _shotPreview.PlaybackCompleted += OnShotPreviewCompleted;
    }
    /// <summary>编辑模式下是否可以预览选中镜头。</summary>
    public bool CanPreviewShot => _webState?.IsEditing == true && _selectedCameraShot != null;
    /// <summary>私有镜头预览是否正在播放。</summary>
    public bool IsShotPreviewPlaying => _shotPreview.IsPlaying;
    /// <summary>私有预览播放／暂停按钮文字。</summary>
    public string ShotPreviewPlayLabel => ModelText(IsShotPreviewPlaying ? "Scene3DPreviewPause" : "Scene3DPreviewPlay");
    /// <summary>预览配置错误；为空时没有错误。</summary>
    public string ShotPreviewError => _shotPreviewError;
    /// <summary>预览当前时间和完整时长的本地化显示。</summary>
    public string ShotPreviewTimeLabel => string.Format(ModelText("Scene3DPreviewTimeFormat"), _shotPreview.CurrentTimeMs / 1000.0, ShotPreviewDuration / 1000.0);
    /// <summary>当前预览的完整时长（毫秒）。</summary>
    public int ShotPreviewDuration => _shotPreview.Timeline?.TotalDurationMs ?? 0;
    /// <summary>当前预览时间（毫秒）；跳转只移动编辑观察相机。</summary>
    public double ShotPreviewTime
    {
        get => _shotPreview.CurrentTimeMs;
        set
        {
            if (!CanPreviewShot || !double.IsFinite(value) || !EnsureShotPreview()) return;
            _shotPreview.Seek((int)Math.Clamp(value, 0, ShotPreviewDuration));
            RaiseShotPreviewProperties();
        }
    }
    /// <summary>是否在私有预览中循环整个镜头；不修改镜头资源的循环设置。</summary>
    public bool ShotPreviewLoop
    {
        get => _previewLoop;
        set
        {
            _previewLoop = value;
            if (_shotPreview.Timeline is { } timeline) timeline.Loop = value;
            if (_previewShot is { UseKeyframes: true }) _previewShot.KeyframeLoop = value;
            OnPropertyChanged();
        }
    }
    /// <summary>在编辑观察相机中播放或暂停选中镜头，不调用直播播放入口。</summary>
    public void ToggleShotPreview()
    {
        if (!CanPreviewShot || !EnsureShotPreview()) return;
        if (_shotPreview.IsPlaying) _shotPreview.Pause(); else _shotPreview.Play();
        RaiseShotPreviewProperties();
    }
    /// <summary>停止私有镜头预览并将观察视角移回该镜头起点。</summary>
    public void StopShotPreview()
    {
        if (!CanPreviewShot || !EnsureShotPreview()) return;
        _shotPreview.Stop(); RaiseShotPreviewProperties();
    }
    internal void PauseShotPreview()
    {
        _shotPreview.Pause(); RaiseShotPreviewProperties();
    }
    private bool TryShotPreviewSource(out string? source)
    {
        source = null;
        if (_selectedCameraShot == null) return true;
        try
        {
            Scene3DCameraService.ValidateShotNumbers(_selectedCameraShot);
            source = JsonSerializer.Serialize(ShotDto.From(_selectedCameraShot)); return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or JsonException)
        { _shotPreviewError = ModelText("Scene3DShotNumbersInvalid"); return false; }
    }
    private bool EnsureShotPreview()
    {
        if (!CanPreviewShot || _camera == null) return false;
        if (!TryShotPreviewSource(out var source))
        {
            _shotPreview.Load(new CameraTimeline()); _previewShot = null; _previewSource = null;
            RaiseShotPreviewProperties(); return false;
        }
        if (_previewSource == source && _previewShot != null) return true;
        _shotPreview.Pause(); _previewShot = Scene3DCameraService.ShotForDirectPlayback(_selectedCameraShot!); _previewSource = source;
        CameraTimeline timeline;
        try { timeline = Scene3DCameraService.ShotTimeline(_previewShot); _shotPreviewError = ""; }
        catch (OverflowException)
        {
            _shotPreviewError = ModelText("Scene3DPreviewDurationInvalid"); _previewShot = null; _previewSource = null;
            RaiseShotPreviewProperties(); return false;
        }
        _previewLoop = timeline.Loop;
        _shotPreview.Load(timeline); RaiseShotPreviewProperties();
        return true;
    }
    private void InvalidateShotPreview()
    {
        var valid = TryShotPreviewSource(out var source);
        if (valid && CanPreviewShot && _previewSource == source) return;
        _shotPreview.Load(new CameraTimeline()); _previewShot = null; _previewSource = null;
        if (valid) _shotPreviewError = "";
        RaiseShotPreviewProperties();
    }
    private Point3D? PreviewShotTarget(CameraShot shot)
    {
        if (shot.Target == null) return null;
        if (shot.Target == CameraShotTarget.Point) return shot.TargetPoint;
        var slots = _characters!.Slots.Where(slot => shot.Target == CameraShotTarget.Lineup ||
            shot.Target == CameraShotTarget.Survivors && slot.Slot != Scene3DCharacterSlot.Hunter || (int)shot.Target.Value == (int)slot.Slot)
            .Select(slot => _webState!.GetDraft(slot.Slot) ?? new Scene3DWebStateService.DraftTransform(slot.OffsetX, slot.OffsetY, slot.OffsetZ, slot.Yaw, slot.Scale)).ToArray();
        return slots.Length == 0 ? null : new Point3D(slots.Average(slot => slot.X), slots.Average(slot => slot.Y + slot.Scale), slots.Average(slot => slot.Z));
    }
    private void OnShotPreviewFrame(object? sender, CameraState state)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess()) { dispatcher.InvokeAsync(() => OnShotPreviewFrame(sender, state)); return; }
        if (!CanPreviewShot || _previewShot == null || _camera == null) { _shotPreview.Pause(); return; }
        var time = !_previewShot.UseKeyframes && Scene3DCameraService.ShotLoops(_previewShot) ? _shotPreview.ElapsedTimeMs : _shotPreview.CurrentTimeMs;
        ObserverCameraRequested?.Invoke(this, _camera.SampleShot(_previewShot, time, PreviewShotTarget(_previewShot)));
        RaiseShotPreviewProperties();
    }
    private void OnShotPreviewCompleted(object? sender, EventArgs e) => RaiseShotPreviewProperties();
    private void RaiseShotPreviewProperties()
    {
        OnPropertyChanged(nameof(ShotPreviewError)); OnPropertyChanged(nameof(ShotPreviewTimeLabel)); OnPropertyChanged(nameof(CanPreviewShot)); OnPropertyChanged(nameof(IsShotPreviewPlaying)); OnPropertyChanged(nameof(ShotPreviewPlayLabel));
        OnPropertyChanged(nameof(ShotPreviewDuration)); OnPropertyChanged(nameof(ShotPreviewTime)); OnPropertyChanged(nameof(ShotPreviewLoop));
    }
    private void DisposeShotPreview()
    {
        _shotPreview.FrameUpdated -= OnShotPreviewFrame; _shotPreview.PlaybackCompleted -= OnShotPreviewCompleted;
        _shotPreview.Dispose();
    }
}
