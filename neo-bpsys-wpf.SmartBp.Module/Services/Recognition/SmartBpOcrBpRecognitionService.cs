using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.SmartBp.Module.Abstractions;
using neo_bpsys_wpf.SmartBp.Module.Models.Recognition;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;

namespace neo_bpsys_wpf.SmartBp.Module.Services.Recognition;

internal sealed class SmartBpOcrBpRecognitionService(
    IOcrService ocr,
    ISmartBpRecognitionFrameCropper cropper,
    ISmartBpOcrContactSheetBuilder contactSheetBuilder,
    ISmartBpRecognitionSettingsService settings,
    ISmartBpBusinessStateMerger merger,
    SmartBpOcrRegionParser parser,
    ISmartBpLifecycleStatusDetector lifecycleDetector) : ISmartBpOcrBpRecognitionService
{
    public async Task<SmartBpOcrRecognitionResult> RecognizeAsync(
        BitmapSource frame,
        SmartBpOcrRecognitionRequest request,
        CancellationToken cancellationToken = default)
    {
        var diagnostics = new List<string>();
        diagnostics.Add($"OCR provider preferred: {ocr.SelectedProvider}; actual=pending; fallback=pending.");
        var requestedRegions = BuildRequestedRegions(request);
        var regionTexts = settings.Settings.UseOcrContactSheet
            ? await RecognizeContactSheetAsync(frame, requestedRegions, diagnostics, cancellationToken).ConfigureAwait(false)
            : await RecognizePerRegionAsync(frame, requestedRegions, diagnostics, cancellationToken).ConfigureAwait(false);
        var providersUsed = regionTexts
            .SelectMany(item => item.Lines.Select(line => line.Provider).Append(item.Provider))
            .Where(provider => !string.IsNullOrWhiteSpace(provider))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var actualProviders = providersUsed.Length > 0
            ? string.Join(", ", providersUsed)
            : "Unavailable";
        diagnostics[0] = $"OCR provider preferred: {ocr.SelectedProvider}; actual={actualProviders}; fallback={string.Join(",", providersUsed).Split(',', StringSplitOptions.RemoveEmptyEntries).Any(provider => !string.Equals(provider.Trim(), ocr.SelectedProvider.ToString(), StringComparison.OrdinalIgnoreCase))}.";

        var dimensions = await GetRegionDimensionsAsync(frame, requestedRegions, cancellationToken).ConfigureAwait(false);
        var phaseLines = regionTexts.FirstOrDefault(item => item.Region == SmartBpRecognitionRegion.PhaseTop)?.Lines ?? [];
        var lifecycleLines = regionTexts.FirstOrDefault(item => item.Region == SmartBpRecognitionRegion.TopCenterStatus)?.Lines ?? [];
        var statusLines = regionTexts.FirstOrDefault(item => item.Region == SmartBpRecognitionRegion.TopLeftStatus)?.Lines ?? [];
        var phaseWidth = (double)dimensions.GetValueOrDefault(SmartBpRecognitionRegion.PhaseTop).Width;
        if (phaseWidth <= 0)
            phaseWidth = phaseLines.Select(line => line.CenterX).DefaultIfEmpty(1).Max() * 2;
        var postBpStatus = SmartBpPostBpStatusDetector.Detect(statusLines);
        SmartBpLifecycleStatusResult? lifecycleStatus = null;
        if (requestedRegions.Contains(SmartBpRecognitionRegion.TopCenterStatus))
        {
            lifecycleStatus = lifecycleDetector.Detect(lifecycleLines);
            foreach (var diagnostic in lifecycleStatus.Diagnostics)
                diagnostics.Add(diagnostic);
        }
        diagnostics.Add($"TopLeftStatus OCR raw text={postBpStatus.Evidence}");
        diagnostics.Add($"TopLeftStatus OCR normalized={postBpStatus.NormalizedText}");
        diagnostics.Add($"TopLeftStatus OCR matched_title={(postBpStatus.IsPostBp ? postBpStatus.Phase : "none")}; score={postBpStatus.Score:0.00}; auxiliary=[{string.Join(", ", postBpStatus.AuxiliaryEvidence)}]");
        SmartBpPhaseRecognitionResult phase;
        if (postBpStatus.IsPostBp)
        {
            phase = new SmartBpPhaseRecognitionResult { Phase = postBpStatus.Phase };
            diagnostics.Add($"Pure OCR post-BP fuzzy anchor matched: phase={postBpStatus.Phase}; evidence=\"{postBpStatus.Evidence}\"; score={postBpStatus.Score:0.00}; reason={postBpStatus.Reason}.");
        }
        else
        {
            phase = SmartBpOcrPhaseClassifier.Classify(phaseLines, phaseWidth, diagnostics);
        }

        var parsed = new Dictionary<SmartBpRecognitionRegion, SmartBpFocusedBusinessExtractionResult>();
        var effectiveParseContext = request.ParseContext ?? new SmartBpOcrFieldParseContext { AuthoritativePhase = phase.Phase };
        foreach (var regionText in regionTexts.Where(item => item.Region is not SmartBpRecognitionRegion.PhaseTop and not SmartBpRecognitionRegion.TopCenterStatus and not SmartBpRecognitionRegion.TopLeftStatus))
        {
            var parsedRegion = parser.ParseDetailed(
                regionText.Region,
                regionText.Lines,
                effectiveParseContext,
                dimensions.GetValueOrDefault(regionText.Region).Width);
            parsed[regionText.Region] = parsedRegion.Result;
            diagnostics.AddRange(parsedRegion.Diagnostics);
            if (regionText.Region == SmartBpRecognitionRegion.LeftBottom)
                await RecoverMergedPlayerNamesAsync(frame, regionText.Lines, effectiveParseContext,
                    parsedRegion.Result, diagnostics, cancellationToken).ConfigureAwait(false);
            foreach (var line in regionText.Lines)
                diagnostics.Add($"provider={line.Provider ?? "unknown"}; region={ToRegionId(regionText.Region)}; coordinateSpace=region-local; text={line.Text}; bbox={line.BoundingBox}; center={line.CenterX:0.0},{line.CenterY:0.0}; confidence={line.Confidence:0.00}");
        }

        var state = merger.Merge(
            phase,
            parsed.GetValueOrDefault(SmartBpRecognitionRegion.RightTop),
            parsed.GetValueOrDefault(SmartBpRecognitionRegion.LeftTop),
            parsed.GetValueOrDefault(SmartBpRecognitionRegion.LeftBottom),
            parsed.GetValueOrDefault(SmartBpRecognitionRegion.RightBottom));
        return new()
        {
            Phase = phase,
            BusinessState = state,
            Regions = regionTexts,
            LifecycleStatus = lifecycleStatus,
            PostBpStatus = requestedRegions.Contains(SmartBpRecognitionRegion.TopLeftStatus) ? postBpStatus : null,
            Diagnostics = diagnostics
        };
    }

    private async Task RecoverMergedPlayerNamesAsync(
        BitmapSource frame,
        IReadOnlyList<OcrTextLine> lines,
        SmartBpOcrFieldParseContext context,
        SmartBpFocusedBusinessExtractionResult parsed,
        ICollection<string> diagnostics,
        CancellationToken cancellationToken)
    {
        var plans = parser.GetMergedPlayerNameCrops(lines, context);
        if (plans.Count == 0)
            return;

        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var region = cropper.CropWithInfo(frame, SmartBpRecognitionRegion.LeftBottom);
            using var raw = BitmapSourceConverter.ToMat(region.Image);
            using var bgr = ToBgr(raw);
            var options = new OcrRecognitionOptions
            {
                Psm = 7,
                PreferChinese = true,
                PreferEnglish = true,
                UsePreprocessingVariants = false
            };
            foreach (var (sourceText, crops) in plans)
            {
                var names = new List<(int SlotIndex, string Name)>();
                var valid = true;
                foreach (var (slotIndex, requestedBounds) in crops)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bounds = requestedBounds.Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
                    if (bounds != requestedBounds || bounds.Width <= 0 || bounds.Height <= 0)
                    {
                        valid = false;
                        diagnostics.Add($"picked_sur single-line player-name rejected: slot={slotIndex}; reason=crop-outside-region; crop={requestedBounds}.");
                        break;
                    }
                    using var view = new Mat(bgr, bounds);
                    // 独立像素缓冲隔离父图；不加边、不放大，交给单行识别入口。
                    using var nameCrop = view.Clone();
                    var result = ocr.RecognizeSingleText(nameCrop, options);
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = SmartBpOcrTextResolver.NormalizeText(result?.Text);
                    var accepted = result != null && double.IsFinite(result.Confidence) && result.Confidence >= .90 &&
                        !string.IsNullOrWhiteSpace(name) && !name.Contains('\n') && !name.Contains('\r') &&
                        !SmartBpBusinessStateParser.IsUnselected(name);
                    valid &= accepted;
                    names.Add((slotIndex, name));
                    diagnostics.Add($"picked_sur single-line player-name candidate: slot={slotIndex}; region-local crop={bounds}; provider={result?.Provider ?? ocr.SelectedProvider.ToString()}; text={name}; confidence={result?.Confidence ?? 0:0.00}; valid={accepted}.");
                }
                // 只有完整拆分能够还原原始文字时才整组提交；不以模糊匹配容忍串行或幻觉。
                var matchesSource = PlayerNameEvidence(string.Concat(names.Select(item => item.Name))) == PlayerNameEvidence(sourceText);
                if (valid && matchesSource)
                {
                    foreach (var (slotIndex, name) in names)
                        parsed.Slots.Single(slot => slot.Index == slotIndex).PlayerId = name;
                }
                diagnostics.Add($"picked_sur player-name recovery: slots=[{string.Join(",", crops.Select(item => item.SlotIndex))}]; source={sourceText}; accepted={valid && matchesSource}; reason={(valid && matchesSource ? "source-text-confirmed" : valid ? "source-text-mismatch" : "invalid-single-line-result")}.");
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string PlayerNameEvidence(string text) =>
        string.Concat(SmartBpOcrTextResolver.NormalizeText(text).Where(character => !char.IsWhiteSpace(character)));

    private async Task<IReadOnlyList<SmartBpOcrRegionText>> RecognizeContactSheetAsync(
        BitmapSource frame,
        IReadOnlyList<SmartBpRecognitionRegion> requestedRegions,
        ICollection<string> diagnostics,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var sheet = contactSheetBuilder.Build(frame, requestedRegions);
            var result = ocr.RecognizeTextLines(sheet.Image);
            var grouped = SmartBpOcrContactSheetMapper.MapLinesToRegions(result, sheet.Regions, out var unmapped);
            diagnostics.Add($"provider={result.Provider ?? ocr.SelectedProvider.ToString()}; line_count={result.Lines.Count}; OCR contact sheet regions=[{string.Join(", ", requestedRegions.Select(ToRegionId))}], unmapped={unmapped}.");
            foreach (var region in sheet.Regions.Where(region => region.Region is SmartBpRecognitionRegion.TopCenterStatus or SmartBpRecognitionRegion.TopLeftStatus))
                AddStatusCropDiagnostics(diagnostics, cropper.CropWithInfo(frame, region.Region));
            return grouped.Select(item => new SmartBpOcrRegionText
            {
                Region = item.Region,
                Lines = item.Lines,
                Provider = result.Provider
            }).ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SmartBpOcrRegionText>> RecognizePerRegionAsync(
        BitmapSource frame,
        IReadOnlyList<SmartBpRecognitionRegion> requestedRegions,
        ICollection<string> diagnostics,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            var groups = new List<SmartBpOcrRegionText>(requestedRegions.Count);
            foreach (var region in requestedRegions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var crop = cropper.CropWithInfo(frame, region);
                using var raw = BitmapSourceConverter.ToMat(crop.Image);
                using var bgr = ToBgr(raw);
                var block = ocr.RecognizeTextLines(bgr);
                var result = block.Lines;
                if (region is SmartBpRecognitionRegion.TopCenterStatus or SmartBpRecognitionRegion.TopLeftStatus)
                    AddStatusCropDiagnostics(diagnostics, crop);
                diagnostics.Add($"provider={block.Provider ?? "Unavailable"}; line_count={result.Count}; OCR per-region fallback={ToRegionId(region)}.");
                groups.Add(new() { Region = region, Lines = result, Provider = block.Provider });
            }

            return (IReadOnlyList<SmartBpOcrRegionText>)groups;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<SmartBpRecognitionRegion, Size>> GetRegionDimensionsAsync(
        BitmapSource frame,
        IReadOnlyList<SmartBpRecognitionRegion> requestedRegions,
        CancellationToken cancellationToken) =>
        await Task.Run(() => requestedRegions
            .Distinct()
            .Select(region =>
            {
                var size = cropper.GetRegionPixelSize(frame, region);
                return (Region: region, Size: new Size(size.Width, size.Height));
            })
            .ToDictionary(item => item.Region, item => item.Size), cancellationToken).ConfigureAwait(false);

    private static IReadOnlyList<SmartBpRecognitionRegion> BuildRequestedRegions(SmartBpOcrRecognitionRequest request)
    {
        var regions = new List<SmartBpRecognitionRegion>();
        if (request.IncludePhase)
        {
            regions.Add(SmartBpRecognitionRegion.PhaseTop);
            regions.Add(SmartBpRecognitionRegion.TopLeftStatus);
        }
        regions.AddRange(request.ContentRegions.Where(region => region != SmartBpRecognitionRegion.PhaseTop));
        return regions.Distinct().ToArray();
    }

    private static Mat ToBgr(Mat source)
    {
        var result = new Mat();
        if (source.Channels() == 1)
            Cv2.CvtColor(source, result, ColorConversionCodes.GRAY2BGR);
        else if (source.Channels() == 4)
            Cv2.CvtColor(source, result, ColorConversionCodes.BGRA2BGR);
        else
            source.CopyTo(result);
        return result;
    }

    internal static string ToRegionId(SmartBpRecognitionRegion region) => region switch
    {
        SmartBpRecognitionRegion.PhaseTop => "phase_top",
        SmartBpRecognitionRegion.TopCenterStatus => "top_center_status",
        SmartBpRecognitionRegion.TopLeftStatus => "top_left_status",
        SmartBpRecognitionRegion.LeftTop => "left_top",
        SmartBpRecognitionRegion.RightTop => "right_top",
        SmartBpRecognitionRegion.LeftBottom => "left_bottom",
        SmartBpRecognitionRegion.RightBottom => "right_bottom",
        _ => region.ToString()
    };

    private static void AddStatusCropDiagnostics(ICollection<string> diagnostics, SmartBpCroppedFrame crop)
    {
        var id = ToRegionId(crop.Region);
        diagnostics.Add($"{id} crop source={crop.LayoutSource}");
        diagnostics.Add($"{id} normalized rect={crop.NormalizedRectText}");
        diagnostics.Add($"{id} pixel rect={crop.PixelRectText}");
    }
}

/// <summary>
/// 将纯 OCR 业务状态识别结果转换为自动识别状态机使用的快照增量。
/// </summary>
