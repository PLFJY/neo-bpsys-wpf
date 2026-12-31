using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Helpers;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.SmartBp.Module.Abstractions;
using neo_bpsys_wpf.SmartBp.Module.PaddleRuntime;
using OpenCvSharp;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models;
using Sdcb.PaddleOCR.Models.Shared;
using System.Collections;
using System.Formats.Tar;
using System.IO;
using System.Text;
using System.Threading;
using System.Security.Cryptography;

namespace neo_bpsys_wpf.Services;

/// <summary>
/// PaddleOCR 提供者的模型下载逻辑。
/// </summary>
public sealed partial class PaddleOcrProvider
{
    /// <summary>
    /// 下载并解压单个模型组件资源。
    /// </summary>
    /// <param name="sourceUri">资源地址。</param>
    /// <param name="targetDirectory">目标目录。</param>
    /// <param name="stageText">阶段状态文本。</param>
    /// <param name="stepIndex">当前步骤序号（从 1 开始）。</param>
    /// <param name="stepCount">总步骤数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    private async Task DownloadAndExtractModelAssetAsync(
        Uri sourceUri,
        string targetDirectory,
        string stageText,
        int stepIndex,
        int stepCount,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sourceUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException("OCR model assets must use HTTPS.");
        }

        _currentDownloadStep = stepIndex;
        _totalDownloadSteps = stepCount;

        DownloadStatusText = stageText;
        RaiseDownloadStateChanged();

        var cacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceUri.AbsoluteUri)));
        var tempDirectory = Path.Combine(AppConstants.AppTempPath, "OcrModelDownload", cacheKey);
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var archivePath = Path.Combine(tempDirectory, "model.tar");
            await DownloadAssetAsync(sourceUri.ToString(), archivePath, cancellationToken);
            await VerifyModelArchiveAsync(sourceUri, archivePath, cancellationToken);
            ExtractModelAsset(archivePath, targetDirectory);
        }
        finally
        {
            var archivePath = Path.Combine(tempDirectory, "model.tar");
            var hasResumablePartial = File.Exists(archivePath + ".download.part");
            if (Directory.Exists(tempDirectory) && !hasResumablePartial)
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    /// <summary>
    /// 下载文件到指定路径。
    /// </summary>
    /// <param name="sourceUrl">资源地址。</param>
    /// <param name="destinationFilePath">目标文件路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    private async Task DownloadAssetAsync(
        string sourceUrl,
        string destinationFilePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await SmartBpParallelDownload.DownloadFileAsync(
            _fileDownloadService,
            sourceUrl,
            destinationFilePath,
            cancellationToken,
            progress => OnDownloadProgressChanged(progress),
            operation => _currentDownload = operation);
    }

    /// <summary>
    /// 解压模型归档并复制有效模型文件到目标目录。
    /// </summary>
    /// <param name="archivePath">归档文件路径。</param>
    /// <param name="targetDirectory">目标目录。</param>
    private static void ExtractModelAsset(string archivePath, string targetDirectory)
    {
        const long maxArchiveBytes = 512L * 1024 * 1024;
        if (new FileInfo(archivePath).Length > maxArchiveBytes)
        {
            throw new InvalidDataException("OCR model archive exceeds the size limit.");
        }

        var extractDirectory = Path.Combine(Path.GetDirectoryName(archivePath)!, "extract");
        Directory.CreateDirectory(extractDirectory);

        ValidateTarEntries(archivePath, extractDirectory);
        TarFile.ExtractToDirectory(archivePath, extractDirectory, overwriteFiles: true);

        var sourceDirectory = ResolveModelSourceDirectory(extractDirectory);
        if (sourceDirectory == null)
        {
            var sample = string.Join(
                ", ",
                Directory.EnumerateFiles(extractDirectory, "*", SearchOption.AllDirectories)
                    .Take(12)
                    .Select(path => Path.GetRelativePath(extractDirectory, path)));
            throw new InvalidOperationException(
                Lf("SmartBpOcrArchiveMissingModelFilesFormat", sample));
        }

        RecreateDirectory(targetDirectory);
        CopyDirectoryContent(sourceDirectory, targetDirectory);
    }

    /// <summary>
    /// 已知 OCR 模型归档的 SHA-256 清单（PaddleOCR 官方归档地址，随 Sdcb.PaddleOCR.Models.Online 3.3.1 固定）。
    /// 归档内容与模型权重直接决定推理行为，下载后必须逐字节校验。
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ModelArchiveHashes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://paddle-model-ecology.bj.bcebos.com/paddlex/official_inference_model/paddle3.0.0/PP-OCRv5_mobile_det_infer.tar"] = "50446e5d01ac2a73d5319c89513281f6578414c888c602f9af13f93feefffc58",
            ["https://paddle-model-ecology.bj.bcebos.com/paddlex/official_inference_model/paddle3.0.0/PP-OCRv5_mobile_rec_infer.tar"] = "566b9512b34e34a9f0db54d87b51fa5a0b9ed2cf1ab7e49728cc0b8b5a64f414",
            ["https://paddleocr.bj.bcebos.com/PP-OCRv4/chinese/ch_PP-OCRv4_det_infer.tar"] = "5f7217e0a89612e2f80d62f3c99a8bf5f7ae9cdc1ffd706be7dde07765627edf",
            ["https://paddleocr.bj.bcebos.com/PP-OCRv4/chinese/ch_PP-OCRv4_rec_infer.tar"] = "830ea228e20c2b30c4db9666066c48512f67a63f5b1a32d0d33dc9170040ce7d",
            ["https://paddleocr.bj.bcebos.com/PP-OCRv4/english/en_PP-OCRv4_rec_infer.tar"] = "d5ae153a6fbdacd5776543d3194c4258154ed6f83467d55de1cc345f7dd20322",
            ["https://paddleocr.bj.bcebos.com/PP-OCRv4/multilingual/japan_PP-OCRv4_rec_infer.tar"] = "b8696d8307cf3b9094f582e4b1d2030053e9c8419b51d7c325faddd4d78c5a8a",
            ["https://paddleocr.bj.bcebos.com/PP-OCRv3/chinese/ch_PP-OCRv3_det_slim_infer.tar"] = "643d4a675e006cca7378444a48083ea68b14b2b42b33e04d6579f3026bc6eb97",
            ["https://paddleocr.bj.bcebos.com/PP-OCRv3/chinese/ch_PP-OCRv3_rec_slim_infer.tar"] = "79455af1e19383617f75efc457761ea0cd640669daca804404a81c521193e57c",
            ["https://paddleocr.bj.bcebos.com/dygraph_v2.0/ch/ch_ppocr_mobile_v2.0_cls_infer.tar"] = "507352585040d035da3b1e6374694ad679a850acb0a36a8d0d47984176357717",
        };

    /// <summary>
    /// 校验下载完成的模型归档与内置 SHA-256 清单一致；未登记或校验失败时拒绝解压，避免未经验证的模型进入推理。
    /// </summary>
    /// <param name="sourceUri">归档下载地址。</param>
    /// <param name="archivePath">已下载的归档文件路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    private static async Task VerifyModelArchiveAsync(Uri sourceUri, string archivePath, CancellationToken cancellationToken)
    {
        if (!ModelArchiveHashes.TryGetValue(sourceUri.AbsoluteUri, out var expected))
        {
            throw new InvalidDataException(
                $"OCR model archive is not pinned in the SHA-256 manifest: {sourceUri.AbsoluteUri}");
        }

        await using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        throw new InvalidDataException(
            $"SHA-256 mismatch for OCR model archive {sourceUri.AbsoluteUri}. Expected={expected}, Actual={actual}");
    }

    /// <summary>
    /// 在交给 TarFile 解压前再次校验条目路径和链接类型，避免依赖框架默认行为。
    /// </summary>
    /// <param name="archivePath">tar 归档路径。</param>
    /// <param name="extractDirectory">目标解压目录。</param>
    private static void ValidateTarEntries(string archivePath, string extractDirectory)
    {
        var normalizedRoot = Path.GetFullPath(extractDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        using var stream = File.OpenRead(archivePath);
        using var reader = new TarReader(stream);
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
            {
                throw new InvalidDataException("OCR model archive contains a link entry.");
            }

            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                continue;
            }

            var normalizedName = entry.Name
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalizedName)
                || normalizedName.Split(
                        Path.DirectorySeparatorChar,
                        StringSplitOptions.RemoveEmptyEntries)
                    .Any(segment => segment == ".."))
            {
                throw new InvalidDataException("OCR model archive contains an unsafe entry path.");
            }

            var entryPath = Path.GetFullPath(Path.Combine(extractDirectory, normalizedName));
            if (!entryPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(entryPath, normalizedRoot.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("OCR model archive entry escapes the extraction directory.");
            }
        }
    }

    /// <summary>
    /// 在解压目录中定位实际模型文件所在目录。
    /// </summary>
    /// <param name="extractDirectory">解压根目录。</param>
    /// <returns>模型目录；未找到时返回 <see langword="null"/>。</returns>
    private static string? ResolveModelSourceDirectory(string extractDirectory)
    {
        // Paddle 3.x/PIR 模型可能使用 inference.json；旧格式使用 inference.pdmodel。
        return Directory
            .EnumerateFiles(extractDirectory, "inference.pdiparams", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .FirstOrDefault(dir =>
                File.Exists(Path.Combine(dir, "inference.pdmodel")) ||
                File.Exists(Path.Combine(dir, "inference.json")));
    }

    /// <summary>
    /// 重建目录：若已存在则先删除再创建。
    /// </summary>
    /// <param name="directoryPath">目录路径。</param>
    private static void RecreateDirectory(string directoryPath)
    {
        if (Directory.Exists(directoryPath))
        {
            Directory.Delete(directoryPath, recursive: true);
        }

        Directory.CreateDirectory(directoryPath);
    }

    /// <summary>
    /// 递归复制目录内容到目标目录。
    /// </summary>
    /// <param name="sourceDirectory">源目录。</param>
    /// <param name="targetDirectory">目标目录。</param>
    private static void CopyDirectoryContent(string sourceDirectory, string targetDirectory)
    {
        foreach (var directory in Directory.EnumerateDirectories(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDirectory, directory);
            Directory.CreateDirectory(Path.Combine(targetDirectory, relative));
        }

        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDirectory, file);
            var targetPath = Path.Combine(targetDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Copy(file, targetPath, overwrite: true);
        }
    }

    /// <summary>
    /// 清理模型下载失败后残留的目录与字典文件。
    /// </summary>
    /// <param name="modelKey">模型键。</param>
    private static void CleanupModelDownloadResidue(string modelKey)
    {
        var modelDirectory = SmartBpOcrModelRegistry.GetModelDirectory(modelKey);
        if (Directory.Exists(modelDirectory))
        {
            Directory.Delete(modelDirectory, recursive: true);
        }

        var dictPath = SmartBpOcrModelRegistry.GetRecDictPath(modelKey);
        if (File.Exists(dictPath))
        {
            File.Delete(dictPath);
        }
    }

    /// <summary>
    /// 处理下载进度变化并更新总体进度。
    /// </summary>
    /// <param name="progress">下载进度参数。</param>
    private void OnDownloadProgressChanged(FileDownloadProgress progress)
    {
        var stepProgress = (progress.Percentage ?? 0) / 100.0;
        var overallProgress = ((_currentDownloadStep - 1) + stepProgress) / _totalDownloadSteps * 100;

        DownloadProgress = overallProgress;
        RaiseDownloadStateChanged();
    }

    /// <summary>
    /// 触发下载状态变化事件。
    /// </summary>
    private void RaiseDownloadStateChanged() => DownloadStateChanged?.Invoke(this, EventArgs.Empty);
}
