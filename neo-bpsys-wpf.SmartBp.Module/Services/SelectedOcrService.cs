using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.SmartBp.Module.Abstractions;
using neo_bpsys_wpf.SmartBp.Module.Models.Recognition;
using OpenCvSharp;
using System;

namespace neo_bpsys_wpf.Services;

/// <summary>
/// 保留旧版 OCR 服务契约，同时把识别请求路由到用户显式选择的Provider。
/// </summary>
public sealed class OcrService : IOcrService
{
    private readonly PaddleOcrProvider _paddle;
    private readonly TesseractOcrProvider _tesseract;
    private readonly RapidOcrNetProvider _rapid;
    private readonly IRapidOcrModelAssetManager _rapidAssets;
    private readonly SmartBpOcrProviderSelector _selector;
    private readonly ILogger<OcrService> _logger;
    private readonly ConcurrentDictionary<SmartBpOcrProviderKind, DateTimeOffset> _failedUntil = new();
    private readonly ConcurrentDictionary<SmartBpOcrProviderKind, (bool Ready, DateTimeOffset ExpiresAt)> _readinessCache = new();
    private readonly ConcurrentDictionary<string, byte> _reportedStates = new(StringComparer.Ordinal);
    private SmartBpOcrProviderKind? _lastUsedProvider;

    /// <summary>初始化基于已选Provider的 OCR 外观服务。</summary>
    /// <param name="paddle">Paddle OCR Provider。</param>
    /// <param name="tesseract">Tesseract OCR Provider。</param>
    /// <param name="rapid">RapidOCR Provider。</param>
    /// <param name="rapidAssets">RapidOCR 托管模型资产管理器。</param>
    /// <param name="selector">已配置的Provider选择器。</param>
    /// <param name="logger">日志记录器。</param>
    public OcrService(
        PaddleOcrProvider paddle,
        TesseractOcrProvider tesseract,
        RapidOcrNetProvider rapid,
        IRapidOcrModelAssetManager rapidAssets,
        SmartBpOcrProviderSelector selector,
        ILogger<OcrService> logger)
    {
        _paddle = paddle;
        _tesseract = tesseract;
        _rapid = rapid;
        _rapidAssets = rapidAssets;
        _selector = selector;
        _logger = logger;
    }

    /// <inheritdoc />
    public SmartBpOcrProviderKind SelectedProvider => _selector.SelectedProvider;

    /// <inheritdoc />
    public SmartBpOcrProviderKind? LastUsedProvider => _lastUsedProvider;

    /// <inheritdoc />
    public string? CurrentOcrModelKey => _paddle.CurrentOcrModelKey;
    /// <inheritdoc />
    public bool IsDownloading => _paddle.IsDownloading;
    /// <inheritdoc />
    public bool IsDownloadPaused => _paddle.IsDownloadPaused;
    /// <inheritdoc />
    public double? DownloadProgress => _paddle.DownloadProgress;
    /// <inheritdoc />
    public string DownloadStatusText => _paddle.DownloadStatusText;

    /// <inheritdoc />
    public event EventHandler? DownloadStateChanged
    {
        add => _paddle.DownloadStateChanged += value;
        remove => _paddle.DownloadStateChanged -= value;
    }

    /// <inheritdoc />
    public bool IsModelLoading => _paddle.IsModelLoading;

    /// <inheritdoc />
    public event EventHandler? ModelLoadStateChanged
    {
        add => _paddle.ModelLoadStateChanged += value;
        remove => _paddle.ModelLoadStateChanged -= value;
    }

    /// <inheritdoc />
    public void StartLoadingPreferredModel() => _paddle.StartLoadingPreferredModel();

    /// <inheritdoc />
    public SmartBpOcrProviderStatus GetProviderStatus(SmartBpOcrProviderKind kind)
    {
        try
        {
            if (kind == SmartBpOcrProviderKind.Paddle)
            {
                var ready = _paddle.IsReady;
                var runtime = _paddle.RuntimeState;
                var details = ready ? "ready" : runtime.RuntimeLoadError ?? "Paddle model or runtime is not ready.";
                return new(kind, ready, runtime.LoadedNativeModulePath, details);
            }
            if (kind == SmartBpOcrProviderKind.Rapid)
            {
                var status = _rapidAssets.GetStatusAsync().GetAwaiter().GetResult();
                var runtimeReady = status.IsInstalled && _rapid.IsReady;
                var details = $"profile={status.ProfileId}; directory={status.ModelDirectory}; missing=[{string.Join(", ", status.MissingFiles)}]; fallback={status.IsUsingFallback}; installedVersion={status.InstalledVersion ?? "unknown"}; latestVersion={status.LatestVersion ?? "unknown"}; update={status.HasUpdate}";
                if (!runtimeReady && !string.IsNullOrWhiteSpace(_rapid.InitializationError)) details += $"; runtime={_rapid.InitializationError}";
                return new(kind, runtimeReady, status.ModelDirectory, details);
            }
            var missing = _tesseract.GetMissingLanguages();
            var tesseractReady = _tesseract.IsReady;
            return new(
                kind,
                tesseractReady,
                _tesseract.EffectiveDataPath,
                !_tesseract.IsEnabled ? "disabled" : tesseractReady ? "ready" :
                    _tesseract.InitializationError ?? (missing.Count == 0 ? "native initialization failed" : $"missing or invalid: {string.Join(", ", missing)}"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inspect OCR provider status. Provider={Provider}", kind);
            return new(kind, false, null, ex.Message);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<OcrModelDefinition> GetAvailableModels() => _paddle.GetAvailableModels();
    /// <inheritdoc />
    public bool IsModelInstalled(string modelKey) => _paddle.IsModelInstalled(modelKey);
    /// <inheritdoc />
    public Task DownloadModelAsync(string modelKey, CancellationToken cancellationToken = default) =>
        _paddle.DownloadModelAsync(modelKey, cancellationToken);
    /// <inheritdoc />
    public void CancelDownload() => _paddle.CancelDownload();
    /// <inheritdoc />
    public void PauseDownload() => _paddle.PauseDownload();
    /// <inheritdoc />
    public void ResumeDownload() => _paddle.ResumeDownload();
    /// <inheritdoc />
    public bool TryDeleteModel(string modelKey, out string errorMessage) =>
        _paddle.TryDeleteModel(modelKey, out errorMessage);
    /// <inheritdoc />
    public bool TrySwitchOcrModel(string modelKey, out string errorMessage) =>
        _paddle.TrySwitchOcrModel(modelKey, out errorMessage);

    /// <inheritdoc />
    public string? RecognizeText(Mat img)
    {
        ArgumentNullException.ThrowIfNull(img);
        if (img.Empty()) return null;
        if (SelectedProvider == SmartBpOcrProviderKind.Paddle && IsProviderReady(_paddle))
        {
            try
            {
                var paddleResult = _paddle.RecognizeText(img);
                RecordProviderUsed(SmartBpOcrProviderKind.Paddle);
                return paddleResult;
            }
            catch (Exception ex)
            {
                MarkProviderFailed(_paddle, ex);
            }
        }
        var result = RecognizeTextLines(img);
        return string.IsNullOrWhiteSpace(result.FullText) ? null : result.FullText;
    }

    /// <inheritdoc />
    public OcrTextBlockResult RecognizeTextLines(Mat img)
    {
        ArgumentNullException.ThrowIfNull(img);
        if (img.Empty()) return OcrTextBlockResult.Empty;
        var options = new OcrRecognitionOptions
        {
            Psm = _selector.Settings.TesseractDefaultPsm,
            UsePreprocessingVariants = true
        };
        return RecognizeWithFallback(img, options, singleTextOnly: false)?.BlockResult ??
               new OcrTextBlockResult([], string.Empty, "Unavailable");
    }

    /// <inheritdoc />
    public OcrSingleTextResult? RecognizeSingleText(Mat img, OcrRecognitionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(img);
        if (img.Empty())
            return null;

        options ??= new OcrRecognitionOptions
        {
            Psm = 10,
            PreferChinese = false,
            PreferEnglish = false,
            UsePreprocessingVariants = false
        };
        return RecognizeWithFallback(img, options, singleTextOnly: true)?.SingleResult;
    }

    private ProviderRecognition? RecognizeWithFallback(Mat img, OcrRecognitionOptions options, bool singleTextOnly)
    {
        foreach (var provider in _selector.GetProviderOrder())
        {
            if (IsCoolingDown(provider.Kind))
                continue;
            if (!IsProviderReady(provider))
            {
                ReportStateOnce($"not-ready:{_selector.SelectedProvider}:{provider.Kind}",
                    "OCR provider is not ready; checking the next enabled provider. Preferred={Preferred}, Provider={Provider}",
                    _selector.SelectedProvider,
                    provider.Kind);
                continue;
            }

            try
            {
                if (singleTextOnly && provider.Kind == SmartBpOcrProviderKind.Paddle)
                {
                    var single = _paddle.RecognizeSingleText(img);
                    RecordProviderUsed(provider.Kind);
                    return new(null, single);
                }

                var raw = provider.RecognizeTextLines(img, options);
                var lines = raw.Lines.Select(line => line with { Provider = provider.Kind.ToString() }).ToArray();
                var block = new OcrTextBlockResult(lines, string.Join(Environment.NewLine, lines.Select(line => line.Text)), provider.Kind.ToString());
                var best = lines.OrderByDescending(line => line.Confidence).FirstOrDefault();
                var singleResult = best is null ? null : new OcrSingleTextResult(best.Text, best.Confidence, provider.Kind.ToString());
                RecordProviderUsed(provider.Kind);
                return new(block, singleResult);
            }
            catch (Exception ex)
            {
                MarkProviderFailed(provider, ex);
            }
        }

        ReportStateOnce($"all-unavailable:{_selector.SelectedProvider}",
            "No enabled OCR provider is ready for the current request. Preferred={Preferred}",
            _selector.SelectedProvider);
        return null;
    }

    private bool IsProviderReady(IOcrProvider provider)
    {
        if (IsCoolingDown(provider.Kind))
            return false;
        if (_readinessCache.TryGetValue(provider.Kind, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Ready;
        try
        {
            var ready = provider.IsReady;
            if (!ready && provider.Kind == SmartBpOcrProviderKind.Tesseract &&
                !string.IsNullOrWhiteSpace(_tesseract.InitializationError))
            {
                MarkProviderFailed(provider, new InvalidOperationException(_tesseract.InitializationError));
                return false;
            }
            _readinessCache[provider.Kind] = (ready, DateTimeOffset.UtcNow.AddSeconds(1));
            return ready;
        }
        catch (Exception ex)
        {
            MarkProviderFailed(provider, ex);
            return false;
        }
    }

    private bool IsCoolingDown(SmartBpOcrProviderKind kind) =>
        _failedUntil.TryGetValue(kind, out var until) && until > DateTimeOffset.UtcNow;

    private void MarkProviderFailed(IOcrProvider provider, Exception exception)
    {
        _failedUntil[provider.Kind] = DateTimeOffset.UtcNow.AddSeconds(30);
        _readinessCache[provider.Kind] = (false, DateTimeOffset.UtcNow.AddSeconds(30));
        if (_reportedStates.TryAdd($"failed:{provider.Kind}", 0))
            _logger.LogWarning(exception, "OCR provider failed and entered a 30-second cooldown. Provider={Provider}, Preferred={Preferred}", provider.Kind, _selector.SelectedProvider);
    }

    private void RecordProviderUsed(SmartBpOcrProviderKind kind)
    {
        _failedUntil.TryRemove(kind, out _);
        _readinessCache.TryRemove(kind, out _);
        _reportedStates.Clear();
        if (_lastUsedProvider != kind)
        {
            _lastUsedProvider = kind;
            _logger.LogInformation("OCR recognition provider active. Preferred={Preferred}, Actual={Actual}", _selector.SelectedProvider, kind);
        }
    }

    private void ReportStateOnce(string key, string message, params object?[] values)
    {
        if (_reportedStates.TryAdd(key, 0))
            _logger.LogWarning(message, values);
    }

    private sealed record ProviderRecognition(OcrTextBlockResult? BlockResult, OcrSingleTextResult? SingleResult);
}

/// <summary>按持久化偏好排序可用 Provider；偏好本身不会因临时回退而改变。</summary>
public sealed class SmartBpOcrProviderSelector
{
    private readonly IReadOnlyDictionary<SmartBpOcrProviderKind, IOcrProvider> _providers;
    private readonly ISmartBpRecognitionSettingsService _settings;

    /// <summary>初始化 OCR Provider选择器。</summary>
    /// <param name="providers">已注册的 OCR Provider集合。</param>
    /// <param name="settings">识别设置服务。</param>
    public SmartBpOcrProviderSelector(
        IEnumerable<IOcrProvider> providers,
        ISmartBpRecognitionSettingsService settings)
    {
        _providers = providers.ToDictionary(provider => provider.Kind);
        _settings = settings;
    }

    /// <summary>获取当前识别设置。</summary>
    public SmartBpRecognitionSettings Settings => _settings.Settings;

    /// <summary>获取当前选中的Provider类型。</summary>
    public SmartBpOcrProviderKind SelectedProvider => Settings.OcrProviderMode switch
    {
        SmartBpOcrProviderMode.Tesseract => SmartBpOcrProviderKind.Tesseract,
        SmartBpOcrProviderMode.Rapid => SmartBpOcrProviderKind.Rapid,
        _ => SmartBpOcrProviderKind.Paddle
    };

    /// <summary>获取用户偏好对应的 Provider。</summary>
    /// <returns>用户显式选择的 OCR Provider。</returns>
    public IOcrProvider GetSelectedProvider() => _providers.TryGetValue(SelectedProvider, out var provider)
        ? provider
        : throw new InvalidOperationException($"OCR provider {SelectedProvider} is not registered.");

    /// <summary>获取以用户偏好开头的可用性检查顺序。</summary>
    /// <returns>偏好 Provider 在前、其他已注册 Provider 随后的稳定顺序。</returns>
    public IReadOnlyList<IOcrProvider> GetProviderOrder()
    {
        var order = new[] { SelectedProvider, SmartBpOcrProviderKind.Paddle, SmartBpOcrProviderKind.Rapid, SmartBpOcrProviderKind.Tesseract }
            .Distinct()
            .Where(_providers.ContainsKey)
            .Select(kind => _providers[kind])
            .ToArray();
        return order;
    }
}
