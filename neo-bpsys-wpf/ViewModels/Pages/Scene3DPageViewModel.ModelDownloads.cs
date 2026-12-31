using System.Globalization;
using System.Windows.Threading;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Services.Scene3D;

namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class Scene3DPageViewModel
{
    private readonly Scene3DCharacterDownloadService? _modelDownloader;
    private CancellationTokenSource? _modelDownloadCancellation;
    private bool _isDownloadingModels;
    private string _modelDownloadStatus = "";
    private double _modelDownloadPercentage;
    private bool _hasModelDownloadFailures;
    private string _modelDownloadErrorDetails = "";

    /// <summary>是否正在下载或提交角色资源。</summary>
    public bool IsDownloadingModels => _isDownloadingModels;

    /// <summary>是否允许发起模型下载。</summary>
    public bool CanDownloadModels => !_isDownloadingModels;
    /// <summary>根据本次结果显示下载、更新或重试操作。</summary>
    public string ModelDownloadAction => ModelText(_hasModelDownloadFailures ? "Scene3DRetryModels" :
        _catalog?.All.Any(e => e.IsDownloaded) == true ? "Scene3DUpdateModels" : "Scene3DDownloadModels");
    /// <summary>已下载角色数与本版本资源清单总数。</summary>
    public string ModelCountText => string.Format(CultureInfo.CurrentCulture, ModelText("Scene3DModelCount"),
        _catalog?.All.Count(e => e.IsDownloaded) ?? 0, _catalog?.All.Count ?? 0);

    /// <summary>已完成角色占本次下载目录的百分比。</summary>
    public double ModelDownloadPercentage => _modelDownloadPercentage;

    /// <summary>角色数量、当前传输容量及下载结果。</summary>
    public string ModelDownloadStatus => _modelDownloadStatus;

    /// <summary>下载错误的详细原因，供状态提示使用。</summary>
    public string ModelDownloadErrorDetails => _modelDownloadErrorDetails;

    private static string ModelText(string key) =>
        I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, key);

    /// <summary>从官方角色源下载并安装角色，随后刷新角色目录和 BP 阵容。</summary>
    /// <returns>本次操作完成的任务；取消、网络错误和文件错误由调用方呈现。</returns>
    public async Task DownloadModelsAsync()
    {
        if (_modelDownloader == null || _isDownloadingModels || _disposed) return;
        using var cancellation = new CancellationTokenSource();
        _modelDownloadCancellation = cancellation;
        _isDownloadingModels = true;
        _modelDownloadPercentage = 0;
        _modelDownloadErrorDetails = "";
        _modelDownloadStatus = ModelText("Scene3DPreparingDownload");
        RefreshModelDownloadState();
        var progress = new LatestModelProgress();
        var lastCompleted = -1;
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        timer.Tick += (_, _) =>
        {
            var p = progress.Take();
            if (p == null || _disposed || !ReferenceEquals(_modelDownloadCancellation, cancellation)) return;
            _modelDownloadPercentage = p.Total > 0 ? p.Completed * 100d / p.Total : 0;
            _modelDownloadStatus = p.FileProgress is { } file
                ? string.Format(CultureInfo.CurrentCulture, ModelText("Scene3DDownloadFileProgress"),
                    p.Completed, p.Total, p.CharacterName, file.BytesReceived / 1048576d, file.BytesPerSecond / 1048576d)
                : string.Format(CultureInfo.CurrentCulture, ModelText("Scene3DDownloadCountProgress"),
                    p.Completed, p.Total, p.CharacterName);
            OnPropertyChanged(nameof(ModelDownloadPercentage));
            OnPropertyChanged(nameof(ModelDownloadStatus));
            if (p.Completed != lastCompleted)
            {
                lastCompleted = p.Completed;
                OnPropertyChanged(nameof(ModelCountText));
            }
        };
        timer.Start();
        try
        {
            var result = await _modelDownloader.DownloadAsync(progress, cancellation.Token);
            _hasModelDownloadFailures = result.Failures.Count > 0;
            if (_disposed) return;
            _modelDownloadPercentage = 100;
            _modelDownloadStatus = _hasModelDownloadFailures
                ? string.Format(ModelText("Scene3DDownloadPartialFailure"), result.Failures.Count)
                : ModelText("Scene3DDownloadCompleted");
            _modelDownloadErrorDetails = string.Join("\n", result.Failures.Select(f =>
                $"{_catalog!.All.First(e => e.CacheKey == f.Key).DisplayName}: {f.Value}"));
        }
        catch (OperationCanceledException)
        {
            _modelDownloadStatus = ModelText("Scene3DDownloadCancelled");
        }
        catch
        {
            _hasModelDownloadFailures = true;
            _modelDownloadStatus = ModelText("Scene3DDownloadFailed");
            throw;
        }
        finally
        {
            timer.Stop();
            _modelDownloadCancellation = null;
            _isDownloadingModels = false;
            if (!_disposed)
            {
                ReloadCharacterModels();
                RefreshModelDownloadState();
            }
        }
    }

    private sealed class LatestModelProgress : IProgress<Scene3DDownloadProgress>
    {
        private Scene3DDownloadProgress? _latest;

        public void Report(Scene3DDownloadProgress value) => Interlocked.Exchange(ref _latest, value);
        public Scene3DDownloadProgress? Take() => Interlocked.Exchange(ref _latest, null);
    }

    /// <summary>取消当前角色下载；已完成角色保留，未发布的临时文件清理。</summary>
    public void CancelModelDownload() => _modelDownloadCancellation?.Cancel();

    private void RefreshModelDownloadState()
    {
        RefreshScene3DSetupState();
        OnPropertyChanged(nameof(IsDownloadingModels));
        OnPropertyChanged(nameof(ModelDownloadAction));
        OnPropertyChanged(nameof(ModelCountText));
        OnPropertyChanged(nameof(ModelDownloadPercentage));
        OnPropertyChanged(nameof(ModelDownloadStatus));
        OnPropertyChanged(nameof(ModelDownloadErrorDetails));
    }
}
