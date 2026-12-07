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
        if (SelectedProvider == SmartBpOcrProviderKind.Paddle)
        {
            if (!_paddle.IsReady)
            {
                _logger.LogWarning("Selected OCR provider Paddle is not ready; recognition was not downgraded.");
                return null;
            }
            var text = _paddle.RecognizeText(img);
            _lastUsedProvider = SmartBpOcrProviderKind.Paddle;
            return text;
        }
        var result = RecognizeTextLines(img);
        return string.IsNullOrWhiteSpace(result.FullText) ? null : result.FullText;
    }

    /// <inheritdoc />
    public OcrTextBlockResult RecognizeTextLines(Mat img)
    {
        var provider = _selector.GetSelectedProvider();
        if (!provider.IsReady)
        {
            _logger.LogWarning("Selected OCR provider {Provider} is not ready; recognition was not downgraded.", provider.Kind);
            return new([], string.Empty, provider.Kind.ToString());
        }
        var result = provider.RecognizeTextLines(img, new OcrRecognitionOptions
        {
            Psm = _selector.Settings.TesseractDefaultPsm,
            UsePreprocessingVariants = true
        });
        _lastUsedProvider = provider.Kind;
        return result;
    }

    /// <inheritdoc />
    public OcrSingleTextResult? RecognizeSingleText(Mat img, OcrRecognitionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(img);
        if (img.Empty())
            return null;

        var provider = _selector.GetSelectedProvider();
        if (!provider.IsReady)
        {
            _logger.LogWarning("Selected OCR provider {Provider} is not ready; single-text recognition was not downgraded.", provider.Kind);
            return null;
        }

        if (provider.Kind == SmartBpOcrProviderKind.Paddle)
        {
            var single = _paddle.RecognizeSingleText(img);
            _lastUsedProvider = provider.Kind;
            return single;
        }

        options ??= new OcrRecognitionOptions
        {
            Psm = 10,
            PreferChinese = false,
            PreferEnglish = false,
            UsePreprocessingVariants = false
        };
        var result = provider.RecognizeTextLines(img, options);
        _lastUsedProvider = provider.Kind;
        var best = result.Lines.OrderByDescending(line => line.Confidence).FirstOrDefault();
        return best == null
            ? null
            : new OcrSingleTextResult(best.Text, best.Confidence, best.Provider ?? provider.Kind.ToString());
    }
}

/// <summary>选择唯一一个已配置的 OCR Provider，不做自动降级。</summary>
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

    /// <summary>获取当前选中的Provider，且绝不替换为其他Provider。</summary>
    /// <returns>用户显式选择的 OCR Provider。</returns>
    public IOcrProvider GetSelectedProvider() => _providers.TryGetValue(SelectedProvider, out var provider)
        ? provider
        : throw new InvalidOperationException($"OCR provider {SelectedProvider} is not registered.");
}
