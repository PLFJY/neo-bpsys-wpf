using Microsoft.Extensions.Logging;
using System.IO;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.SmartBp.Module.Abstractions;
using OpenCvSharp;
using Tesseract;
using TesseractRect = Tesseract.Rect;
using OpenCvRect = OpenCvSharp.Rect;

namespace neo_bpsys_wpf.Services;

/// <summary>使用本地安装的 Tesseract 运行时识别带位置的文本。</summary>
public sealed class TesseractOcrProvider : IOcrProvider, IDisposable
{
    private readonly ISmartBpRecognitionSettingsService _settingsService;
    private readonly ISmartBpModuleStorageProvider _storage;
    private readonly ILogger<TesseractOcrProvider> _logger;
    private readonly Lock _engineLock = new();
    private TesseractEngine? _engine;
    private string? _engineKey;
    private string? _initializationError;
    private string? _lastReportedInitializationError;

    /// <summary>初始化 Tesseract OCR Provider。</summary>
    /// <param name="settingsService">识别设置服务。</param>
    /// <param name="storage">SmartBP 模块存储Provider。</param>
    /// <param name="logger">日志记录器。</param>
    public TesseractOcrProvider(
        ISmartBpRecognitionSettingsService settingsService,
        ISmartBpModuleStorageProvider storage,
        ILogger<TesseractOcrProvider> logger)
    {
        _settingsService = settingsService;
        _storage = storage;
        _logger = logger;
        // Tesseract 自行加载 native DLL，不经过 ALC 的 P/Invoke 解析器。
        // 传模块根目录，由其追加 x64；不能依赖宿主目录或当前工作目录。
        TesseractEnviornment.CustomSearchPath = Path.GetFullPath(storage.ModuleRoot);
    }

    /// <inheritdoc />
    public SmartBpOcrProviderKind Kind => SmartBpOcrProviderKind.Tesseract;

    /// <summary>获取当前生效的 tessdata 目录。</summary>
    public string EffectiveDataPath
    {
        get
        {
            return _storage.TesseractDataRoot;
        }
    }

    /// <inheritdoc />
    public bool IsReady
    {
        get
        {
            if (!IsEnabled) return false;
            var missing = GetMissingLanguages();
            if (missing.Count != 0)
            {
                _initializationError = $"Missing or invalid traineddata: {string.Join(", ", missing)}";
                return false;
            }

            lock (_engineLock)
            {
                try
                {
                    _ = GetOrCreateEngineUnsafe();
                    _initializationError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    _initializationError = ex.Message;
                    if (!string.Equals(_lastReportedInitializationError, ex.Message, StringComparison.Ordinal))
                    {
                        _lastReportedInitializationError = ex.Message;
                        _logger.LogError(ex, "Tesseract native runtime or language data initialization failed. DataPath={DataPath}", EffectiveDataPath);
                    }
                    return false;
                }
            }
        }
    }

    /// <summary>获取最近一次 Tesseract Runtime 或语言数据初始化错误。</summary>
    internal string? InitializationError => _initializationError;

    /// <summary>获取识别设置中是否启用了 Tesseract。</summary>
    public bool IsEnabled => _settingsService.Settings.EnableTesseractOcr;

    /// <summary>获取已配置但尚未安装的语言数据文件。</summary>
    /// <returns>缺失的语言标识列表。</returns>
    public IReadOnlyList<string> GetMissingLanguages() => ParseLanguages(_settingsService.Settings.TesseractLanguages)
        .Where(language => !IsLanguageDataFileUsable(Path.Combine(EffectiveDataPath, $"{language}.traineddata")))
        .ToArray();

    /// <inheritdoc />
    public OcrTextBlockResult RecognizeTextLines(Mat img, OcrRecognitionOptions? options = null)
    {
        if (img.Empty())
            return new([], string.Empty, "Tesseract");
        if (!IsReady)
        {
            _logger.LogWarning(
                "Tesseract is not ready. dataPath={DataPath}; missing=[{Missing}]",
                EffectiveDataPath, string.Join(",", GetMissingLanguages()));
            return new([], string.Empty, "Tesseract");
        }

        options ??= new OcrRecognitionOptions { Psm = _settingsService.Settings.TesseractDefaultPsm };
        var maxVariants = options.UsePreprocessingVariants
            ? Math.Clamp(_settingsService.Settings.TesseractMaxPreprocessVariants, 1, 3)
            : 1;
        var allLines = new List<OcrTextLine>();
        try
        {
            lock (_engineLock)
            {
                var engine = GetOrCreateEngineUnsafe();
                var variants = CreateVariants(img);
                try
                {
                    foreach (var variant in variants.Take(maxVariants))
                    {
                        try
                        {
                            allLines.AddRange(RecognizeVariant(engine, variant, img.Width, img.Height, options.Psm));
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Tesseract variant {Variant} failed.", variant.Name);
                            RebuildEngineUnsafe();
                            engine = GetOrCreateEngineUnsafe();
                        }
                    }
                }
                finally
                {
                    foreach (var variant in variants)
                        variant.Image.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            _initializationError = ex.Message;
            _logger.LogError(ex, "Tesseract recognition failed.");
            throw new InvalidOperationException($"Tesseract recognition is unavailable: {ex.Message}", ex);
        }

        var lines = MergeVariantLines(allLines);
        return new(lines, string.Join(Environment.NewLine, lines.Select(line => line.Text)), "Tesseract");
    }

    /// <summary>释放缓存的原生 OCR 引擎。</summary>
    public void Dispose()
    {
        lock (_engineLock)
        {
            _engine?.Dispose();
            _engine = null;
            _engineKey = null;
            _initializationError = null;
        }
    }

    private TesseractEngine GetOrCreateEngineUnsafe()
    {
        var languages = NormalizeLanguageExpression(_settingsService.Settings.TesseractLanguages);
        var key = $"{EffectiveDataPath}|{languages}";
        if (_engine != null && string.Equals(_engineKey, key, StringComparison.Ordinal))
            return _engine;
        _engine?.Dispose();
        _engine = null;
        _engineKey = null;
        var engine = new TesseractEngine(EffectiveDataPath, languages, EngineMode.Default);
        _engine = engine;
        _engineKey = key;
        _initializationError = null;
        return _engine;
    }

    private void RebuildEngineUnsafe()
    {
        _engine?.Dispose();
        _engine = null;
        _engineKey = null;
    }

    private IReadOnlyList<OcrTextLine> RecognizeVariant(
        TesseractEngine engine,
        TesseractVariant variant,
        int inputWidth,
        int inputHeight,
        int psm)
    {
        Cv2.ImEncode(".png", variant.Image, out var bytes);
        using var pix = Pix.LoadFromMemory(bytes);
        using var page = engine.Process(pix, ToPageSegMode(psm));
        using var iterator = page.GetIterator();
        var lines = new List<OcrTextLine>();
        iterator.Begin();
        do
        {
            var text = iterator.GetText(PageIteratorLevel.TextLine)?.Trim();
            if (string.IsNullOrWhiteSpace(text) ||
                !iterator.TryGetBoundingBox(PageIteratorLevel.TextLine, out TesseractRect tesseractBox))
                continue;
            var mapped = TesseractCoordinateMapper.MapToOriginal(
                new OpenCvRect(tesseractBox.X1, tesseractBox.Y1, tesseractBox.Width, tesseractBox.Height),
                variant.ScaleX, variant.ScaleY, inputWidth, inputHeight);
            var centerX = mapped.X + mapped.Width / 2d;
            var centerY = mapped.Y + mapped.Height / 2d;
            var confidence = Math.Clamp(iterator.GetConfidence(PageIteratorLevel.TextLine) / 100d, 0, 1);
            _logger.LogDebug(
                "provider=Tesseract; variant={Variant}; input={Width}x{Height}; line bbox={Box}; center={CenterX:0.0},{CenterY:0.0}; confidence={Confidence:0.00}",
                variant.Name, inputWidth, inputHeight, mapped, centerX, centerY, confidence);
            lines.Add(new(text, confidence, mapped, centerX, centerY, "Tesseract"));
        } while (iterator.Next(PageIteratorLevel.TextLine));
        return lines;
    }

    private static IReadOnlyList<TesseractVariant> CreateVariants(Mat input)
    {
        var original = new Mat();
        if (input.Channels() == 4)
            Cv2.CvtColor(input, original, ColorConversionCodes.BGRA2BGR);
        else if (input.Channels() == 1)
            Cv2.CvtColor(input, original, ColorConversionCodes.GRAY2BGR);
        else
            input.CopyTo(original);

        using var gray = new Mat();
        Cv2.CvtColor(original, gray, ColorConversionCodes.BGR2GRAY);
        using var enlargedGray = new Mat();
        Cv2.Resize(gray, enlargedGray, new Size(), 3, 3, InterpolationFlags.Cubic);
        var claheImage = new Mat();
        using (var clahe = Cv2.CreateCLAHE(2, new Size(8, 8)))
            clahe.Apply(enlargedGray, claheImage);

        var threshold = new Mat();
        var thresholdType = Cv2.Mean(enlargedGray).Val0 < 110
            ? ThresholdTypes.BinaryInv
            : ThresholdTypes.Binary;
        Cv2.AdaptiveThreshold(
            enlargedGray, threshold, 255, AdaptiveThresholdTypes.GaussianC,
            thresholdType, 31, 7);
        return
        [
            new("original", original, 1, 1),
            new("upscale-clahe", claheImage, 3, 3),
            new("upscale-adaptive", threshold, 3, 3)
        ];
    }

    private static IReadOnlyList<OcrTextLine> MergeVariantLines(IEnumerable<OcrTextLine> source)
    {
        var merged = new List<OcrTextLine>();
        foreach (var line in source.OrderByDescending(item => item.Confidence))
        {
            var duplicate = merged.Any(existing =>
                string.Equals(Normalize(existing.Text), Normalize(line.Text), StringComparison.Ordinal) &&
                IntersectionOverUnion(existing.BoundingBox, line.BoundingBox) >= .45);
            if (!duplicate)
                merged.Add(line);
        }
        return merged.OrderBy(line => line.CenterY).ThenBy(line => line.CenterX).ToArray();
    }

    private static double IntersectionOverUnion(OpenCvRect left, OpenCvRect right)
    {
        var intersection = left & right;
        if (intersection.Width <= 0 || intersection.Height <= 0)
            return 0;
        var intersectionArea = intersection.Width * intersection.Height;
        var unionArea = left.Width * left.Height + right.Width * right.Height - intersectionArea;
        return unionArea <= 0 ? 0 : intersectionArea / (double)unionArea;
    }

    private static string Normalize(string value) =>
        string.Concat(value.Normalize().Where(character => !char.IsWhiteSpace(character) && !char.IsPunctuation(character)));

    private static PageSegMode ToPageSegMode(int psm) =>
        Enum.IsDefined(typeof(PageSegMode), psm) && psm >= 0 && psm < (int)PageSegMode.Count
            ? (PageSegMode)psm
            : PageSegMode.SingleBlock;

    private static IReadOnlyList<string> ParseLanguages(string? languages) =>
        (string.IsNullOrWhiteSpace(languages) ? "chi_sim+eng" : languages)
        .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(IsSafeLanguageName)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .DefaultIfEmpty("chi_sim+eng")
        .ToArray();

    private static bool IsSafeLanguageName(string language) =>
        language.Length <= 64
        && language.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static string NormalizeLanguageExpression(string? languages) => string.Join('+', ParseLanguages(languages));

    private static bool IsLanguageDataFileUsable(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length >= 1024; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private sealed record TesseractVariant(string Name, Mat Image, double ScaleX, double ScaleY);
}

/// <summary>将 Tesseract 预处理变体坐标映射回原始输入图像。</summary>
internal static class TesseractCoordinateMapper
{
    /// <summary>映射并裁剪变体本地坐标矩形。</summary>
    internal static OpenCvRect MapToOriginal(OpenCvRect box, double scaleX, double scaleY, int width, int height)
    {
        var left = Math.Clamp((int)Math.Floor(box.Left / scaleX), 0, width);
        var top = Math.Clamp((int)Math.Floor(box.Top / scaleY), 0, height);
        var right = Math.Clamp((int)Math.Ceiling(box.Right / scaleX), left, width);
        var bottom = Math.Clamp((int)Math.Ceiling(box.Bottom / scaleY), top, height);
        return new OpenCvRect(left, top, right - left, bottom - top);
    }
}
