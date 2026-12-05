using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Models.Archives;
using neo_bpsys_wpf.Core.Models.SmartBpModule;
using neo_bpsys_wpf.ProductTour;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>
/// SmartBP 模块管理器的Operations逻辑。
/// </summary>
public sealed partial class SmartBpModuleManager
{
    /// <summary>
    /// 执行功能命令。
    /// </summary>
    /// <param name="commandId">命令标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>表示异步操作的任务。</returns>
    public Task ExecuteFeatureCommandAsync(string commandId, CancellationToken cancellationToken)
    {
        if (!IsModuleLoaded)
            return Task.CompletedTask;

        var command = _featureCommands.FirstOrDefault(c => c.CommandId == commandId);
        return command?.ExecuteAsync(cancellationToken) ?? Task.CompletedTask;
    }

    /// <summary>
    /// 赛后数据识别进度变化时触发。
    /// </summary>
    public event EventHandler<SmartBpPostGameRecognitionProgressEventArgs>? PostGameRecognitionProgressChanged;

    /// <summary>
    /// 获取最近一次赛后数据识别进度快照；模块未加载或未开始识别时为 <see cref="SmartBpPostGameRecognitionProgress.Idle"/>。
    /// </summary>
    public SmartBpPostGameRecognitionProgress CurrentPostGameRecognitionProgress
        => _postGameRecognitionProgressSource?.CurrentProgress ?? SmartBpPostGameRecognitionProgress.Idle;

    private void OnPostGameRecognitionProgressChanged(object? sender, SmartBpPostGameRecognitionProgressEventArgs e)
        => PostGameRecognitionProgressChanged?.Invoke(sender, e);

    /// <summary>
    /// 校验模块目录的兼容性与文件大小；完整 SHA-256 校验由加载、安装和迁移流程在后台执行。
    /// </summary>
    /// <param name="moduleRoot">模块根目录。</param>
    /// <param name="allowDevelopmentDirectory">是否允许调试开发目录。</param>
    /// <param name="manifest">组件清单。</param>
    /// <param name="error">校验错误。</param>
    /// <returns>校验结果。</returns>
    public bool ValidateModuleDirectory(
        string moduleRoot,
        bool allowDevelopmentDirectory,
        out SmartBpModuleManifest? manifest,
        out string error)
        => ValidateModuleDirectoryCore(moduleRoot, allowDevelopmentDirectory, out manifest, out error, verifyHashes: false);

    private bool ValidateModuleDirectoryCore(
        string moduleRoot,
        bool allowDevelopmentDirectory,
        out SmartBpModuleManifest? manifest,
        out string error,
        bool verifyHashes)
    {
        try
        {
            return ValidateModuleDirectoryContents(moduleRoot, allowDevelopmentDirectory, out manifest, out error, verifyHashes);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            manifest = null;
            error = $"Module integrity check failed: {FormatExceptionForUser(ex)}";
            _logger.LogWarning(ex, "Failed to inspect SmartBP module files. ModuleRoot={ModuleRoot}", moduleRoot);
            return false;
        }
    }

    private bool ValidateModuleDirectoryContents(
        string moduleRoot,
        bool allowDevelopmentDirectory,
        out SmartBpModuleManifest? manifest,
        out string error,
        bool verifyHashes)
    {
        manifest = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(moduleRoot) || !Directory.Exists(moduleRoot))
        {
            error = "Module directory does not exist.";
            _logger.LogDebug("SmartBP module directory validation failed: {Error} ModuleRoot={ModuleRoot}", error, moduleRoot);
            return false;
        }

        if (HasReparsePointInPath(moduleRoot) || ContainsReparsePoint(moduleRoot))
        {
            error = "Module directory contains a junction, symbolic link, or other reparse point.";
            _logger.LogWarning("SmartBP module validation rejected a path alias. ModuleRoot={ModuleRoot}", moduleRoot);
            return false;
        }

        var entryAssembly = Path.Combine(moduleRoot, SmartBpModuleConstants.EntryAssemblyName);
        if (!File.Exists(entryAssembly) || new FileInfo(entryAssembly).Length == 0)
        {
            error = "Module entry assembly is missing.";
            _logger.LogDebug("SmartBP module directory validation failed: {Error} EntryAssembly={EntryAssembly}", error, entryAssembly);
            return false;
        }

        var componentPath = Path.Combine(moduleRoot, "component.json");
        if (!File.Exists(componentPath))
        {
            _logger.LogDebug(
                "SmartBP module component manifest is missing. AllowDevelopmentDirectory={AllowDevelopmentDirectory}, ModuleRoot={ModuleRoot}",
                allowDevelopmentDirectory,
                moduleRoot);
            return allowDevelopmentDirectory;
        }

        using (var stream = new FileStream(componentPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                   bufferSize: 16 * 1024, FileOptions.SequentialScan))
        {
            if (stream.Length > SmartBpModuleConstants.MaxManifestBytes)
                throw new InvalidDataException("Module manifest exceeds the 8 MiB size limit.");
            manifest = JsonSerializer.Deserialize<SmartBpModuleManifest>(stream, JsonOptions);
        }
        if (manifest == null || manifest.ComponentId != SmartBpModuleConstants.ComponentId)
        {
            error = "ComponentId mismatch.";
            _logger.LogDebug("SmartBP module directory validation failed: {Error} ComponentPath={ComponentPath}", error, componentPath);
            return false;
        }

        if (string.IsNullOrWhiteSpace(manifest.ModuleVersion) ||
            !Version.TryParse(manifest.ModuleVersion.Replace('-', '.'), out _))
        {
            error = "ModuleVersion is missing or malformed.";
            _logger.LogWarning("SmartBP module manifest has an invalid module version. ModuleRoot={ModuleRoot}, ModuleVersion={ModuleVersion}", moduleRoot, manifest.ModuleVersion);
            return false;
        }

        if (!string.Equals(manifest.EntryAssembly, SmartBpModuleConstants.EntryAssemblyName, StringComparison.Ordinal) ||
            !string.Equals(manifest.EntryType, "neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint", StringComparison.Ordinal))
        {
            error = "Module entry assembly or entry type does not match the SmartBP host contract.";
            _logger.LogWarning(
                "SmartBP module entry metadata does not match the host contract. ModuleRoot={ModuleRoot}, EntryAssembly={EntryAssembly}, EntryType={EntryType}",
                moduleRoot,
                manifest.EntryAssembly,
                manifest.EntryType);
            return false;
        }

        if (!Environment.Is64BitProcess || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            error = "The current process architecture is not supported by the win-x64 SmartBP module.";
            _logger.LogWarning("SmartBP module architecture mismatch. ProcessArchitecture={ProcessArchitecture}, Is64BitProcess={Is64BitProcess}, ModuleRoot={ModuleRoot}", RuntimeInformation.ProcessArchitecture, Environment.Is64BitProcess, moduleRoot);
            return false;
        }

        if (!string.Equals(manifest.Rid, SmartBpModuleConstants.Rid, StringComparison.OrdinalIgnoreCase))
        {
            error = "RID mismatch.";
            _logger.LogDebug("SmartBP module directory validation failed: {Error} LocalRid={LocalRid}, ExpectedRid={ExpectedRid}", error, manifest.Rid, SmartBpModuleConstants.Rid);
            return false;
        }

        if (manifest.RuntimeAbiVersion != SmartBpModuleConstants.RuntimeAbiVersion)
        {
            error = "Runtime ABI mismatch.";
            _logger.LogDebug(
                "SmartBP module directory validation failed: {Error} LocalAbi={LocalAbi}, ExpectedAbi={ExpectedAbi}",
                error,
                manifest.RuntimeAbiVersion,
                SmartBpModuleConstants.RuntimeAbiVersion);
            return false;
        }

        if (!ValidateModuleFileIntegrity(moduleRoot, manifest.Integrity, out error, verifyHashes))
            return false;

        _logger.LogDebug(
            "SmartBP module directory validation succeeded. ModuleRoot={ModuleRoot}, ModuleVersion={ModuleVersion}, RuntimeAbiVersion={RuntimeAbiVersion}, Rid={Rid}",
            moduleRoot,
            manifest.ModuleVersion,
            manifest.RuntimeAbiVersion,
            manifest.Rid);
        return true;
    }

    /// <summary>
    /// 判断路径是否不适合作为模块安装目录。
    /// </summary>
    /// <param name="path">候选路径。</param>
    /// <returns>路径不安全时返回 <see langword="true"/>。</returns>
    public static bool IsUnsafeInstallPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return true;

        try
        {
            var full = NormalizePath(path);
            var root = Path.GetPathRoot(full);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return true;

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var blocked = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.SystemDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                AppContext.BaseDirectory,
                AppConstants.AppDataPath,
                AppConstants.AppTempPath,
                Path.GetTempPath(),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            }.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();

            if (blocked.Any(value => IsSameOrChildPath(full, value)))
                return true;

            // A selected root must not contain a protected application/data directory.
            if (blocked.Any(value => IsSameOrChildPath(value, full)))
                return true;

            // The profile itself and its parent (for example C:\Users) are not module roots.
            if (!string.IsNullOrWhiteSpace(userProfile) && IsSameOrChildPath(userProfile, full))
                return true;

            if (!string.IsNullOrWhiteSpace(localAppData) &&
                (string.Equals(full, NormalizePath(localAppData), StringComparison.OrdinalIgnoreCase) ||
                 IsSameOrChildPath(localAppData, full)))
                return true;

            // Read-only path inspection: don't create folders or temporary files while a user edits the textbox.
            return HasReparsePointInPath(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// 计算文件的 SHA-256 哈希。
    /// </summary>
    /// <param name="filePath">文件路径。</param>
    /// <returns>小写 SHA-256 哈希字符串。</returns>
    public static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// 获取当前应用发布标签对应的 SmartBP 模块 manifest。
    /// </summary>
    /// <returns>要求的模块清单；离线、不可用或不需要时返回 <see langword="null"/>。</returns>
    public async Task<SmartBpModuleManifest?> TryFetchRequiredModuleManifestAsync(CancellationToken cancellationToken = default)
    {
        if (IsDebugBuild() || IsPreviewBuild())
            return null;

        return await TryFetchCurrentTagManifestAsync(cancellationToken);
    }

    /// <summary>
    /// 判断本地模块版本是否满足要求的模块版本。
    /// </summary>
    /// <param name="localVersion">本地模块版本。</param>
    /// <param name="requiredVersion">要求的模块版本。</param>
    /// <returns>本地版本等于或新于要求版本时返回 <see langword="true"/>。</returns>
    public static bool IsModuleVersionAllowed(string localVersion, string requiredVersion)
    {
        if (Version.TryParse(localVersion.Replace('-', '.'), out var local) &&
            Version.TryParse(requiredVersion.Replace('-', '.'), out var required))
        {
            return local >= required;
        }

        return string.Compare(localVersion, requiredVersion, StringComparison.OrdinalIgnoreCase) >= 0;
    }

}
